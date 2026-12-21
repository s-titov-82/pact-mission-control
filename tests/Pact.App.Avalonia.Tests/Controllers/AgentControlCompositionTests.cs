using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pact.App.Avalonia.Controllers;
using Pact.App.Avalonia.Tests.Fakes;
using Pact.Core.AgentControl;
using Pact.Core.Agents;
using Pact.Core.Platform;
using Pact.Core.Projects;
using Pact.Core.Reviews;
using Pact.Core.Sessions;
using Pact.Core.Terminal;
using Pact.Core.Workspaces;
using Pact.Infrastructure.AgentControl;
using Pact.Infrastructure.Storage;
using Pact.Presentation.Services.Reviews;
using Pact.Presentation.Services.WebMonitoring;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Tests.Controllers;

public sealed class AgentControlCompositionTests
{
	[Test]
	public async Task Agy_transfer_opens_an_independent_conversation_with_file_links_and_two_active_tokens()
	{
		string? directory = null;
		await using CompositionFixture fixture = new(false, (command, args) =>
		{
			if (args is ["--add-dir", var path, ..])
			{
				directory = path;
			}
			return Task.FromResult<string?>(command);
		});
		fixture.NextBackend = new FakeTerminalBackend { ProcessId = Environment.ProcessId };
		await fixture.InitializeAsync();
		var source = fixture.ViewModel.SelectedSession!;
		var home = source.Record.WorkingDirectory;
		var link = new AgentFileLink(Path.Combine(home, "report.md"), "Report", DateTimeOffset.UtcNow);
		source.UpdateRecord(source.Record with { NativeConfigDirectory = home, FileLinks = [link] });
		var id = Guid.NewGuid();
		var locks = Directory.CreateDirectory(Path.Combine(home, "thread-writer-locks"));
		using var handle = File.Open(Path.Combine(locks.FullName, $"{id}.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
		var sessions = Directory.CreateDirectory(Path.Combine(home, "sessions"));
		var log = Path.Combine(sessions.FullName, $"rollout-test-{id}.jsonl");
		File.WriteAllText(log, """
			{"type":"session_meta","payload":{"source":"cli"}}
			{"type":"event_msg","timestamp":"2026-03-01T10:00:00Z","payload":{"type":"user_message","message":"PactQuestionMarker"}}
			""");
		var agy = SettingsFileStore.CreateDefaultShellProfiles().Single(item => item.Kind == AgentKind.Agy);
		fixture.ViewModel.ReplaceShellProfiles([agy]);
		var previous = fixture.TokenOf(source.Record.Id);
		var backend = fixture.Backends.Last();
		backend.EmitOutput("Ready");
		await backend.FirstOutputProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));
		fixture.Host.RaiseScreenSnapshotReceived(source.Record.Id, "\n──────────────────────────────\n❯", stable: true);
		await fixture.Controller.GetEventTasks().WaitForIdleAsync();
		await fixture.Controller.TransferSessionAsync(source, agy);
		var copy = fixture.ViewModel.SelectedSession!;
		copy.Record.Kind.ShouldBe(AgentKind.Agy);
		var newId = Guid.Parse(Pact.Presentation.Services.AgentResumeCommandExtractor.TryGetResumeId(copy.Record.ResumeCommand)!);
		newId.ShouldNotBe(id);
		var database = Path.Combine(fixture.Paths.RootDirectory, "antigravity-cli", "conversations", $"{newId}.db");
		File.Exists(database).ShouldBeTrue();
		copy.Record.FileLinks.ShouldHaveSingleItem().ShouldBe(link);
		source.Record.FileLinks.ShouldHaveSingleItem().ShouldBe(link);
		var current = AgyToken(directory.ShouldNotBeNull());
		current.ShouldNotBe(previous);
		(await fixture.PostInitializeAsync(previous)).ShouldBe(HttpStatusCode.OK);
		(await fixture.PostInitializeAsync(current)).ShouldBe(HttpStatusCode.OK);
		fixture.Backends.Last().LastStartOptions!.CommandLine.ShouldContain($"--conversation {newId}");
	}

	[Test]
	public async Task Project_link_tools_use_the_token_owner_and_do_not_open_or_select_web_tabs()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		await fixture.StartSessionAsync(CompositionFixture.SessionB);
		var selected = fixture.ViewModel.SelectedSession;
		var added = await fixture.InvokeToolAsync(CompositionFixture.SessionA, "pact_add_project_link",
			new JsonObject { ["title"] = "MR 42", ["url"] = "https://EXAMPLE.COM:443/42", ["kind"] = "merge_request" });
		added.IsError.ShouldBeFalse(added.Text);
		var own = await fixture.InvokeToolAsync(CompositionFixture.SessionA, "pact_list_project_links", new JsonObject());
		var other = await fixture.InvokeToolAsync(CompositionFixture.SessionB, "pact_list_project_links", new JsonObject());
		own.IsError.ShouldBeFalse(own.Text);
		other.IsError.ShouldBeFalse(other.Text);
		JsonNode.Parse(own.Text)!.AsArray().ShouldHaveSingleItem()!["url"]!.GetValue<string>().ShouldBe("https://example.com/42");
		JsonNode.Parse(other.Text)!.AsArray().ShouldBeEmpty();
		fixture.ViewModel.Workspaces.Single(project => project.Id == CompositionFixture.ProjectA).Links.ShouldHaveSingleItem().Title.ShouldBe("MR 42");
		fixture.ViewModel.Workspaces.SelectMany(project => project.WebPages).ShouldBeEmpty();
		fixture.ViewModel.SelectedSession.ShouldBeSameAs(selected);
	}

	private static readonly JsonObject PlanReviewArguments = new()
	{
		["scenarioId"] = "plan-review",
		["reviewProfileId"] = "codex-high",
		["target"] = "HEAD",
		["maxIterations"] = 1
	};

	[Test]
	public async Task Notes_tools_read_replace_and_reject_stale_revisions_without_selecting_notes()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();
		var selectedSession = fixture.ViewModel.SelectedSession;
		var workspace = fixture.ViewModel.Workspaces.Single();
		workspace.Notes.ShouldBeEmpty();

		var firstRead = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_get_notes",
			new JsonObject());
		var firstSnapshot = JsonNode.Parse(firstRead.Text)!;
		var firstRevision = firstSnapshot["revision"]!.GetValue<string>();

		var replace = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_replace_notes",
			new JsonObject
			{
				["text"] = "replacement",
				["expectedRevision"] = firstRevision
			});
		replace.IsError.ShouldBeFalse(replace.Text);

		var secondRead = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_get_notes",
			new JsonObject());
		var secondSnapshot = JsonNode.Parse(secondRead.Text)!;
		secondSnapshot["text"]!.GetValue<string>().ShouldBe("replacement");
		secondSnapshot["revision"]!.GetValue<string>().ShouldNotBe(firstRevision);

		var staleReplace = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_replace_notes",
			new JsonObject
			{
				["text"] = "stale overwrite",
				["expectedRevision"] = firstRevision
			});
		staleReplace.IsError.ShouldBeTrue();
		staleReplace.Text.ShouldContain("notes-conflict");
		fixture.NotesOf(CompositionFixture.ProjectA).ShouldBe("replacement");
		workspace.Notes.ShouldBeEmpty();
		fixture.ViewModel.SelectedSession.ShouldBeSameAs(selectedSession);
		fixture.ViewModel.SelectedProjectNote.ShouldBeNull();
	}

	[Test]
	public async Task ToolCallsFromTwoSessionsReachTheirOwnProjects()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		await fixture.StartSessionAsync(CompositionFixture.SessionB);

		await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_append_note",
			new JsonObject { ["text"] = "note-a" });
		await fixture.InvokeToolAsync(
			CompositionFixture.SessionB,
			"pact_append_note",
			new JsonObject { ["text"] = "note-b" });

		fixture.NotesOf(CompositionFixture.ProjectA).ShouldContain("note-a");
		fixture.NotesOf(CompositionFixture.ProjectA).ShouldNotContain("note-b");
		fixture.NotesOf(CompositionFixture.ProjectB).ShouldContain("note-b");
	}

	[Test]
	public async Task OpenWebTabCreatesThePageUnderTheCallingSessionsProject()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();

		var result = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_open_web_tab",
			new JsonObject
			{
				["url"] = "https://example.test/review",
				["title"] = "Review"
			});

		result.IsError.ShouldBeFalse();
		var project = fixture.ViewModel.Workspaces.Single(
			workspace => workspace.Id == CompositionFixture.ProjectA);
		project.WebPages.ShouldHaveSingleItem().Title.ShouldBe("Review");
		fixture.ViewModel.Workspaces.Single(
			workspace => workspace.Id == CompositionFixture.ProjectB)
			.WebPages.ShouldBeEmpty();
	}

	[Test]
	public async Task An_approved_review_offers_its_log_without_switching_from_another_project()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		var backendCount = fixture.Backends.Count;
		var requestTask = fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			PlanReviewArguments);
		await fixture.MakeLatestReviewerReadyAsync(backendCount);
		var request = await requestTask;
		request.IsError.ShouldBeFalse(request.Text);
		var reviewer = fixture.Reviewer();
		fixture.RecordLatestBackend(reviewer.Record.Id);
		fixture.ViewModel.SelectedSession?.Record.Id.ShouldNotBe(reviewer.Record.Id);

		var turn = await fixture.InvokeToolAsync(reviewer.Record.Id, "pact_get_review_turn", new JsonObject());
		turn.IsError.ShouldBeFalse(turn.Text);
		var turnId = (string)JsonNode.Parse(turn.Text)!["turnId"]!;
		await fixture.StartSessionAsync(CompositionFixture.SessionB);
		var submitted = await fixture.InvokeToolAsync(
			reviewer.Record.Id,
			"pact_submit_review_turn",
			new JsonObject { ["turnId"] = turnId, ["text"] = "Looks right.", ["approved"] = true });

		submitted.IsError.ShouldBeFalse(submitted.Text);
		fixture.Sessions(CompositionFixture.ProjectA).ShouldNotContain(session => session.Record.Id == reviewer.Record.Id);
		var log = Directory.GetFiles(Path.Combine(fixture.RootOf(CompositionFixture.ProjectA), ".pact", "reviews"), "*.md")
			.ShouldHaveSingleItem();
		(await File.ReadAllTextAsync(log)).ShouldContain("Looks right.");
		fixture.Controller.PresentedSurface.ShouldBeOfType<PresentedSurface.Terminal>()
			.Session.Record.Id.ShouldBe(CompositionFixture.SessionB);
		var card = fixture.ViewModel.Attention.Items.Single(item => item.IsReviewResult);
		card.Workspace!.Id.ShouldBe(CompositionFixture.ProjectA);
		var result = card.Target.ShouldBeOfType<ReviewResult>();
		result.State.ShouldBe(ReviewState.Completed);
		result.RelativePath.ShouldBe($".pact/reviews/{Path.GetFileName(log)}");
	}

	[Test]
	public async Task Closing_a_reviewer_tab_aborts_the_review_rather_than_failing_it()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();
		var backendCount = fixture.Backends.Count;
		var requestTask = fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			PlanReviewArguments);
		await fixture.MakeLatestReviewerReadyAsync(backendCount);
		(await requestTask).IsError.ShouldBeFalse();

		await fixture.Controller.CloseSessionAsync(fixture.Reviewer());

		var turn = await fixture.InvokeToolAsync(CompositionFixture.SessionA, "pact_get_review_turn", new JsonObject());
		((string?)JsonNode.Parse(turn.Text)!["state"]).ShouldBe("Aborted");
		((string?)JsonNode.Parse(turn.Text)!["endReason"]).ShouldBe("reviewer tab closed");
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task Closing_a_review_participant_offers_the_log_and_follows_normal_close_navigation(bool current)
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		var count = fixture.Backends.Count;
		var requesting = fixture.InvokeToolAsync(CompositionFixture.SessionA, "pact_request_review", PlanReviewArguments);
		await fixture.MakeLatestReviewerReadyAsync(count);
		(await requesting).IsError.ShouldBeFalse();
		var reviewer = fixture.Reviewer();
		var owner = fixture.ViewModel.Workspaces.Single(p => p.Id == CompositionFixture.ProjectA);
		var other = fixture.ViewModel.Workspaces.Single(p => p.Id == CompositionFixture.ProjectB);
		if (current)
		{ await fixture.Controller.SelectSessionAsync(reviewer, startIfNeeded: false); }
		else
		{ await fixture.Controller.OpenProjectScreenAsync(other, ProjectScreenTab.Overview); }
		await fixture.Controller.CloseSessionAsync(reviewer);
		var screen = fixture.Controller.CurrentProjectScreen.ShouldNotBeNull();
		screen.Workspace.ShouldBeSameAs(current ? owner : other);
		screen.SelectedTab.ShouldBe(ProjectScreenTab.Overview);
		var card = fixture.ViewModel.Attention.Items.Single(item => item.IsReviewResult);
		card.Workspace.ShouldBeSameAs(owner);
		card.Target.ShouldBeOfType<ReviewResult>().State.ShouldBe(ReviewState.Aborted);
	}

	[Test]
	public async Task A_session_in_a_review_cannot_request_another()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();
		var backendCount = fixture.Backends.Count;
		var firstTask = fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			PlanReviewArguments);
		await fixture.MakeLatestReviewerReadyAsync(backendCount);
		(await firstTask).IsError.ShouldBeFalse();

		var second = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			PlanReviewArguments);

		second.IsError.ShouldBeTrue();
		second.Text.ShouldContain("review-already-active");
	}

	[Test]
	public async Task A_second_request_while_the_reviewer_starts_is_refused()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();
		FakeTerminalBackend blockedReviewer = new()
		{
			StartBlocker = new TaskCompletionSource(
				TaskCreationOptions.RunContinuationsAsynchronously)
		};
		fixture.NextBackend = blockedReviewer;

		var first = fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			PlanReviewArguments);
		await blockedReviewer.StartStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

		var second = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			PlanReviewArguments);

		second.IsError.ShouldBeTrue();
		second.Text.ShouldContain("review-already-active");
		blockedReviewer.StartBlocker.SetResult();
		await fixture.MakeReviewerReadyAsync(blockedReviewer);
		var firstResult = await first;
		firstResult.IsError.ShouldBeFalse(firstResult.Text);
		fixture.Sessions(CompositionFixture.ProjectA)
			.Count(session => session.Title.StartsWith("Review ·", StringComparison.Ordinal))
			.ShouldBe(1);
	}

	[Test]
	public async Task A_reviewer_that_fails_to_start_keeps_its_tab()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();
		FakeTerminalBackend failedReviewer = new()
		{
			StartFailure = new InvalidOperationException("start failed")
		};
		fixture.NextBackend = failedReviewer;

		var result = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			PlanReviewArguments);

		result.IsError.ShouldBeTrue();
		result.Text.ShouldContain("review-start-failed");
		fixture.Reviewer().ShouldNotBeNull();
	}

	[TestCase(AgentKind.Claude, "claude-personal --model claude-opus-5", "claude-personal --model claude-opus-5")]
	[TestCase(AgentKind.Codex, "codex-personal --model gpt-5.4", "codex-personal --model gpt-5.4 --approve-for-me")]
	[TestCase(AgentKind.Codex, "codex-pt --approve-for-me --model gpt-5", "codex-pt --approve-for-me --model gpt-5")]
	public async Task ReviewerProfileCommandUsesTheSharedTerminalLaunchResolver(AgentKind kind, string commandLine, string expected)
	{
		List<(string Command, IReadOnlyList<string> Arguments)> resolvedCommands = [];
		await using CompositionFixture fixture = new(
			twoProjects: false,
			(command, arguments) =>
			{
				resolvedCommands.Add((command, arguments));
				return Task.FromResult<string?>($"resolved::{command}::{arguments.Count}");
			});
		await fixture.WriteReviewProfilesAsync(
			new ReviewProfile(
				"claude-personal-opus",
				"Claude Personal Opus",
				kind,
				commandLine));
		await fixture.InitializeAsync();

		var backendCount = fixture.Backends.Count;
		var resultTask = fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			new JsonObject
			{
				["scenarioId"] = "plan-review",
				["reviewProfileId"] = "claude-personal-opus",
				["target"] = "HEAD",
				["maxIterations"] = 1
			});
		await fixture.MakeLatestReviewerReadyAsync(backendCount, showStartupTrust: true);
		var result = await resultTask;

		result.IsError.ShouldBeFalse(result.Text);
		var reviewerCommand = resolvedCommands.Single(call =>
			call.Command.StartsWith(
				commandLine,
				StringComparison.Ordinal));
		reviewerCommand.Command.ShouldBe(expected);
		if (kind == AgentKind.Codex)
		{
			reviewerCommand.Arguments.ShouldContain("check_for_update_on_startup=false");
		}
		else
		{
			reviewerCommand.Arguments.ShouldContain("--mcp-config");
			reviewerCommand.Arguments.ShouldContain("--append-system-prompt");
			reviewerCommand.Arguments.ShouldNotContain("check_for_update_on_startup=false");
		}
		reviewerCommand.Arguments.ShouldContain(argument =>
			argument.Contains("PactMcpSkill.md", StringComparison.Ordinal)
			&& argument.Contains("PactCommonSkill.md", StringComparison.Ordinal));
		fixture.Backends[^1].LastStartOptions!.CommandLine.ShouldBe(
			$"resolved::{reviewerCommand.Command}::{reviewerCommand.Arguments.Count}");
	}

	[Test]
	public async Task StoppingASessionRevokesItsToken()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		var token = fixture.TokenOf(CompositionFixture.SessionA);
		var session = fixture.ViewModel.FindSession(CompositionFixture.SessionA)!;

		await fixture.Controller.CloseSessionAsync(session);

		(await fixture.PostInitializeAsync(token)).ShouldBe(HttpStatusCode.Unauthorized);
	}

	[Test]
	public async Task ExecutedRequestsRaiseAStatusNotification()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		List<string> messages = [];
		fixture.Controller.StatusMessage += (_, message) => messages.Add(message);
		await fixture.InitializeAsync();

		await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_append_note",
			new JsonObject { ["text"] = "status" });

		messages.ShouldContain(message => message == "Agent action: notes updated");
	}

	[Test]
	public async Task Connected_client_re_lists_changed_review_profiles_without_terminal_restart()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		FakeTerminalBackend originalBackend =
			fixture.BackendOf(CompositionFixture.SessionA);
		await using CompositionFixture.AgentNotificationStream stream =
			await fixture.OpenNotificationStreamAsync(CompositionFixture.SessionA);

		(await fixture.ReviewProfileIdsAsync(CompositionFixture.SessionA))
			.ShouldNotContain("personal-opus");
		await fixture.WriteReviewProfilesAsync(
			new ReviewProfile(
				"personal-opus",
				"Personal Opus",
				AgentKind.Claude,
				"claude-personal --model opus"));

		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeTrue();

		(await stream.ReadNextDataAsync())
			.ShouldContain("notifications/tools/list_changed");
		(await fixture.ReviewProfileIdsAsync(CompositionFixture.SessionA))
			.ShouldContain("personal-opus");
		fixture.BackendOf(CompositionFixture.SessionA).ShouldBeSameAs(originalBackend);
		fixture.Backends.Count.ShouldBe(1);
	}

	[Test]
	public async Task Review_profile_metadata_change_does_not_publish_tool_list_change()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		await fixture.WriteReviewProfilesAsync(
			new ReviewProfile("stable", "Before", AgentKind.Claude, "claude --model sonnet"));
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeTrue();
		await using CompositionFixture.AgentNotificationStream stream =
			await fixture.OpenNotificationStreamAsync(CompositionFixture.SessionA);

		await fixture.WriteReviewProfilesAsync(
			new ReviewProfile("stable", "After", AgentKind.Codex, "codex --model gpt-5"));
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeTrue();
		await fixture.Controller.DisposeAsync();

		(await stream.ReadAllDataUntilClosedAsync()).ShouldBeEmpty();
	}

	[Test]
	public async Task Malformed_review_profiles_publish_empty_catalog_change()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		await fixture.WriteReviewProfilesAsync(
			new ReviewProfile("stable", "Stable", AgentKind.Claude, "claude"));
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeTrue();
		await using CompositionFixture.AgentNotificationStream stream =
			await fixture.OpenNotificationStreamAsync(CompositionFixture.SessionA);

		await fixture.WriteReviewProfilesJsonAsync("{");
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeTrue();

		(await stream.ReadNextDataAsync())
			.ShouldContain("notifications/tools/list_changed");
		(await fixture.ReviewProfileIdsAsync(CompositionFixture.SessionA))
			.ShouldBeEmpty();
	}

	[Test]
	public async Task Failed_review_profile_refresh_retains_catalog_without_notification()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		await fixture.WriteReviewProfilesAsync(
			new ReviewProfile("stable", "Stable", AgentKind.Claude, "claude"));
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeTrue();
		await using CompositionFixture.AgentNotificationStream stream =
			await fixture.OpenNotificationStreamAsync(CompositionFixture.SessionA);

		using FileStream profileLock = fixture.OpenReviewProfilesExclusiveLock();
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeFalse();
		(await fixture.ReviewProfileIdsAsync(CompositionFixture.SessionA))
			.ShouldBe(["stable"]);
		await fixture.Controller.DisposeAsync();

		(await stream.ReadAllDataUntilClosedAsync()).ShouldBeEmpty();
	}

	[Test]
	public async Task Connected_client_re_lists_changed_scenarios()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		ScenarioDefinition custom = ScenarioDefinitionStore.LoadDefaultDefinitions()[0] with
		{
			Id = "custom-review",
			Name = "Custom review"
		};
		await using CompositionFixture.AgentNotificationStream stream =
			await fixture.OpenNotificationStreamAsync(CompositionFixture.SessionA);

		await fixture.WriteScenariosAsync(custom);
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeTrue();

		(await stream.ReadNextDataAsync())
			.ShouldContain("notifications/tools/list_changed");
		(await fixture.ScenarioIdsAsync(CompositionFixture.SessionA))
			.ShouldBe(["custom-review"]);
	}

	[Test]
	public async Task Malformed_scenarios_publish_fallback_catalog_change()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		ScenarioDefinition custom = ScenarioDefinitionStore.LoadDefaultDefinitions()[0] with
		{
			Id = "custom-review",
			Name = "Custom review"
		};
		await fixture.WriteScenariosAsync(custom);
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeTrue();
		await using CompositionFixture.AgentNotificationStream stream =
			await fixture.OpenNotificationStreamAsync(CompositionFixture.SessionA);

		await fixture.WriteScenariosJsonAsync("{");
		(await fixture.Controller.ReloadExternalSettingsAsync()).ShouldBeFalse();

		(await stream.ReadNextDataAsync())
			.ShouldContain("notifications/tools/list_changed");
		(await fixture.ScenarioIdsAsync(CompositionFixture.SessionA))
			.ShouldNotContain("custom-review");
	}

	[Test]
	public async Task AQualifiedProfileReachesTheBackendCommandAndEnvironment()
	{
		await using CompositionFixture fixture = new(twoProjects: true);

		await fixture.InitializeAsync();

		var started = fixture.BackendOf(CompositionFixture.SessionA).LastStartOptions!;
		started.CommandLine.ShouldContain("mcp_servers.pact.url=http://127.0.0.1:");
		started.CommandLine.ShouldNotContain(fixture.TokenOf(CompositionFixture.SessionA));
		started.EnvironmentVariables!["PACT_SESSION_ID"]
			.ShouldBe(CompositionFixture.SessionA);
	}

	[Test]
	public async Task MalformedMcpCatalogReportsItsPathAndStillStartsTheSession()
	{
		await using CompositionFixture fixture = new(twoProjects: true, launchProfileId: "codex");
		var catalogPath = new McpCatalogService(fixture.Paths).SettingsPath;
		Directory.CreateDirectory(fixture.Paths.SettingsDirectory);
		await File.WriteAllTextAsync(catalogPath, "{");
		List<string> messages = [];
		fixture.Controller.StatusMessage += (_, message) => messages.Add(message);
		await fixture.InitializeAsync();

		messages.Any(message => message.Contains(catalogPath, StringComparison.Ordinal)).ShouldBeTrue();
		fixture.BackendOf(CompositionFixture.SessionA).LastStartOptions!.CommandLine.ShouldContain("mcp_servers.pact.url=");
	}

	[TestCase(true)]
	[TestCase(false)]
	public async Task Restore_and_manual_resume_suppress_Codex_updates_but_manual_fresh_start_does_not(bool agentControlEnabled)
	{
		List<(string Command, IReadOnlyList<string> Arguments)> calls = [];
		await using CompositionFixture fixture = new(
			twoProjects: true,
			(command, arguments) =>
			{
				calls.Add((command, arguments.ToArray()));
				return Task.FromResult<string?>(command);
			},
			agentControlEnabled: agentControlEnabled);
		await new SessionRestorationStore(fixture.Paths.SessionRestorationPath).SaveAsync(
			new([CompositionFixture.SessionA], [], [], new(CompositionFixture.ProjectA, CompositionFixture.SessionA), false),
			CancellationToken.None);
		await fixture.InitializeAsync();

		var resumed = calls.Single(call =>
			call.Command.StartsWith("codex resume ", StringComparison.Ordinal)
			&& call.Arguments.Count > 0);
		resumed.Arguments.Count(argument =>
			argument.StartsWith("developer_instructions=", StringComparison.Ordinal)).ShouldBe(1);
		resumed.Arguments.Count(argument => argument == "check_for_update_on_startup=false").ShouldBe(1);
		var resumedUpdateIndex = resumed.Arguments.ToList().IndexOf("check_for_update_on_startup=false");
		resumed.Arguments[resumedUpdateIndex - 1].ShouldBe("-c");

		var session = fixture.ViewModel.FindSession(CompositionFixture.SessionA)!;
		await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: true);
		var manualResume = calls.Last(call => call.Command.StartsWith("codex resume ", StringComparison.Ordinal));
		manualResume.Arguments.ShouldContain("check_for_update_on_startup=false");

		await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: false);
		var fresh = calls.Last(call => call.Command == "codex --model gpt-5.4");
		fresh.Arguments.Count(argument =>
			argument.StartsWith("developer_instructions=", StringComparison.Ordinal)).ShouldBe(1);
		fresh.Arguments.ShouldNotContain("check_for_update_on_startup=false");

		await fixture.ViewModel.UpdateSessionResumeCommandAsync(
			CompositionFixture.SessionA, "invalid resume command", TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: true);
		var fallback = calls[^1];
		fallback.Command.ShouldBe(fresh.Command);
		fallback.Arguments.ShouldNotContain("check_for_update_on_startup=false");
	}

	[Test]
	public async Task Manual_start_confirms_only_the_startup_trust_dialog_once_per_process()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();
		const string sessionId = CompositionFixture.SessionA;
		var session = fixture.ViewModel.FindSession(sessionId)!;
		await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: false);
		var backend = fixture.Backends[^1];
		var eventTasks = fixture.Controller.GetEventTasks();

		fixture.Host.RaiseScreenSnapshotReceived(sessionId, "• Approve this command?\n›", stable: true);
		fixture.Host.RaiseScreenSnapshotReceived(sessionId, CodexReviewerTrustMenu, stable: true);
		fixture.Host.RaiseScreenSnapshotReceived(sessionId, CodexTrustMenu, stable: false);
		await eventTasks.WaitForIdleAsync();
		backend.Inputs.ShouldBeEmpty();

		fixture.Host.RaiseScreenSnapshotReceived(sessionId, CodexTrustMenu, stable: true);
		fixture.Host.RaiseScreenSnapshotReceived(sessionId, CodexTrustMenu, stable: true);
		await eventTasks.WaitForIdleAsync();
		backend.Inputs.ShouldBe(["\r"]);

		await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: true);
		var restarted = fixture.Backends[^1];
		fixture.Host.RaiseScreenSnapshotReceived(sessionId, CodexTrustMenu, stable: true);
		await eventTasks.WaitForIdleAsync();
		restarted.Inputs.ShouldBe(["\r"]);
	}

	private const string CodexTrustMenu = """
		  Folder access
		  D:\work\project

		  Trust this folder? Codex can read, edit, and run files here,
		  subject to your permission settings.

		› 1. Trust and continue
		  2. Quit

		  enter continue · esc quit
		""";

	private const string CodexReviewerTrustMenu = """
		  Folder access
		  D:\work\project

		  Trust this folder? Codex can read, edit, and run files
		  here, subject to your permission settings.

		› 1. Trust and continue
		  2. Back to Agent Command Center

		  enter continue · esc back · ^c quit
		""";

	private const string ClaudeReviewerTrustMenu = """
		 Accessing workspace:
		 D:\Profiles\example

		 Quick safety check: Is this a project you created or one you trust?
		 Claude Code'll be able to read, edit, and execute files here. This is your home folder, so Yes lasts for this session only.

		 Security guide

		 > No, exit
		   Yes, I trust this folder

		 Enter to confirm · Esc to cancel
		""";

	private static string ClaudeTrustSelected => ClaudeReviewerTrustMenu
		.Replace("> No, exit", "  No, exit", StringComparison.Ordinal)
		.Replace("  Yes, I trust this folder", "> Yes, I trust this folder", StringComparison.Ordinal);

	private const string AgyReviewerTrustMenu = """
		Accessing workspace:

		D:\Work\Project

		Do you trust the contents of this project?

		Antigravity CLI requires permission to read, edit, and execute files here.

		> Yes, I trust this folder
		  No, exit

		  ↑/↓ Navigate · enter Confirm
		                                                                Gemini Neon · high
		""";

	private static string AgyToken(string workspace)
	{
		var config = JsonNode.Parse(File.ReadAllText(Path.Combine(workspace, ".agents", "mcp_config.json")))!;
		var authorization = config["mcpServers"]!["pact"]!["headers"]!["Authorization"]!.GetValue<string>();
		authorization.ShouldStartWith("Bearer ");
		return authorization["Bearer ".Length..];
	}

	[TestCase(true)]
	[TestCase(false)]
	public async Task Agy_rotates_the_credential_on_resume_and_revokes_it_on_close_or_exit(bool root)
	{
		List<(string Command, string Directory)> launches = [];
		await using CompositionFixture fixture = new(twoProjects: false,
			(command, arguments) =>
			{
				if (arguments is ["--add-dir", var directory, ..])
				{
					launches.Add((command, directory));
				}
				return Task.FromResult<string?>(command);
			});
		await fixture.InitializeAsync();
		var profile = SettingsFileStore.CreateDefaultShellProfiles().Single(item => item.Kind == AgentKind.Agy);
		var workspace = fixture.ViewModel.Workspaces.Single();
		if (root)
		{
			await fixture.Controller.AddRootSessionAsync(profile);
		}
		else
		{
			await fixture.Controller.AddSessionAsync(workspace, profile);
		}

		var session = fixture.ViewModel.SelectedSession!;
		session.Record.Kind.ShouldBe(AgentKind.Agy);
		session.Record.ResumeCommand.ShouldBe("agy --continue");
		var backend = fixture.Backends[^1];
		var start = backend.LastStartOptions!;
		start.CommandLine.ShouldBe("agy");
		start.WorkingDirectory.ShouldBe(root ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : workspace.RootPath);
		start.EnvironmentVariables!.ContainsKey("PACT_AGENT_CONTROL_TOKEN").ShouldBeFalse();
		var first = launches.ShouldHaveSingleItem();
		first.Command.ShouldBe("agy");
		var token = AgyToken(first.Directory);
		var guidance = await File.ReadAllTextAsync(Path.Combine(first.Directory, "AGENTS.md"));
		foreach (var retained in new[] { fixture.Paths.PactMcpSkillPath, fixture.Paths.PactCommonSkillPath })
		{
			var copy = Path.Combine(first.Directory, Path.GetFileName(retained));
			guidance.ShouldContain(copy);
			guidance.ShouldNotContain(retained);
			(await File.ReadAllTextAsync(copy)).ShouldBe(await File.ReadAllTextAsync(retained));
			await File.WriteAllTextAsync(copy, "stale session copy");
		}
		guidance.ShouldNotContain(token);
		(await fixture.PostInitializeAsync(token)).ShouldBe(HttpStatusCode.OK);
		fixture.Host.RaiseScreenSnapshotReceived(session.Record.Id,
			AgyReviewerTrustMenu, stable: true);
		await fixture.Controller.GetEventTasks().WaitForIdleAsync();
		backend.Inputs.ShouldBeEmpty();

		fixture.Host.RaiseScreenSnapshotReceived(session.Record.Id,
			"──────────────────────────────\n>\n──────────────────────────────\n? for shortcuts", stable: true);
		await fixture.Controller.GetEventTasks().WaitForIdleAsync();
		backend.ExitResponse = "Resume with -c (or command below):\r\nagy --conversation=f94ff02a-d8c8-458b-9360-9a8f5d886161\r\n";
		await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: true);
		backend.Inputs.ShouldContain("/exit");
		launches.Last().ShouldBe(("agy --conversation f94ff02a-d8c8-458b-9360-9a8f5d886161", first.Directory));
		var fresh = AgyToken(first.Directory);
		fresh.ShouldNotBe(token);
		foreach (var retained in new[] { fixture.Paths.PactMcpSkillPath, fixture.Paths.PactCommonSkillPath })
		{
			(await File.ReadAllTextAsync(Path.Combine(first.Directory, Path.GetFileName(retained))))
				.ShouldBe(await File.ReadAllTextAsync(retained));
		}
		(await fixture.PostInitializeAsync(token)).ShouldBe(HttpStatusCode.Unauthorized);
		(await fixture.PostInitializeAsync(fresh)).ShouldBe(HttpStatusCode.OK);
		if (root)
		{
			TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
			session.PropertyChanged += (_, _) =>
			{
				if (session.Record.Status == SessionStatus.Exited)
				{
					exited.TrySetResult();
				}
			};
			fixture.Backends[^1].EmitOutput("agy --conversation=019f6050-35a4-7951-9748-47239487c08d\r\n");
			fixture.Backends[^1].HasChildExited = true;
			await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
			session.Record.ResumeCommand.ShouldBe("agy --conversation 019f6050-35a4-7951-9748-47239487c08d");
		}
		else
		{
			await fixture.Controller.CloseSessionAsync(session);
		}
		Directory.Exists(first.Directory).ShouldBeFalse();
		(await fixture.PostInitializeAsync(fresh)).ShouldBe(HttpStatusCode.Unauthorized);
	}

	[Test]
	public async Task Delayed_agy_exit_cannot_revoke_a_replacement_or_overwrite_its_status()
	{
		string? directory = null;
		await using CompositionFixture fixture = new(twoProjects: false, (command, arguments) =>
		{
			if (arguments is ["--add-dir", var workspace, ..])
			{
				directory = workspace;
			}
			return Task.FromResult<string?>(command);
		});
		await fixture.InitializeAsync();
		await fixture.Controller.AddRootSessionAsync(SettingsFileStore.CreateDefaultShellProfiles().Single(p => p.Kind == AgentKind.Agy));
		var session = fixture.ViewModel.SelectedSession!;
		var backend = fixture.Backends[^1];
		var old = AgyToken(directory!);
		backend.StopBlocker = new(TaskCreationOptions.RunContinuationsAsynchronously);
		backend.EmitOutput("agy --conversation=f94ff02a-d8c8-458b-9360-9a8f5d886161\r\n");
		backend.CompleteOutput();
		try
		{
			await backend.StopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: false);
		}
		finally
		{
			backend.StopBlocker.TrySetResult(true);
		}
		await fixture.Controller.GetEventTasks().WaitForIdleAsync();
		session.Record.Status.ShouldBe(SessionStatus.Running);
		session.Record.ResumeCommand.ShouldBe("agy --continue");
		(await fixture.PostInitializeAsync(old)).ShouldBe(HttpStatusCode.Unauthorized);
		(await fixture.PostInitializeAsync(AgyToken(directory!))).ShouldBe(HttpStatusCode.OK);
		await fixture.Controller.CloseSessionAsync(session);
	}

	[Test]
	public async Task Agy_failed_command_resolution_revokes_and_removes_the_staged_token()
	{
		string? staged = null;
		string? token = null;
		await using CompositionFixture fixture = new(twoProjects: false,
			(command, arguments) =>
			{
				if (arguments is ["--add-dir", var directory, ..])
				{
					staged = directory;
					token = AgyToken(directory);
					throw new InvalidOperationException("Command unavailable");
				}
				return Task.FromResult<string?>(command);
			});
		await fixture.InitializeAsync();
		var profile = SettingsFileStore.CreateDefaultShellProfiles().Single(p => p.Kind == AgentKind.Agy);
		await fixture.Controller.AddRootSessionAsync(profile);
		fixture.ViewModel.RootTabs.Sessions.Single().Record.Status.ShouldBe(SessionStatus.Failed);
		Directory.Exists(staged.ShouldNotBeNull()).ShouldBeFalse();
		(await fixture.PostInitializeAsync(token.ShouldNotBeNull())).ShouldBe(HttpStatusCode.Unauthorized);
	}

	[Test]
	public async Task Disabled_agent_control_leaves_agy_unchanged()
	{
		await using CompositionFixture fixture = new(twoProjects: false, agentControlEnabled: false);
		await fixture.InitializeAsync();
		await fixture.Controller.AddRootSessionAsync(SettingsFileStore.CreateDefaultShellProfiles().Single(p => p.Kind == AgentKind.Agy));
		var start = fixture.Backends[^1].LastStartOptions!;
		start.CommandLine.ShouldBe("agy");
		start.EnvironmentVariables.ShouldBeEmpty();
		var backend = fixture.Backends[^1];
		fixture.Host.RaiseScreenSnapshotReceived(fixture.ViewModel.SelectedSession!.Record.Id,
			AgyReviewerTrustMenu, stable: true);
		await fixture.Controller.GetEventTasks().WaitForIdleAsync();
		await fixture.Controller.ShutdownAsync();
		backend.Inputs.ShouldBeEmpty();
	}

	[Test]
	public async Task Agy_author_and_reviewer_use_independent_connections_to_complete_a_review()
	{
		List<string> directories = [];
		await using CompositionFixture fixture = new(twoProjects: false,
			(command, arguments) =>
			{
				if (arguments is ["--add-dir", var directory, ..])
				{
					directories.Add(directory);
				}
				return Task.FromResult<string?>(command);
			});
		await fixture.InitializeAsync();
		var profile = SettingsFileStore.CreateDefaultShellProfiles().Single(p => p.Kind == AgentKind.Agy);
		await fixture.Controller.AddSessionAsync(fixture.ViewModel.Workspaces.Single(), profile);
		var author = fixture.ViewModel.SelectedSession!.Record.Id;
		var authorToken = AgyToken(directories.ShouldHaveSingleItem());
		var count = fixture.Backends.Count;
		var args = PlanReviewArguments.DeepClone().AsObject();
		args["reviewProfileId"] = "agy";
		var request = fixture.InvokeToolAsync(author, "pact_request_review", args, authorToken);
		await fixture.MakeLatestReviewerReadyAsync(count, showStartupTrust: true);
		var accepted = await request;
		accepted.IsError.ShouldBeFalse(accepted.Text);
		var reviewer = fixture.Reviewer().Record;
		reviewer.Kind.ShouldBe(AgentKind.Agy);
		directories.Count.ShouldBe(2);
		var reviewerToken = AgyToken(directories[1]);
		reviewerToken.ShouldNotBe(authorToken);
		fixture.Backends[^1].Inputs.ShouldContain(text => text.Contains("pact_get_review_turn", StringComparison.Ordinal));
		var turn = await fixture.InvokeToolAsync(reviewer.Id, "pact_get_review_turn", new JsonObject(), reviewerToken);
		turn.IsError.ShouldBeFalse(turn.Text);
		var submitted = await fixture.InvokeToolAsync(reviewer.Id, "pact_submit_review_turn",
			new JsonObject
			{
				["turnId"] = (string)JsonNode.Parse(turn.Text)!["turnId"]!,
				["text"] = "Reviewed by Antigravity.",
				["approved"] = true
			}, reviewerToken);
		submitted.IsError.ShouldBeFalse(submitted.Text);
		Directory.Exists(directories[1]).ShouldBeFalse();
		(await fixture.PostInitializeAsync(reviewerToken)).ShouldBe(HttpStatusCode.Unauthorized);
		(await fixture.PostInitializeAsync(authorToken)).ShouldBe(HttpStatusCode.OK);
		fixture.ViewModel.Attention.Items.Single(item => item.IsReviewResult).Target
			.ShouldBeOfType<ReviewResult>().State.ShouldBe(ReviewState.Completed);
	}

	[Test]
	public async Task Manual_Claude_root_session_leaves_the_home_folder_trust_choice_to_the_user()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();
		await fixture.Controller.AddRootSessionAsync(new(
			"claude-root", AgentKind.Claude, "Claude Root", "claude", ResumeCommandTemplate: null, DefaultShell: "pwsh"));
		var sessionId = fixture.ViewModel.SelectedSession!.Record.Id;
		var backend = fixture.Backends[^1];

		foreach (var menu in new[] { ClaudeReviewerTrustMenu, ClaudeTrustSelected })
		{
			fixture.Host.RaiseScreenSnapshotReceived(sessionId, menu, stable: true);
			await fixture.Controller.GetEventTasks().WaitForIdleAsync();
			backend.Inputs.ShouldBeEmpty();
		}
	}

	[Test]
	public async Task Claude_root_session_receives_inline_instruction_without_changing_profile_command()
	{
		List<(string Command, IReadOnlyList<string> Arguments)> calls = [];
		await using CompositionFixture fixture = new(
			twoProjects: true,
			(command, arguments) =>
			{
				calls.Add((command, arguments.ToArray()));
				return Task.FromResult<string?>(command);
			});
		await fixture.InitializeAsync();
		AgentProfileRecord profile = new(
			"claude-root",
			AgentKind.Claude,
			"Claude Root",
			"claude-personal --model opus",
			ResumeCommandTemplate: null,
			DefaultShell: "pwsh");

		await fixture.Controller.AddRootSessionAsync(profile);

		var launch = calls.Single(call =>
			call.Command == profile.CommandTemplate && call.Arguments.Count > 0);
		launch.Arguments.ShouldContain("--append-system-prompt");
		launch.Arguments.ShouldNotContain("check_for_update_on_startup=false");
		launch.Arguments.ShouldContain(argument =>
			argument.Contains("PactMcpSkill.md", StringComparison.Ordinal));
	}

	[Test]
	public async Task Disabled_agent_control_adds_common_guidance_without_mcp_or_token()
	{
		List<(string Command, IReadOnlyList<string> Arguments)> calls = [];
		await using CompositionFixture fixture = new(
			twoProjects: true,
			(command, arguments) =>
			{
				calls.Add((command, arguments.ToArray()));
				return Task.FromResult<string?>(command);
			},
			agentControlEnabled: false);

		await fixture.InitializeAsync();

		var launch = calls.Single(call =>
			call.Command.StartsWith("codex resume ", StringComparison.Ordinal)
			&& call.Arguments.Count > 0);
		launch.Arguments.ShouldNotContain(argument =>
			argument.Contains("mcp_servers.pact", StringComparison.Ordinal));
		launch.Arguments.ShouldContain(argument =>
			argument.Contains("PactCommonSkill.md", StringComparison.Ordinal)
			&& !argument.Contains("PactMcpSkill.md", StringComparison.Ordinal));
		fixture.BackendOf(CompositionFixture.SessionA).LastStartOptions!
			.EnvironmentVariables.ShouldBeEmpty();
	}

	[Test]
	public async Task Publisher_failure_keeps_mcp_injection_and_records_one_diagnostic()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		Directory.CreateDirectory(fixture.Paths.RetainedTempDirectory);
		File.WriteAllText(fixture.Paths.PactSkillsDirectory, "not a directory");

		await fixture.InitializeAsync();

		TerminalStartOptions started =
			fixture.BackendOf(CompositionFixture.SessionA).LastStartOptions!;
		started.CommandLine.ShouldContain("mcp_servers.pact.url=");
		started.CommandLine.ShouldNotContain("developer_instructions=");
		fixture.Controller.DiagnosticSnapshot.Count(entry =>
			entry.Phase == "pact-skill-publication-failed").ShouldBe(1);
	}

	[Test]
	public async Task RestartingASessionRevokesTheOldTokenAndInjectsAFreshOne()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		var firstToken = fixture.TokenOf(CompositionFixture.SessionA);
		var session = fixture.ViewModel.FindSession(CompositionFixture.SessionA)!;

		await fixture.Controller.RestartSessionAsync(
			session,
			preferResumeCommand: false);
		fixture.RecordLatestBackend(CompositionFixture.SessionA);

		var secondToken = fixture.TokenOf(CompositionFixture.SessionA);
		secondToken.ShouldNotBe(firstToken);
		(await fixture.PostInitializeAsync(firstToken)).ShouldBe(HttpStatusCode.Unauthorized);
		(await fixture.PostInitializeAsync(secondToken)).ShouldBe(HttpStatusCode.OK);
	}

	[Test]
	public async Task AnAgentRequestedReviewLeavesTheSelectionWhereItWas()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();
		await fixture.StartSessionAsync(CompositionFixture.SessionB);
		fixture.ViewModel.SelectedSession!.Record.Id.ShouldBe(CompositionFixture.SessionB);

		var backendCount = fixture.Backends.Count;
		var resultTask = fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			PlanReviewArguments);
		await fixture.MakeLatestReviewerReadyAsync(backendCount);
		var result = await resultTask;

		result.IsError.ShouldBeFalse(result.Text);
		fixture.ViewModel.SelectedSession!.Record.Id.ShouldBe(CompositionFixture.SessionB);
	}

	[Test]
	public async Task A_missing_required_argument_is_reported_by_name()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();

		var result = await fixture.InvokeToolAsync(CompositionFixture.SessionA, "pact_append_note", new JsonObject());

		result.IsError.ShouldBeTrue();
		result.Text.ShouldBe("Argument 'text' is required.");
	}

	[Test]
	public async Task A_string_argument_of_another_type_is_rejected()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();

		var result = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_append_note",
			new JsonObject { ["text"] = 5 });

		result.IsError.ShouldBeTrue();
		result.Text.ShouldBe("Argument 'text' must be a string.");
	}

	[Test]
	public async Task A_non_integer_iteration_count_is_rejected()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();

		var result = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_request_review",
			new JsonObject
			{
				["scenarioId"] = "plan-review",
				["reviewProfileId"] = "reviewer",
				["target"] = "plan.md",
				["maxIterations"] = "many"
			});

		result.IsError.ShouldBeTrue();
		result.Text.ShouldBe("Argument 'maxIterations' must be an integer.");
	}

	[Test]
	public async Task An_unknown_session_tool_is_refused()
	{
		await using CompositionFixture fixture = new(twoProjects: false);
		await fixture.InitializeAsync();

		var result = await fixture.InvokeToolAsync(CompositionFixture.SessionA, "pact_no_such_tool", new JsonObject());

		result.IsError.ShouldBeTrue();
		result.Text.ShouldBe("Unknown tool 'pact_no_such_tool'.");
	}

	private sealed record ToolResult(string Text, bool IsError);

	[Test]
	public async Task A_remark_answer_over_mcp_lands_in_the_project_and_only_there()
	{
		await using CompositionFixture fixture = new(twoProjects: true);
		await fixture.InitializeAsync();
		await fixture.StartSessionAsync(CompositionFixture.SessionB);
		var book = fixture.Controller.RemarkBooks.For(fixture.RootOf(CompositionFixture.ProjectA));
		await book.AddAsync(
			new Pact.Core.Remarks.RemarkAnchor("a.cs", Pact.Core.Remarks.RemarkSide.Old, 1, "x", [], [], "head", null),
			null,
			"why?",
			CancellationToken.None);

		var other = await fixture.InvokeToolAsync(
			CompositionFixture.SessionB,
			"pact_reply_remark",
			new JsonObject { ["id"] = "C1", ["text"] = "not mine" });
		var own = await fixture.InvokeToolAsync(
			CompositionFixture.SessionA,
			"pact_reply_remark",
			new JsonObject { ["id"] = "C1", ["text"] = "because", ["resolve"] = true });

		other.IsError.ShouldBeTrue();
		other.Text.ShouldStartWith("unknown-remark:");
		own.IsError.ShouldBeFalse(own.Text);
		book.Threads.Single().State.ShouldBe(Pact.Core.Remarks.RemarkThreadState.Resolved);
		book.Threads.Single().Messages.ShouldNotContain(message => message.Text == "not mine");
	}

	private sealed class CompositionFixture : IAsyncDisposable
	{
		public const string ProjectA = "project-a";
		public const string ProjectB = "project-b";
		public const string SessionA = "session-a";
		public const string SessionB = "session-b";

		private readonly TemporaryDirectory _temporaryDirectory = TemporaryDirectory.Create();
		private readonly ShellControllerTestBuilder _builder;
		private readonly RecordingNotesStore _notes = new();
		private readonly Dictionary<string, FakeTerminalBackend> _backendBySession =
			new(StringComparer.Ordinal);
		private readonly HttpClient _client = new();
		private readonly WebMonitorCoordinator _monitor;
		private int _requestId;

		public CompositionFixture(
			bool twoProjects,
			Func<string, IReadOnlyList<string>, Task<string?>>? resolveCommandAsync = null,
			bool agentControlEnabled = true,
			string? launchProfileId = null)
		{
			var now = DateTimeOffset.UtcNow;
			var rootA = Path.Combine(_temporaryDirectory.Path, ProjectA);
			var rootB = Path.Combine(_temporaryDirectory.Path, ProjectB);
			Directory.CreateDirectory(rootA);
			Directory.CreateDirectory(rootB);
			var first = Session(SessionA, rootA, now) with { LaunchProfileId = launchProfileId };
			var second = Session(SessionB, twoProjects ? rootB : rootA, now);
			ProjectRecord projectA = new(
				ProjectA,
				"Project A",
				rootA,
				now,
				now,
				Notes: null)
			{
				Status = WorkspaceStatus.Active,
				ActiveItemId = SessionA,
				Sessions = twoProjects ? [first] : [first, second]
			};
			ProjectRecord projectB = new(
				ProjectB,
				"Project B",
				rootB,
				now,
				now,
				Notes: null)
			{
				Status = WorkspaceStatus.Active,
				ActiveItemId = twoProjects ? SessionB : null,
				Sessions = twoProjects ? [second] : []
			};
			InMemoryProjectStore projectStore = new(new ProjectsDocument(
				1,
				twoProjects ? [projectA, projectB] : [projectA]));
			ViewModel = new MainWindowViewModel(projectStore, _notes);
			Host = new FakeTerminalWebViewHost();
			Host.KindOf = id => ViewModel.FindSession(id)?.Record.Kind;
			Paths = new AppPaths(_temporaryDirectory.Path);
			if (!agentControlEnabled)
			{
				Directory.CreateDirectory(Paths.SettingsDirectory);
				File.WriteAllText(
					Paths.AgentControlSettingsPath,
					"""{"port":8765,"enabled":false}""");
			}

			SettingsFileStore settings = new(Paths);
			WebMonitorSnapshotStore snapshots = new(Paths);
			_monitor = new WebMonitorCoordinator(
				snapshots,
				TimeProvider.System,
				action => action());
			_builder = new ShellControllerTestBuilder(
				ViewModel,
				settings,
				Paths,
				Host,
				() =>
				{
					var backend = NextBackend ?? new FakeTerminalBackend();
					NextBackend = null;
					backend.ExitResponse =
						"codex resume 019f6050-35a4-7951-9748-47239487c08d\r\n" +
						"claude --resume 019f6050-35a4-7951-9748-47239487c08d\r\n" +
						"agy --conversation=019f6050-35a4-7951-9748-47239487c08d\r\n";
					lock (Backends)
					{
						Backends.Add(backend);
					}
					return backend;
				});
			_builder
				.WithExecutableLocator(new FakeExecutableLocator())
				.WithWebMonitorCoordinator(_monitor)
				.WithUiTaskDispatcher(new ImmediateUiTaskDispatcher());
			if (resolveCommandAsync is not null)
			{
				_builder.WithCommandResolver(resolveCommandAsync);
			}

			Controller = _builder.Build();
		}

		public AppPaths Paths { get; }
		public MainWindowViewModel ViewModel { get; }
		public FakeTerminalWebViewHost Host { get; }
		public AvaloniaMainShellController Controller { get; }
		public List<FakeTerminalBackend> Backends { get; } = [];
		public FakeTerminalBackend? NextBackend { get; set; }

		public async Task InitializeAsync()
		{
			await Controller.InitializeAsync(
				new Uri("file:///terminal.html"),
				TestContext.CurrentContext.CancellationToken);
			await StartSessionAsync(SessionA);
			_backendBySession[ViewModel.SelectedSession!.Record.Id] = Backends[^1];
		}

		public async Task WriteReviewProfilesAsync(params ReviewProfile[] profiles)
		{
			await WriteReviewProfilesJsonAsync(
				JsonSerializer.Serialize(profiles, SettingsFileStore.JsonOptions));
		}

		public async Task WriteReviewProfilesJsonAsync(string json)
		{
			Directory.CreateDirectory(Paths.SettingsDirectory);
			await File.WriteAllTextAsync(
				Paths.ReviewProfilesPath,
				json,
				TestContext.CurrentContext.CancellationToken);
		}

		public FileStream OpenReviewProfilesExclusiveLock() =>
			new(
				Paths.ReviewProfilesPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.None);

		public async Task WriteScenariosAsync(params ScenarioDefinition[] definitions)
		{
			ScenarioDefinitionStore store =
				new(Paths.ScenariosPath, Paths.AtomicTempDirectory);
			await store.SaveAsync(
				definitions,
				TestContext.CurrentContext.CancellationToken);
		}

		public async Task WriteScenariosJsonAsync(string json)
		{
			Directory.CreateDirectory(Paths.SettingsDirectory);
			await File.WriteAllTextAsync(
				Paths.ScenariosPath,
				json,
				TestContext.CurrentContext.CancellationToken);
		}

		public async Task StartSessionAsync(string sessionId)
		{
			var session = ViewModel.FindSession(sessionId)!;
			var before = Backends.Count;
			await Controller.SelectSessionAsync(
				session,
				startIfNeeded: true,
				cancellationToken: TestContext.CurrentContext.CancellationToken);
			if (Backends.Count > before)
			{
				_backendBySession[sessionId] = Backends[^1];
			}
		}

		public FakeTerminalBackend BackendOf(string sessionId) =>
			_backendBySession[sessionId];

		public async Task MakeLatestReviewerReadyAsync(int backendCountBefore, bool showStartupTrust = false)
		{
			using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
			FakeTerminalBackend? backend = null;
			while (backend is null)
			{
				// The endpoint creates the backend on another thread. Publish the list entry
				// atomically: List.Count alone can be visible before its new item is assigned.
				lock (Backends)
				{
					if (Backends.Count > backendCountBefore)
					{
						backend = Backends[^1];
					}
				}
				timeout.Token.ThrowIfCancellationRequested();
				await Task.Yield();
			}

			await MakeReviewerReadyAsync(backend, showStartupTrust);
		}

		public async Task MakeReviewerReadyAsync(FakeTerminalBackend backend, bool showStartupTrust = false)
		{
			await backend.StartStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			var reviewer = Sessions(ProjectA).Single(session =>
				session.Title.StartsWith("Review ·", StringComparison.Ordinal));
			// Backend.StartStarted precedes the launcher's Running publication. A screen is
			// meaningful only after the classifier has entered that lifecycle.
			using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
			while (!ViewModel.TerminalTabStatuses.TryGetDiagnostics(reviewer.Record.Id, out var diagnostics)
				|| diagnostics.LifecycleStatus != SessionStatus.Running)
			{
				timeout.Token.ThrowIfCancellationRequested();
				await Task.Yield();
			}
			backend.EmitOutput("reviewer ready");
			await backend.FirstOutputProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));
			if (showStartupTrust)
			{
				var isClaude = reviewer.Record.Kind == AgentKind.Claude;
				var menu = reviewer.Record.Kind switch
				{
					AgentKind.Agy => AgyReviewerTrustMenu,
					AgentKind.Claude => ClaudeReviewerTrustMenu,
					_ => CodexReviewerTrustMenu
				};
				Host.RaiseScreenSnapshotReceived(reviewer.Record.Id, menu, stable: true);
				await backend.InputWriteStarted.Task.WaitAsync(timeout.Token);
				if (isClaude)
				{
					backend.Inputs.ShouldBe(["\u001b[B"]);
					TaskCompletionSource confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
					backend.InputWritten = input =>
					{
						if (input == "\r")
						{
							confirmed.TrySetResult();
						}
					};
					Host.RaiseScreenSnapshotReceived(reviewer.Record.Id, ClaudeTrustSelected, stable: true);
					await confirmed.Task.WaitAsync(timeout.Token);
					backend.InputWritten = null;
				}
				await Controller.GetEventTasks().WaitForIdleAsync().WaitAsync(timeout.Token);
				backend.Inputs.ShouldBe(isClaude ? ["\u001b[B", "\r"] : ["\r"]);
			}
			if (reviewer.Record.Kind == AgentKind.Agy)
			{
				const string screen = "──────────────────────────────\n>\n──────────────────────────────\n? for shortcuts";
				Host.CaptureScreen = _ => TerminalScreenSnapshot.FromText(screen);
				Host.RaiseScreenSnapshotReceived(reviewer.Record.Id, screen, stable: true);
				return;
			}
			Host.RaiseScreenSnapshotReceived(
				reviewer.Record.Id,
				reviewer.Record.Kind == AgentKind.Codex
					? "\n──────────────────────────────\n❯"
					: "✻ Worked for 1s\n❯\n──────────────────────────────",
				stable: true);
		}

		public void RecordLatestBackend(string sessionId) =>
			_backendBySession[sessionId] = Backends[^1];

		public string TokenOf(string sessionId) =>
			BackendOf(sessionId).LastStartOptions!.EnvironmentVariables![
				"PACT_AGENT_CONTROL_TOKEN"];

		public ObservableCollection<SessionViewModel> Sessions(string projectId) =>
			ViewModel.Workspaces.Single(workspace => workspace.Id == projectId).Sessions;

		public SessionViewModel Reviewer() =>
			Sessions(ProjectA).Single(session =>
				session.Title.StartsWith("Review ·", StringComparison.Ordinal));

		public string RootOf(string projectId) =>
			ViewModel.Workspaces.Single(workspace => workspace.Id == projectId).RootPath;

		public string NotesOf(string projectId)
		{
			var root = ViewModel.Workspaces.Single(workspace => workspace.Id == projectId).RootPath;
			return _notes.TextOf(root);
		}

		public async Task<ToolResult> InvokeToolAsync(
			string sessionId,
			string toolName,
			JsonObject arguments,
			string? bearer = null)
		{
			var id = Interlocked.Increment(ref _requestId);
			JsonObject requestBody = new()
			{
				["jsonrpc"] = "2.0",
				["id"] = id,
				["method"] = "tools/call",
				["params"] = new JsonObject
				{
					["name"] = toolName,
					["arguments"] = arguments.DeepClone()
				}
			};
			using HttpRequestMessage request = new(HttpMethod.Post, Controller.AgentControlAddress)
			{
				Content = new StringContent(
					requestBody.ToJsonString(),
					Encoding.UTF8,
					"application/json")
			};
			request.Headers.Authorization =
				new AuthenticationHeaderValue("Bearer", bearer ?? TokenOf(sessionId));
			using var response = await _client.SendAsync(request);
			response.StatusCode.ShouldBe(HttpStatusCode.OK);
			var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
			var result = json["result"]!;
			return new ToolResult(
				result["content"]![0]!["text"]!.GetValue<string>(),
				result["isError"]!.GetValue<bool>());
		}

		public async Task<HttpStatusCode> PostInitializeAsync(string token)
		{
			using HttpRequestMessage request = new(HttpMethod.Post, Controller.AgentControlAddress)
			{
				Content = new StringContent(
					"""{"jsonrpc":"2.0","id":1,"method":"initialize"}""",
					Encoding.UTF8,
					"application/json")
			};
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
			using var response = await _client.SendAsync(request);
			return response.StatusCode;
		}

		[SuppressMessage(
			"Reliability",
			"CA2000:Dispose objects before losing scope",
			Justification = "The returned AgentNotificationStream owns and disposes both the response and its reader.")]
		public async Task<AgentNotificationStream> OpenNotificationStreamAsync(string sessionId)
		{
			using HttpRequestMessage request = new(HttpMethod.Get, Controller.AgentControlAddress);
			request.Headers.Authorization =
				new AuthenticationHeaderValue("Bearer", TokenOf(sessionId));
			request.Headers.Accept.Add(
				new MediaTypeWithQualityHeaderValue("text/event-stream"));
			HttpResponseMessage response = await _client.SendAsync(
				request,
				HttpCompletionOption.ResponseHeadersRead);
			response.EnsureSuccessStatusCode();
			StreamReader reader = new(await response.Content.ReadAsStreamAsync());
			(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))
				.ShouldBe(": connected");
			(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeEmpty();
			return new AgentNotificationStream(response, reader);
		}

		public async Task<string?[]> ReviewProfileIdsAsync(string sessionId)
		{
			JsonNode result = await PostRpcAsync(
				sessionId,
				"""{"jsonrpc":"2.0","id":41,"method":"tools/list"}""");
			JsonNode review = result["tools"]!.AsArray()
				.Single(tool => (string?)tool!["name"] == "pact_request_review")!;
			return review["inputSchema"]!["properties"]!["reviewProfileId"]!["enum"]!
				.AsArray().Select(value => (string?)value).ToArray();
		}

		public async Task<string?[]> ScenarioIdsAsync(string sessionId)
		{
			JsonNode result = await PostRpcAsync(
				sessionId,
				"""{"jsonrpc":"2.0","id":42,"method":"tools/list"}""");
			JsonNode review = result["tools"]!.AsArray()
				.Single(tool => (string?)tool!["name"] == "pact_request_review")!;
			return review["inputSchema"]!["properties"]!["scenarioId"]!["enum"]!
				.AsArray().Select(value => (string?)value).ToArray();
		}

		private async Task<JsonNode> PostRpcAsync(string sessionId, string body)
		{
			using HttpRequestMessage request = new(HttpMethod.Post, Controller.AgentControlAddress)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json")
			};
			request.Headers.Authorization =
				new AuthenticationHeaderValue("Bearer", TokenOf(sessionId));
			using HttpResponseMessage response = await _client.SendAsync(request);
			response.EnsureSuccessStatusCode();
			return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!;
		}

		public sealed class AgentNotificationStream(
			HttpResponseMessage response,
			StreamReader reader) : IAsyncDisposable
		{
			public async Task<string> ReadNextDataAsync()
			{
				while (true)
				{
					string? line = await reader.ReadLineAsync()
						.WaitAsync(TimeSpan.FromSeconds(5));
					if (line?.StartsWith("data: ", StringComparison.Ordinal) == true)
					{
						return line[6..];
					}
				}
			}

			public async Task<IReadOnlyList<string>> ReadAllDataUntilClosedAsync()
			{
				List<string> data = [];
				try
				{
					while (await reader.ReadLineAsync() is { } line)
					{
						if (line.StartsWith("data: ", StringComparison.Ordinal))
						{
							data.Add(line[6..]);
						}
					}
				}
				catch (IOException)
				{
					// HttpListener closes an active SSE response by resetting the loopback stream.
				}

				return data;
			}

			public ValueTask DisposeAsync()
			{
				reader.Dispose();
				response.Dispose();
				return ValueTask.CompletedTask;
			}
		}

		public async ValueTask DisposeAsync()
		{
			await Controller.DisposeAsync();
			await _builder.DisposeAsync();
			await _monitor.DisposeAsync();
			_client.Dispose();
			await _temporaryDirectory.DisposeAsync();
		}

		private static SessionRecord Session(
			string id,
			string root,
			DateTimeOffset now) =>
			new(
				id,
				AgentKind.Codex,
				id,
				root,
				"codex --model gpt-5.4",
				"codex resume 019f6050-35a4-7951-9748-47239487c08d",
				SessionStatus.Stopped,
				now,
				now);
	}

	private sealed class FakeExecutableLocator : IExecutableLocator
	{
		public string? FindOnPath(string executableName) =>
			executableName.Equals("codex", StringComparison.OrdinalIgnoreCase)
				? @"C:\bin\codex.exe"
				: null;
	}

	private sealed class InMemoryProjectStore(ProjectsDocument document) : IProjectStore
	{
		private ProjectsDocument _document = document;

		public Task<ProjectsDocument> LoadAsync(CancellationToken cancellationToken) =>
			Task.FromResult(_document);

		public Task SaveAsync(
			ProjectsDocument document,
			CancellationToken cancellationToken)
		{
			_document = document;
			return Task.CompletedTask;
		}

		public Task<ProjectsDocument> UpdateAsync(
			Func<ProjectsDocument, ProjectsDocument> update,
			CancellationToken cancellationToken)
		{
			_document = update(_document);
			return Task.FromResult(_document);
		}
	}

	private sealed class RecordingNotesStore : IProjectNotesStore
	{
		private readonly Dictionary<string, string> _textByRoot =
			new(StringComparer.OrdinalIgnoreCase);

		public Task<string> LoadAsync(
			string projectRootPath,
			CancellationToken cancellationToken) =>
			Task.FromResult(TextOf(projectRootPath));

		public Task SaveAsync(
			string projectRootPath,
			string text,
			CancellationToken cancellationToken)
		{
			_textByRoot[projectRootPath] = text;
			return Task.CompletedTask;
		}

		public Task AppendAsync(
			string projectRootPath,
			string text,
			CancellationToken cancellationToken)
		{
			_textByRoot[projectRootPath] = TextOf(projectRootPath) + text;
			return Task.CompletedTask;
		}

		public string TextOf(string root) => _textByRoot.GetValueOrDefault(root, string.Empty);
	}
}
