using Pact.Core.Agents;
using Pact.Core.Sessions;
using Pact.Infrastructure.Sessions;
using Pact.Presentation.Services;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Controllers;

internal sealed partial class AvaloniaMainShellController
{
	private bool _transferInProgress;
	internal string? AgyConversationHome { get; init; }

	internal static AgentProfileRecord SourceProfile(SessionRecord session) =>
		new(session.LaunchProfileId ?? "", session.Kind, session.Title, session.LaunchCommand, session.ResumeCommand, "")
		{
			NativeConfigDirectory = session.NativeConfigDirectory
		};

	internal IEnumerable<AgentProfileRecord> TransferTargets(SessionViewModel session)
	{
		var source = SourceProfile(session.Record);
		if (!ConversationTransfer.Supports(source))
		{
			yield break;
		}

		foreach (var target in ViewModel.ShellProfiles)
		{
			var current = source.Id.Length > 0
				? string.Equals(source.Id, target.Id, StringComparison.OrdinalIgnoreCase)
				: source.Kind == target.Kind && source.CommandTemplate == target.CommandTemplate
					&& string.IsNullOrWhiteSpace(target.NativeConfigDirectory);
			if (!current && ConversationTransfer.Supports(target)
				&& AgentResumeCommandExtractor.IsGenericResumeCommand(target.ResumeCommandTemplate, target.Kind)
				&& ConversationTransfer.Supports(target with { CommandTemplate = target.ResumeCommandTemplate! }))
			{
				yield return target;
			}
		}
	}

	internal async Task TransferSessionAsync(SessionViewModel source, AgentProfileRecord target, CancellationToken token = default)
	{
		ThrowIfRejectingInput();
		if (_transferInProgress || !ReferenceEquals(CurrentAgentFiles?.Session, source) || !TransferTargets(source).Contains(target))
		{
			return;
		}
		if (source.Indicator is TerminalTabIndicator.Busy or TerminalTabIndicator.InputRequested)
		{
			await ReportStatusAsync("Wait for the agent to finish its turn before transferring.");
			return;
		}

		_transferInProgress = true;
		try
		{
			var record = source.Record;
			var workspace = FindWorkspace(candidate => candidate.Sessions.Contains(source));
			if (workspace is null && !ViewModel.RootTabs.Sessions.Contains(source))
			{
				return;
			}

			var live = _runtimeCoordinator.TryGetActiveController(record.Id, out _, out var controller);
			if (live && controller?.ProcessId is null)
			{
				throw new InvalidOperationException("The terminal has no process ID.");
			}
			var pid = controller?.ProcessId;
			Guid? saved = Guid.TryParse(AgentResumeCommandExtractor.TryGetResumeId(record.ResumeCommand), out var id) ? id : null;
			await ReportStatusAsync($"Copying conversation to {target.DisplayName}…");
			using var conversation = await Task.Run(() => ConversationTransfer.CopyLocal(
				SourceProfile(record), target, record.WorkingDirectory, pid, saved, AgyConversationHome, token), token);
			ThrowIfRejectingInput();
			if (!ReferenceEquals(CurrentAgentFiles?.Session, source) || !TransferTargets(source).Contains(target))
			{
				await ReportStatusAsync("The source tab or destination profile changed. Transfer cancelled.");
				return;
			}

			var resume = AgentResumeCommandExtractor.SetResumeCommandId(target.ResumeCommandTemplate, conversation.Id.ToString(), target.Kind);
			var session = workspace is null
				? await ViewModel.CreateRootSessionAsync(target.Kind, target.DisplayName, record.WorkingDirectory,
					target.CommandTemplate, resume, token, target, record.FileLinks)
				: await ViewModel.CreateSessionAsync(Guid.NewGuid().ToString("N"), workspace.Id, target.Kind,
					target.DisplayName, record.WorkingDirectory, target.CommandTemplate, resume, token,
					launchProfile: target, fileLinks: record.FileLinks);
			conversation.Accept();

			await SelectSessionAsync(session, startIfNeeded: true, preferResumeCommand: true, cancellationToken: token);
			await ReportStatusAsync($"Opened a copy of {source.Title} in {target.DisplayName}.");
		}
		finally
		{
			_transferInProgress = false;
		}
	}
}
