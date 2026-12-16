using System.Diagnostics.CodeAnalysis;
using System.Text;
using Pact.Core.Agents;
using Pact.Core.Sessions;
using Pact.Core.Terminal;

namespace Pact.Presentation.Services;

/// <summary>
/// Live, non-persisted state for one terminal session: its controller, event handler
/// registrations, and the stream-scoped helpers that must follow that session's output.
/// </summary>
/// <param name="sessionId">Session this runtime belongs to.</param>
public sealed class SessionRuntime(string sessionId)
{
	private const int RecentOutputMaxChars = 32_768;
	private readonly Lock _gate = new();
	private readonly StringBuilder _recentOutput = new();
	private readonly List<PendingClientPaste> _pendingClientPastes = [];
	private TaskCompletionSource<bool>? _initialOutputCompletionSource;
	private readonly ExclusiveQueue _inputQueue = new();
	private readonly ExclusiveQueue _deliveryQueue = new();
	private long _keyboardInputCount;
	private TerminalController? _controller;
	private bool _startupTrustFinished;
	private bool _startupTrustOptionMoved;
	private long _startupKeyboardInputCount;
	private EventHandler<string>? _outputHandler;
	private EventHandler? _exitedHandler;
	private Func<string, Task>? _inputWritingHandler;
	private EventHandler<(string Input, PromptSender Sender)>? _inputWrittenHandler;
	private EventHandler<TerminalViewportChangedEventArgs>? _viewportChangedHandler;

	/// <summary>Session this runtime belongs to.</summary>
	public string SessionId { get; } = sessionId;

	/// <summary>
	/// Atomically replaces the attached controller and its event registrations. A later
	/// conditional detach of an older controller cannot clear this replacement. The caller
	/// remains responsible for disposing the returned prior controller.
	/// </summary>
	public TerminalController? AttachController(
		TerminalController controller,
		EventHandler<string>? outputHandler = null,
		EventHandler? exitedHandler = null,
		Func<string, Task>? inputWritingHandler = null,
		EventHandler<(string Input, PromptSender Sender)>? inputWrittenHandler = null,
		EventHandler<TerminalViewportChangedEventArgs>? viewportChangedHandler = null)
	{
		ArgumentNullException.ThrowIfNull(controller);
		lock (_gate)
		{
			var priorController = _controller;
			DetachHandlers();
			_controller = controller;
			_startupTrustFinished = false;
			_startupTrustOptionMoved = false;
			_startupKeyboardInputCount = KeyboardInputCount;
			_outputHandler = outputHandler;
			_exitedHandler = exitedHandler;
			_inputWritingHandler = inputWritingHandler;
			_inputWrittenHandler = inputWrittenHandler;
			_viewportChangedHandler = viewportChangedHandler;
			AttachHandlers();
			return priorController;
		}
	}

	// Shared by the screen observer and readiness wait for the same process.
	internal bool TryFinishStartupTrust(TerminalController controller, bool requireUntouchedKeyboard = false)
	{
		lock (_gate)
		{
			if (!ReferenceEquals(_controller, controller) || _startupTrustFinished
				|| requireUntouchedKeyboard && KeyboardInputCount != _startupKeyboardInputCount)
			{
				return false;
			}

			_startupTrustFinished = true;
			return true;
		}
	}

	internal bool TryMoveStartupTrustOption(TerminalController controller)
	{
		lock (_gate)
		{
			if (!ReferenceEquals(_controller, controller) || _startupTrustFinished
				|| _startupTrustOptionMoved || KeyboardInputCount != _startupKeyboardInputCount)
			{
				return false;
			}

			_startupTrustOptionMoved = true;
			return true;
		}
	}

	/// <summary>Returns the controller currently attached to this session.</summary>
	public bool TryGetController([NotNullWhen(true)] out TerminalController? controller)
	{
		lock (_gate)
		{
			controller = _controller;
			return controller is not null;
		}
	}

	/// <summary>
	/// Detaches <paramref name="controller"/> only when it is still the current attachment.
	/// </summary>
	public bool DetachControllerIfSame(TerminalController controller)
	{
		ArgumentNullException.ThrowIfNull(controller);
		lock (_gate)
		{
			if (!ReferenceEquals(_controller, controller))
			{
				return false;
			}

			DetachHandlers();
			_controller = null;
			return true;
		}
	}

	/// <summary>Atomically detaches and returns the current controller, if any.</summary>
	public TerminalController? DetachController()
	{
		lock (_gate)
		{
			var controller = _controller;
			DetachHandlers();
			_controller = null;
			return controller;
		}
	}

	/// <summary>
	/// Whether the "input ignored" notice has already been shown, so a locked session warns the
	/// user once rather than on every keystroke.
	/// </summary>
	public bool InputIgnoredNoticeShown { get; set; }

	/// <summary>
	/// Filter for this session's output stream. Stateful across chunks, so it must not be shared
	/// with another session.
	/// </summary>
	public TerminalDisplayOutputFilter DisplayOutputFilter { get; } = new();

	/// <summary>
	/// Tracks the input modes this session's client requested: win32-input-mode changes how
	/// Enter and Esc must be encoded, and SGR mouse reporting lets a right click make the client
	/// paste from the clipboard itself.
	/// </summary>
	public ClientInputModeTracker InputModes { get; } = new();

	/// <summary>
	/// Agent running in this session, set when its controller starts. Together with
	/// <see cref="InputModes"/> it decides how keys are encoded.
	/// </summary>
	public AgentKind Kind { get; internal set; } = AgentKind.Custom;

	/// <summary>The Enter key press that submits this session's composer.</summary>
	public string EncodeEnter() => AgentKeyEncoder.Enter(Kind, InputModes.IsWin32InputActive);

	/// <summary>The Esc key press for this session's client.</summary>
	public string EncodeEscape() => AgentKeyEncoder.Escape(Kind, InputModes.IsWin32InputActive);

	/// <summary>Rewrites one typed terminal input for this session's client.</summary>
	public string RewriteTypedInput(string input) =>
		AgentKeyEncoder.RewriteTyped(input, Kind, InputModes.IsWin32InputActive);

	/// <summary>
	/// Runs one unit of terminal input after every unit queued before it has finished, so a
	/// paste and its Enter cannot be split by another writer. Units run in the order they were
	/// queued. Cancelling a unit still waiting for its turn leaves the order of the others intact.
	/// </summary>
	internal Task<T> RunInputExclusiveAsync<T>(Func<Task<T>> unit, CancellationToken cancellationToken) =>
		_inputQueue.RunAsync(unit, cancellationToken);

	/// <summary>
	/// Runs one whole prompt delivery after every delivery queued before it has finished, so
	/// two programmatic senders cannot interleave between a paste, its Enter, the confirmation
	/// and the repair. Keyboard input does not use this queue and is never held by it.
	/// </summary>
	internal Task<T> RunDeliveryExclusiveAsync<T>(Func<Task<T>> delivery, CancellationToken cancellationToken) =>
		_deliveryQueue.RunAsync(delivery, cancellationToken);

	/// <summary>Keyboard writes seen so far; a delivery compares it to notice the user typing.</summary>
	public long KeyboardInputCount => Interlocked.Read(ref _keyboardInputCount);

	internal void NoteKeyboardInput() => Interlocked.Increment(ref _keyboardInputCount);

	/// <summary>
	/// Completes once the session's first output has been rendered, letting startup wait for a
	/// painted terminal. <see langword="null"/> before <see cref="PrepareForControllerStart"/>.
	/// </summary>
	public Task? InitialOutputTask
	{
		get
		{
			lock (_gate)
			{
				return _initialOutputCompletionSource?.Task;
			}
		}
	}

	/// <summary>
	/// Arms <see cref="InitialOutputTask"/> for a launch. Call once per start; a restart arms a
	/// fresh task so the previous launch's completion is not reused.
	/// </summary>
	public void PrepareForControllerStart()
	{
		lock (_gate)
		{
			_initialOutputCompletionSource =
				new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		}
	}

	/// <summary>
	/// Signals that output has been rendered. Safe to call repeatedly and before arming.
	/// </summary>
	public void NotifyOutputRendered()
	{
		TaskCompletionSource<bool>? completionSource;
		lock (_gate)
		{
			completionSource = _initialOutputCompletionSource;
		}

		completionSource?.TrySetResult(true);
	}

	/// <summary>
	/// Appends to the rolling output buffer used for resume-command extraction, discarding the
	/// oldest text past the cap so a long-running session cannot grow it without bound.
	/// </summary>
	public void AppendRecentOutput(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return;
		}

		lock (_gate)
		{
			foreach (var pending in _pendingClientPastes)
			{
				if (pending.Confirmation.Observe(text))
				{
					pending.Landed.TrySetResult();
				}
			}

			_recentOutput.Append(text);
			if (_recentOutput.Length > RecentOutputMaxChars)
			{
				_recentOutput.Remove(0, _recentOutput.Length - RecentOutputMaxChars);
			}
		}
	}

	/// <summary>Returns the buffered recent output.</summary>
	public string GetRecentOutput()
	{
		lock (_gate)
		{
			return _recentOutput.ToString();
		}
	}

	/// <summary>Clears the buffered recent output.</summary>
	public void ClearRecentOutput()
	{
		lock (_gate)
		{
			_recentOutput.Clear();
		}
	}

	/// <summary>
	/// Waits until output appended after this call shows that the client pasted
	/// <paramref name="text"/>. The wait is registered before this method first yields, so a
	/// caller can start it, write the input that triggers the paste, and then await it.
	/// </summary>
	/// <exception cref="TimeoutException">The paste did not show within the timeout.</exception>
	public Task WaitForClientPasteAsync(
		string text,
		TimeSpan timeout,
		CancellationToken cancellationToken) =>
		WaitForClientPasteAsync(new ClientPasteConfirmation(text), timeout, cancellationToken);

	internal async Task WaitForClientPasteAsync(
		ClientPasteConfirmation confirmation,
		TimeSpan timeout,
		CancellationToken cancellationToken)
	{
		if (confirmation.IsTriviallyConfirmed)
		{
			return;
		}

		PendingClientPaste pending = new(confirmation);
		lock (_gate)
		{
			_pendingClientPastes.Add(pending);
		}

		try
		{
			await pending.Landed.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			lock (_gate)
			{
				_pendingClientPastes.Remove(pending);
			}
		}
	}

	private void AttachHandlers()
	{
		if (_controller is null)
		{
			return;
		}

		_controller.OutputReceived += _outputHandler;
		_controller.Exited += _exitedHandler;
		_controller.InputWriting += _inputWritingHandler;
		_controller.InputWritten += _inputWrittenHandler;
		_controller.ViewportChanged += _viewportChangedHandler;
	}

	private void DetachHandlers()
	{
		if (_controller is not null)
		{
			_controller.OutputReceived -= _outputHandler;
			_controller.Exited -= _exitedHandler;
			_controller.InputWriting -= _inputWritingHandler;
			_controller.InputWritten -= _inputWrittenHandler;
			_controller.ViewportChanged -= _viewportChangedHandler;
		}

		_outputHandler = null;
		_exitedHandler = null;
		_inputWritingHandler = null;
		_inputWrittenHandler = null;
		_viewportChangedHandler = null;
	}

	// Runs units one at a time in the order they were queued. A unit cancelled while waiting
	// for its turn completes its own slot only after the unit before it, so it cannot let a
	// later unit overtake one that is still running.
	private sealed class ExclusiveQueue
	{
		private readonly Lock _gate = new();
		private Task _tail = Task.CompletedTask;

		public async Task<T> RunAsync<T>(Func<Task<T>> unit, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(unit);
			TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
			Task previous;
			lock (_gate)
			{
				previous = _tail;
				_tail = finished.Task;
			}

			try
			{
				await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				_ = previous.ContinueWith(
					static (_, state) => ((TaskCompletionSource)state!).TrySetResult(),
					finished,
					CancellationToken.None,
					TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default);
				throw;
			}

			try
			{
				return await unit().ConfigureAwait(false);
			}
			finally
			{
				finished.TrySetResult();
			}
		}
	}

	private sealed record PendingClientPaste(ClientPasteConfirmation Confirmation)
	{
		public TaskCompletionSource Landed { get; } =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
	}
}
