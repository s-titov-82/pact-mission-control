using System.Text.Json;
using Pact.App.Avalonia.Lifecycle;
using Pact.Core.AgentControl;
using Pact.Core.Agents;
using Pact.Core.Presentation;
using Pact.Core.Sessions;
using Pact.Core.Terminal;
using Pact.Infrastructure.AgentControl;
using Pact.Infrastructure.Skills;
using Pact.Infrastructure.Storage;
using Pact.Presentation.Services;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Controllers;

/// <summary>
/// Starts session processes: the launch command and MCP injection for regular sessions, and the
/// one handler wiring every process start shares, the orchestrator's included.
/// </summary>
internal sealed class SessionLauncher(
	SessionRuntimeCoordinator runtimeCoordinator,
	ResumeCaptureService resumeCapture,
	ITerminalWebViewHost terminalHost,
	MainWindowViewModel viewModel,
	AgentControlTokenRegistry agentControlTokens,
	AppPaths appPaths,
	Func<Uri> agentControlAddress,
	bool agentControlEnabled,
	Func<string, IReadOnlyList<string>, Task<string?>> resolveCommandAsync,
	IUiTaskDispatcher uiTaskDispatcher,
	ObservedTaskGroup eventTasks,
	Action<string, string> onOutput,
	Func<string, Task> resetSnapshotBaselineAsync,
	Action<string> notifySessionDied,
	Func<string, Task> reportStatusAsync)
{
	private readonly SessionRuntimeCoordinator _runtimeCoordinator = runtimeCoordinator ?? throw new ArgumentNullException(nameof(runtimeCoordinator));
	private readonly ITerminalWebViewHost _terminalHost = terminalHost ?? throw new ArgumentNullException(nameof(terminalHost));
	private readonly MainWindowViewModel _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
	private readonly AgentControlTokenRegistry _agentControlTokens = agentControlTokens ?? throw new ArgumentNullException(nameof(agentControlTokens));
	private readonly AppPaths _appPaths = appPaths ?? throw new ArgumentNullException(nameof(appPaths));
	private readonly Func<Uri> _agentControlAddress = agentControlAddress ?? throw new ArgumentNullException(nameof(agentControlAddress));
	private readonly Func<string, IReadOnlyList<string>, Task<string?>> _resolveCommandAsync = resolveCommandAsync ?? throw new ArgumentNullException(nameof(resolveCommandAsync));
	private readonly IUiTaskDispatcher _uiTaskDispatcher = uiTaskDispatcher ?? throw new ArgumentNullException(nameof(uiTaskDispatcher));
	private readonly ObservedTaskGroup _eventTasks = eventTasks ?? throw new ArgumentNullException(nameof(eventTasks));
	private readonly Action<string, string> _onOutput = onOutput ?? throw new ArgumentNullException(nameof(onOutput));
	private readonly Func<string, Task> _resetSnapshotBaselineAsync = resetSnapshotBaselineAsync ?? throw new ArgumentNullException(nameof(resetSnapshotBaselineAsync));
	private readonly Action<string> _notifySessionDied = notifySessionDied ?? throw new ArgumentNullException(nameof(notifySessionDied));
	private readonly Func<string, Task> _reportStatusAsync = reportStatusAsync ?? throw new ArgumentNullException(nameof(reportStatusAsync));

	/// <summary>The Pact skill published at startup; read at each launch, since it is set after construction.</summary>
	public PactSkillPublication SkillPublication { get; set; } = PactSkillPublication.Empty;

	/// <summary>
	/// Resizes a session's live process, or starts one when <paramref name="startIfNeeded"/> asks for it.
	/// Automatic starts and resume commands suppress the Codex update menu.
	/// </summary>
	public async Task<SessionStartPlan> ActivateAsync(
		SessionViewModel session,
		bool startIfNeeded,
		bool preferResumeCommand,
		bool automaticStart,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(session);
		var startPlan = ShellProfileCommandPlanner.GetStartPlan(
			session.Record,
			preferResumeCommand);
		var runtime = _runtimeCoordinator.GetOrCreateRuntime(session.Record.Id);
		if (runtime.TryGetController(out var existingController)
			&& existingController.IsActive)
		{
			(var columns, var rows) = _terminalHost.GetCurrentSize(session.Record.Id);
			await existingController.ResizeAsync(columns, rows);
			return startPlan;
		}
		if (!startIfNeeded)
		{
			return startPlan;
		}

		var injection = CreateAgentLaunchInjection(session.Record, startPlan.CommandLine);
		TerminalStartOptions options;
		try
		{
			List<string> diagnostics = [];
			if (session.Record.Kind == AgentKind.Agy)
			{
				injection = AgyAgentControl.PreserveAllowedTools(_appPaths.SessionTempDirectory, session.Record.Id, injection, diagnostics.Add);
			}
			injection = await ApplyProfileSettingsAsync(session, startPlan.CommandLine, injection, diagnostics.Add, cancellationToken);
			if (diagnostics.Count > 0)
			{
				await _reportStatusAsync(string.Join(Environment.NewLine, diagnostics));
			}
			if (session.Record.Kind == AgentKind.Codex && (automaticStart || startPlan.Mode != TerminalStartMode.Normal))
			{
				// This override applies to the launched process and lets unattended starts reach readiness.
				injection = injection with { Arguments = [.. injection.Arguments, "-c", "check_for_update_on_startup=false"] };
			}
			injection = CodexEmbeddedMode.Apply(session.Record.Kind, startPlan.CommandLine, injection);
			var commandLine = await _resolveCommandAsync(startPlan.CommandLine, injection.Arguments);
			if (string.IsNullOrWhiteSpace(commandLine))
			{
				throw new InvalidOperationException("Session has no launch command.");
			}

			(var startColumns, var startRows) = _terminalHost.GetCurrentSize(session.Record.Id);
			options = new(commandLine, session.Record.WorkingDirectory, startColumns, startRows, injection.EnvironmentVariables);
		}
		catch
		{
			RevokeAgentControl(session.Record.Id);
			throw;
		}
		try
		{
			// Old-process readiness must be cleared before any new-process screen can arrive.
			_viewModel.TerminalTabStatuses.OnSessionStarted(
				session.Record.Id,
				startPlan.Mode,
				DateTimeOffset.UtcNow);
			// The first stable screen can arrive while the Running record is being saved.
			_viewModel.TerminalTabStatuses.OnLifecycleChanged(
				session.Record.Id, SessionStatus.Running, DateTimeOffset.UtcNow);
			await StartProcessAsync(
				session.Record.Id,
				session.Record.Kind,
				options,
				OnControllerExited,
				cancellationToken);
			await _viewModel.UpdateSessionStatusAsync(session.Record.Id, SessionStatus.Running, cancellationToken);
			session.LastStartedMode = startPlan.Mode;
			return startPlan;
		}
		catch
		{
			await StopAsync(session.Record.Id);
			_viewModel.TerminalTabStatuses.OnLifecycleChanged(
				session.Record.Id, session.Record.Status, DateTimeOffset.UtcNow);
			throw;
		}
	}

	/// <summary>
	/// Starts a process with the handlers every session shares: output to the terminal, a snapshot
	/// baseline reset on submit, and input and viewport facts to the tab status.
	/// </summary>
	public Task StartProcessAsync(
		string sessionId,
		AgentKind kind,
		TerminalStartOptions options,
		Action<string, TerminalController> exited,
		CancellationToken cancellationToken)
	{
		void OutputHandler(object? _, string text)
		{
			_onOutput(sessionId, text);
		}

		Task InputWritingHandler(string input)
		{
			return AgentKeyEncoder.IsSubmit(input)
				? _resetSnapshotBaselineAsync(sessionId)
				: Task.CompletedTask;
		}

		void InputWrittenHandler(object? _, (string Input, PromptSender Sender) input)
		{
			_viewModel.TerminalTabStatuses.OnUserInput(
				sessionId,
				input.Input,
				DateTimeOffset.UtcNow,
				input.Sender);
		}

		void ViewportChangedHandler(object? _, TerminalViewportChangedEventArgs args)
		{
			_viewModel.TerminalTabStatuses.OnViewportChanged(
				sessionId,
				args.Columns,
				args.Rows,
				DateTimeOffset.UtcNow);
		}

		return _runtimeCoordinator.StartAsync(
			sessionId,
			kind,
			options,
			exited,
			OutputHandler,
			InputWritingHandler,
			InputWrittenHandler,
			ViewportChangedHandler,
			cancellationToken);
	}

	/// <summary>Revokes access immediately, then removes any files the running CLI held open.</summary>
	public async Task StopAsync(string sessionId)
	{
		_agentControlTokens.Revoke(sessionId);
		try
		{
			await _runtimeCoordinator.StopAsync(sessionId);
		}
		finally
		{
			if (!_runtimeCoordinator.TryGetRuntime(sessionId, out _))
			{
				AgyAgentControl.Remove(_appPaths.SessionTempDirectory, sessionId);
			}
		}
	}

	private void RevokeAgentControl(string sessionId)
	{
		_agentControlTokens.Revoke(sessionId);
		AgyAgentControl.Remove(_appPaths.SessionTempDirectory, sessionId);
	}

	private LaunchInjection CreateAgentLaunchInjection(SessionRecord session, string commandLine)
	{
		RevokeAgentControl(session.Id);
		if (session.Kind == AgentKind.Agy)
		{
			AgyAgentControl.EnsureClean(_appPaths.SessionTempDirectory, session.Id);
		}
		var argumentTemplate = agentControlEnabled
			? AgentControlArgumentTemplates.For(session.Kind, commandLine)
			: null;
		IReadOnlyList<string> instructionArguments =
			PactInstructionComposer.BuildArguments(
				session.Kind,
				agentControlEnabled,
				SkillPublication);
		if (argumentTemplate is not { Count: > 0 })
		{
			return new LaunchInjection(
				instructionArguments,
				new Dictionary<string, string>(StringComparer.Ordinal));
		}

		var token = _agentControlTokens.Issue(session.Id);
		try
		{
			return AgentControlLaunchInjection.Create(
				argumentTemplate,
				instructionArguments,
				session.Kind == AgentKind.Agy ? _appPaths.SessionTempDirectory : _appPaths.AgentControlDirectory,
				session.Id,
				_agentControlAddress(),
				token,
				SkillPublication);
		}
		catch
		{
			RevokeAgentControl(session.Id);
			throw;
		}
	}

	private Task<LaunchInjection> ApplyProfileSettingsAsync(SessionViewModel session, string commandLine, LaunchInjection injection,
		Action<string> reportDiagnostic, CancellationToken cancellationToken)
	{
		var record = session.Record;
		var id = record.LaunchProfileId;
		if (id is { Length: 0 })
		{
			return Task.FromResult(injection);
		}
		if (id is null)
		{
			// Older records stored the command only. An ambiguous profile cannot own a project rule.
			var matches = _viewModel.ShellProfiles.Where(candidate => candidate.Kind == record.Kind
				&& candidate.CommandTemplate == record.LaunchCommand
				&& string.IsNullOrWhiteSpace(candidate.NativeConfigDirectory)).Take(2).ToArray();
			if (matches.Length != 1)
			{
				return Task.FromResult(injection);
			}
			id = matches[0].Id;
		}
		var saved = new AgentProfileRecord(id, record.Kind, record.Title, commandLine, record.ResumeCommand, string.Empty)
		{ NativeConfigDirectory = record.NativeConfigDirectory };
		var directory = session.IsRootItem ? null : session.ProjectRootPath ?? record.WorkingDirectory;
		return Task.Run(() =>
		{
			var launch = new SkillActivationService(_appPaths).ComposeLaunch(saved, directory, injection, reportDiagnostic, record.WorkingDirectory, record.Id);
			var catalog = new McpCatalogService(_appPaths);
			try
			{
				return catalog.ComposeLaunch(saved, directory, launch, session.IsRootItem ? null : record.WorkingDirectory, record.Id, reportDiagnostic);
			}
			catch (ClaudeSettingsArgumentException exception)
			{
				reportDiagnostic($"Could not apply the MCP catalog for this launch. {exception.Message}");
				return launch;
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
			{
				reportDiagnostic($"Could not apply the MCP catalog for this launch. Check {catalog.SettingsPath}.");
				return launch;
			}
		}, cancellationToken);
	}

	private void OnControllerExited(string sessionId, TerminalController controller) =>
		_eventTasks.TryRun(
			"terminal-exit",
			() => HandleControllerExitedAsync(sessionId, controller),
			exception => _reportStatusAsync(
				$"Terminal exit cleanup failed: {exception.Message}"));

	private async Task HandleControllerExitedAsync(
		string sessionId,
		TerminalController controller)
	{
		_runtimeCoordinator.TryGetRuntime(sessionId, out var runtime);
		if (!await _runtimeCoordinator.HandleControllerExitedAsync(
				sessionId,
				controller))
		{
			return;
		}

		await _uiTaskDispatcher.InvokeAsync(async () =>
		{
			// Disposal can finish after a replacement launch or a deliberate pause.
			// Check on the same dispatcher that creates the new runtime and issues its token.
			if (_runtimeCoordinator.TryGetRuntime(sessionId, out _)
				|| _viewModel.FindSession(sessionId) is not { } session
				|| session.Record.Status == SessionStatus.Stopped)
			{
				return;
			}
			RevokeAgentControl(sessionId);
			_notifySessionDied(sessionId);
			if (runtime is not null && session.Record.Kind == AgentKind.Agy)
			{
				await resumeCapture.TrySaveResumeCommandFromRecentOutputAsync(session, runtime, CancellationToken.None);
			}
			if (_runtimeCoordinator.TryGetRuntime(sessionId, out _) || session.Record.Status == SessionStatus.Stopped)
			{
				return;
			}
			await _viewModel.UpdateSessionStatusAsync(
				sessionId,
				SessionStatus.Exited,
				CancellationToken.None);
		});
	}
}
