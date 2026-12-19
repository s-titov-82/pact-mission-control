using Pact.Core.Agents;
using Pact.Infrastructure.Sessions;
using Pact.Presentation.Services;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Controllers;

/// <summary>
/// Saves the agent's resume command before its session stops, asking the agent to /exit when
/// the command is not already in the recent output.
/// </summary>
internal sealed class ResumeCaptureService(
	SessionRuntimeCoordinator runtimeCoordinator,
	MainWindowViewModel viewModel,
	TimeProvider timeProvider,
	Func<SessionViewModel, Task> showSessionTerminalAsync,
	Func<string, Task> reportStatusAsync)
{
	private static readonly TimeSpan GracefulAgentExitTimeout = TimeSpan.FromSeconds(20);
	private readonly SessionRuntimeCoordinator _runtimeCoordinator = runtimeCoordinator ?? throw new ArgumentNullException(nameof(runtimeCoordinator));
	private readonly MainWindowViewModel _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
	private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
	private readonly Func<SessionViewModel, Task> _showSessionTerminalAsync = showSessionTerminalAsync ?? throw new ArgumentNullException(nameof(showSessionTerminalAsync));
	private readonly Func<string, Task> _reportStatusAsync = reportStatusAsync ?? throw new ArgumentNullException(nameof(reportStatusAsync));

	/// <summary>Captures resume commands for the eligible sessions under one shared deadline.</summary>
	public async Task CaptureBeforeStopAsync(
		IEnumerable<SessionViewModel> sessions,
		CancellationToken cancellationToken,
		Func<SessionViewModel, Task>? showSessionTerminalAsync = null)
	{
		var eligible = sessions
			.Where(IsResumeCaptureEligible)
			.ToArray();
		using CancellationTokenSource deadline =
			new(GracefulAgentExitTimeout, _timeProvider);
		using var linkedCancellation =
			CancellationTokenSource.CreateLinkedTokenSource(
				cancellationToken,
				deadline.Token);
		var attempts = eligible
			.Select(session => CaptureResumeCommandUnderDeadlineAsync(
				session,
				new ResumeCaptureCancellation(
					deadline.Token,
					cancellationToken),
				showSessionTerminalAsync ?? _showSessionTerminalAsync,
				linkedCancellation.Token))
			.ToArray();
		var timedOutSessionIds = await Task.WhenAll(attempts);
		foreach (var sessionId in timedOutSessionIds.OfType<string>())
		{
			await _reportStatusAsync($"Resume capture timed out: {sessionId}");
		}
	}

	private bool IsResumeCaptureEligible(SessionViewModel session) =>
		_runtimeCoordinator.TryGetActiveController(
			session.Record.Id,
			out _,
			out _)
		&& (session.Record.Kind == AgentKind.Agy
			|| (session.Record.Kind is AgentKind.Codex or AgentKind.Claude
				&& !AgentResumeCommandExtractor.IsConcreteResumeCommand(session.Record.ResumeCommand)));

	private async Task<string?> CaptureResumeCommandUnderDeadlineAsync(
		SessionViewModel session,
		ResumeCaptureCancellation cancellation,
		Func<SessionViewModel, Task> showSessionTerminalAsync,
		CancellationToken cancellationToken)
	{
		try
		{
			if (!_runtimeCoordinator.TryGetActiveController(
					session.Record.Id,
					out var runtime,
					out var controller))
			{
				return null;
			}

			// A Linux Codex TUI may still be showing a permission prompt or a
			// pending draft. Resolve its writer lock before sending any input.
			if (OperatingSystem.IsLinux() && session.Record.Kind == AgentKind.Codex
				&& controller.ProcessId is int pid && !controller.HasChildExited)
			{
				var profile = AvaloniaMainShellController.SourceProfile(session.Record);
				var id = await Task.Run(() => ConversationTransfer.TryFindCodexThread(profile, pid), cancellationToken);
				if (id.HasValue && !controller.HasChildExited
					&& _runtimeCoordinator.TryGetRuntime(session.Record.Id, out var live) && ReferenceEquals(live, runtime)
					&& await TrySaveResumeCommandAsync(session,
						AgentResumeCommandExtractor.BindCodexThread(session.Record.ResumeCommand, id.Value), cancellationToken))
				{
					return null;
				}
			}
			await showSessionTerminalAsync(session);
			// Agy can switch conversations with /resume or /clear. Only trust the new exit line.
			if (session.Record.Kind == AgentKind.Agy)
			{
				if (controller.HasChildExited)
				{
					if (!await TrySaveResumeCommandFromRecentOutputAsync(session, runtime, cancellationToken))
					{
						await Task.Delay(TimeSpan.FromMilliseconds(300), _timeProvider, cancellationToken);
						await TrySaveResumeCommandFromRecentOutputAsync(session, runtime, cancellationToken);
					}
					return null;
				}
				// Enter on a trust or permission prompt would approve the selected action.
				if (!_viewModel.TerminalTabStatuses.TryGetScreenState(session.Record.Id, out var state)
					|| state.InputRequested || state.IsBusy || state.PromptIsEmpty == false || state.StablePromptIsEmpty != true)
				{
					return null;
				}
				runtime.ClearRecentOutput();
			}
			else if (await TrySaveResumeCommandFromRecentOutputAsync(session, runtime, cancellationToken))
			{
				return null;
			}

			await _reportStatusAsync($"Capturing resume session id: {session.Title}");
			if (!await _runtimeCoordinator.SubmitCommandAsync(
					session.Record.Id,
					"/exit",
					TimeSpan.FromMilliseconds(75),
					_timeProvider,
					cancellationToken))
			{
				return null;
			}

			var finalRead = false;
			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (await TrySaveResumeCommandFromRecentOutputAsync(session, runtime, cancellationToken)
					|| finalRead
					|| !_runtimeCoordinator.TryGetRuntime(session.Record.Id, out var current)
					|| !ReferenceEquals(current, runtime))
				{
					return null;
				}

				// Empty Agy conversations can exit without a resume line. ConPTY
				// may retain the pipe until disposal. Drain queued final chunks
				// briefly, then keep the previous command and proceed with shutdown.
				finalRead = session.Record.Kind == AgentKind.Agy && controller.HasChildExited;
				await Task.Delay(
					TimeSpan.FromMilliseconds(finalRead ? 300 : 100),
					_timeProvider,
					cancellationToken);
			}
		}
		catch (OperationCanceledException) when (
			cancellation.Deadline.IsCancellationRequested
			&& !cancellation.Caller.IsCancellationRequested)
		{
			return session.Record.Id;
		}
	}

	private readonly record struct ResumeCaptureCancellation(
		CancellationToken Deadline,
		CancellationToken Caller);

	/// <summary>Reads the final output of a detached session, including a user-initiated /exit.</summary>
	public async Task<bool> TrySaveResumeCommandFromRecentOutputAsync(
		SessionViewModel session,
		SessionRuntime runtime,
		CancellationToken cancellationToken)
	{
		var extracted = AgentResumeCommandExtractor.TryExtract(runtime.GetRecentOutput(), session.Record.Kind);
		var resumeId = AgentResumeCommandExtractor.TryGetResumeId(extracted);
		if (string.IsNullOrWhiteSpace(resumeId))
		{
			return false;
		}

		var resumeCommand = string.IsNullOrWhiteSpace(session.Record.ResumeCommand)
			? extracted
			: AgentResumeCommandExtractor.SetResumeCommandId(
				session.Record.ResumeCommand,
				resumeId,
				session.Record.Kind);
		return await TrySaveResumeCommandAsync(session, resumeCommand, cancellationToken);
	}

	private async Task<bool> TrySaveResumeCommandAsync(
		SessionViewModel session, string? resumeCommand, CancellationToken cancellationToken)
	{
		if (string.IsNullOrWhiteSpace(resumeCommand)
			|| !AgentResumeCommandExtractor.IsConcreteResumeCommand(resumeCommand))
		{
			return false;
		}

		if (!string.Equals(session.Record.ResumeCommand, resumeCommand, StringComparison.Ordinal))
		{
			await _viewModel.UpdateSessionResumeCommandAsync(session.Record.Id, resumeCommand, cancellationToken);
		}
		return true;
	}
}
