using System.Collections.Concurrent;
using System.Text.Json;
using Pact.App.Avalonia.Controllers;
using Pact.App.Avalonia.Lifecycle;
using Pact.App.Avalonia.SelectionActions;
using Pact.App.Avalonia.Tests.Fakes;
using Pact.Core.Agents;
using Pact.Core.Boards;
using Pact.Core.Git;
using Pact.Core.Orchestrator;
using Pact.Core.Platform;
using Pact.Core.Presentation;
using Pact.Core.Projects;
using Pact.Core.Remarks;
using Pact.Core.RootTabs;
using Pact.Core.Prompting;
using Pact.Core.Sessions;
using Pact.Core.Web;
using Pact.Core.Web.Monitoring;
using Pact.Core.Workspaces;
using Pact.Infrastructure.Storage;
using Pact.Presentation.Services;
using Pact.Presentation.Services.WebMonitoring;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Tests.Controllers;

public sealed class AvaloniaMainShellControllerTests
{
	[Test]
	public async Task Opening_a_recent_folder_creates_one_project_overview_without_starting_an_agent()
	{
		using var folder = TemporaryDirectory.Create();
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Controller.OpenDashboardAsync();
		var starts = fixture.Backends.Count;
		await fixture.Controller.OpenRecentProjectAsync(folder.Path);
		await fixture.Controller.OpenRecentProjectAsync(folder.Path + Path.DirectorySeparatorChar);
		var screen = fixture.Controller.CurrentProjectScreen.ShouldNotBeNull();
		screen.Workspace.RootPath.ShouldBe(WorkspaceRootDetector.NormalizeRoot(folder.Path));
		screen.SelectedTab.ShouldBe(ProjectScreenTab.Overview);
		fixture.ViewModel.Workspaces.Count(owner => owner.RootPath == screen.Workspace.RootPath).ShouldBe(1);
		fixture.Backends.Count.ShouldBe(starts);
		(await fixture.Controller.LoadRecentDirectoriesAsync()).ShouldContain(folder.Path);
	}

	[Test]
	public async Task Delayed_recent_project_creation_does_not_override_newer_navigation_or_create_twice()
	{
		using var folder = TemporaryDirectory.Create();
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Controller.OpenDashboardAsync();
		var original = fixture.ViewModel.Workspaces[0];
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Store.BeforeUpdateAsync = async () =>
		{
			fixture.Store.BeforeUpdateAsync = null;
			entered.SetResult();
			await release.Task;
		};
		var opening = fixture.Controller.OpenRecentProjectAsync(folder.Path);
		await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
		try
		{
			fixture.Controller.OpenRecentProjectAsync(folder.Path).IsCompletedSuccessfully.ShouldBeTrue();
			await fixture.Controller.OpenProjectScreenAsync(original, ProjectScreenTab.Overview);
		}
		finally { release.TrySetResult(); }
		await opening;
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(original);
		fixture.ViewModel.SelectedWorkspace.ShouldBeSameAs(original);
		fixture.ViewModel.Workspaces.Count(owner => owner.RootPath == folder.Path).ShouldBe(1);
	}
	[TestCase(false, false)]
	[TestCase(true, false)]
	[TestCase(false, true)]
	[TestCase(true, true)]
	public async Task Ctrl_v_keeps_native_console_clipboard_except_for_copied_files(bool file, bool splitMode)
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		TaskCompletionSource modeSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Host.OutputWritten = text => { if (text.Contains("mode-ready", StringComparison.Ordinal)) { modeSeen.TrySetResult(); } };
		if (splitMode)
		{
			fixture.Backends[0].EmitOutput("\u001b");
			await fixture.Backends[0].FirstOutputProcessed.Task.WaitAsync(TimeSpan.FromSeconds(10));
		}
		fixture.Backends[0].EmitOutput(splitMode ? "[?9001hmode-ready" : "\u001b[?9001hmode-ready");
		await modeSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
		fixture.Clipboard.NextRead = Task.FromResult("native text");
		if (file)
		{ fixture.Clipboard.FilePaths = [@"C:\one.txt"]; }
		fixture.Host.RaiseInputReceived("session-1", "\u0016");
		await WaitForEventTasksAsync(fixture);
		fixture.Backends[0].Inputs.ShouldBe([file ? "\u001b[200~C:\\one.txt\u001b[201~" : Pact.Core.Terminal.Win32InputEncoder.CtrlLetter('\u0016')]);
	}

	[TestCase(AgentKind.Codex)]
	[TestCase(AgentKind.Claude)]
	public async Task Ctrl_v_abandons_clipboard_read_after_selection_changes(AgentKind kind)
	{
		await using ControllerFixture fixture = new(firstKind: kind);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		TaskCompletionSource<string> text = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Clipboard.NextRead = text.Task;
		fixture.Host.RaiseInputReceived("session-1", "\u0016");
		await fixture.Controller.OpenDashboardAsync();
		text.SetResult("must not paste");
		await WaitForEventTasksAsync(fixture);
		fixture.Backends[0].Inputs.ShouldBeEmpty();
	}
	[TestCase(AgentKind.Claude)]
	[TestCase(AgentKind.Codex)]
	public async Task Ctrl_v_pastes_clipboard_text_for_a_vt_client_without_submitting(AgentKind kind)
	{
		await using ControllerFixture fixture = new(firstKind: kind);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Clipboard.NextRead = Task.FromResult("first\r\nsecond");
		fixture.Host.RaiseInputReceived("session-1", "\u0016");
		await WaitForEventTasksAsync(fixture);
		fixture.Backends[0].Inputs.ShouldBe(["\u001b[200~first\nsecond\u001b[201~"]);
	}

	[TestCase(AgentKind.Codex)]
	[TestCase(AgentKind.Claude)]
	public async Task Ctrl_v_pastes_copied_file_paths_without_submitting(AgentKind kind)
	{
		await using ControllerFixture fixture = new(firstKind: kind);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Clipboard.FilePaths = [@"C:\my files\one.txt", @"C:\two.txt"];
		fixture.Host.RaiseInputReceived("session-1", "\u0016");
		await WaitForEventTasksAsync(fixture);
		fixture.Backends[0].Inputs.ShouldBe(["\u001b[200~\"C:\\my files\\one.txt\" C:\\two.txt\u001b[201~"]);
	}

	[TestCase(AgentKind.Codex, "\u0016", TestName = "Ctrl_v_empty_text_clipboard_keeps_Codex_key")]
	[TestCase(AgentKind.Claude, "\u001bv", TestName = "Ctrl_v_empty_text_clipboard_uses_Claude_native_image_paste")]
	public async Task Ctrl_v_routes_native_paste_when_the_clipboard_has_no_text_or_files(AgentKind kind, string expected)
	{
		await using ControllerFixture fixture = new(firstKind: kind);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Host.RaiseInputReceived("session-1", "\u0016");
		await WaitForEventTasksAsync(fixture);
		fixture.Backends[0].Inputs.ShouldBe([expected]);
	}
	[Test]
	public async Task Cancelled_dashboard_navigation_leaves_the_original_surface_selected()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var surface = fixture.Controller.PresentedSurface;
		var selected = fixture.ViewModel.SelectedSession;
		using CancellationTokenSource cancelled = new();
		cancelled.Cancel();
		await Should.ThrowAsync<OperationCanceledException>(() => fixture.Controller.OpenDashboardAsync(cancelled.Token));
		fixture.Controller.PresentedSurface.ShouldBeSameAs(surface);
		fixture.ViewModel.SelectedSession.ShouldBeSameAs(selected);
	}

	[Test]
	public async Task Review_log_navigation_wins_over_a_delayed_current_session_close()
	{
		await using ControllerFixture fixture = new(secondGitProject: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Workspaces[0].Sessions[0];
		var other = fixture.ViewModel.Workspaces[1];
		Directory.CreateDirectory(Path.Combine(other.RootPath, ".pact", "reviews"));
		await File.WriteAllTextAsync(Path.Combine(other.RootPath, ".pact", "reviews", "race.md"), "# Review\n");
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Store.BeforeUpdateAsync = async () =>
		{
			fixture.Store.BeforeUpdateAsync = null;
			entered.SetResult();
			await release.Task;
		};
		var closing = fixture.Controller.CloseSessionAsync(session);
		await entered.Task;
		try
		{ (await fixture.Controller.OpenProjectDocumentAsync(other.Id, ".pact/reviews/race.md")).ShouldBeTrue(); }
		finally { release.TrySetResult(); }
		await closing;
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(other);
		fixture.Controller.CurrentProjectScreen!.SelectedTab.ShouldBe(ProjectScreenTab.ReviewLogs);
	}

	[TestCase(false, false)]
	[TestCase(true, false)]
	[TestCase(false, true)]
	[TestCase(true, true)]
	public async Task Pending_owner_selection_cannot_load_a_browser_or_start_a_session_during_release(bool browser, bool close)
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		var owner = fixture.ViewModel.Workspaces[0];
		TaskCompletionSource selectionEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource pauseEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource releaseSelection = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource releasePause = new(TaskCreationOptions.RunContinuationsAsynchronously);
		var updates = 0;
		fixture.Store.BeforeUpdateAsync = async () =>
		{
			if (++updates == 1)
			{ selectionEntered.SetResult(); await releaseSelection.Task; }
			else if (updates == 2)
			{ pauseEntered.SetResult(); await releasePause.Task; }
		};
		var selecting = browser ? fixture.Controller.SelectWebPageAsync(owner.WebPages[0])
			: fixture.Controller.SelectSessionAsync(owner.Sessions[1], startIfNeeded: true);
		await selectionEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
		var pausing = close ? fixture.Controller.CloseWorkspaceAsync(owner) : fixture.Controller.PauseWorkspaceAsync(owner);
		try
		{
			await pauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
			releaseSelection.SetResult();
			await selecting;
			factory.Hosts.ShouldBeEmpty();
			fixture.Backends.Count.ShouldBe(1);
		}
		finally { releaseSelection.TrySetResult(); releasePause.TrySetResult(); await pausing; }
	}
	[TestCase(false)]
	[TestCase(true)]
	public async Task Closing_selected_root_terminal_or_browser_returns_to_dashboard(bool browser)
	{
		var now = DateTimeOffset.UtcNow;
		SessionRecord terminal = new("root-terminal", AgentKind.Pwsh, "Shell", Path.GetTempPath(),
			"pwsh", null, SessionStatus.Stopped, now, now);
		WebPageRecord page = new("root-web", "Browser", "https://example.test", "https://example.test", now, now);
		RootTabsRecord root = new(1, browser ? page.Id : terminal.Id, browser ? [] : [terminal], browser ? [page] : [], []);
		await using ControllerFixture fixture = new(rootTabs: root);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var starts = fixture.Backends.Count;
		if (browser)
		{ await fixture.Controller.CloseWebPageAsync(fixture.ViewModel.RootTabs.WebPages[0]); }
		else
		{ await fixture.Controller.CloseSessionAsync(fixture.ViewModel.RootTabs.Sessions[0]); }
		fixture.Controller.IsDashboardVisible.ShouldBeTrue();
		fixture.ViewModel.SelectedSession.ShouldBeNull();
		fixture.ViewModel.SelectedWebPage.ShouldBeNull();
		fixture.Backends.Count.ShouldBe(starts);
	}
	[Test]
	public async Task Failed_project_close_restores_a_still_open_overview_without_restarting_terminals()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		await fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Overview);
		fixture.Store.BeforeUpdateAsync = () =>
		{
			fixture.Store.BeforeUpdateAsync = null;
			throw new IOException("write failed");
		};
		await Should.ThrowAsync<IOException>(() => fixture.Controller.CloseWorkspaceAsync(owner));
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(owner);
		fixture.Backends.Count.ShouldBe(1);
	}
	[Test]
	public async Task Dashboard_navigation_wins_over_a_pending_terminal_selection()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Store.BeforeUpdateAsync = async () =>
		{
			fixture.Store.BeforeUpdateAsync = null;
			entered.SetResult();
			await release.Task;
		};
		var selection = fixture.Controller.SelectSessionAsync(fixture.ViewModel.Sessions[1], startIfNeeded: true);
		await entered.Task;
		await fixture.Controller.OpenDashboardAsync();
		release.SetResult();
		await selection;
		fixture.Controller.IsDashboardVisible.ShouldBeTrue();
		fixture.ViewModel.SelectedSession.ShouldBeNull();
		fixture.Backends.Count.ShouldBe(1);
	}
	[TestCase("current")]
	[TestCase("dashboard")]
	[TestCase("other-project")]
	public async Task Pausing_live_agent_captures_resume_without_stealing_the_new_context(string context)
	{
		await using ControllerFixture fixture = new(firstResumeCommand: "codex resume", secondGitProject: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		var other = fixture.ViewModel.Workspaces[1];
		fixture.Backends[0].InputWritten = input =>
		{
			if (input == "/exit")
			{ fixture.Backends[0].EmitOutput("To continue, run codex resume 019f6050-35a4-7951-9748-47239487c08d\r\n"); }
		};
		if (context == "dashboard")
		{ await fixture.Controller.OpenDashboardAsync(); }
		if (context == "other-project")
		{ await fixture.Controller.OpenProjectScreenAsync(other, ProjectScreenTab.Overview); }
		await fixture.Controller.PauseWorkspaceAsync(owner, TestContext.CurrentContext.CancellationToken);
		owner.Sessions[0].Record.ResumeCommand.ShouldBe("codex resume 019f6050-35a4-7951-9748-47239487c08d");
		fixture.Backends[0].Inputs.ShouldContain("/exit");
		if (context == "other-project")
		{ fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(other); }
		else
		{ fixture.Controller.IsDashboardVisible.ShouldBeTrue(); }
	}

	[Test]
	public async Task Startup_dashboard_restores_live_processes_and_unread_without_selecting_them()
	{
		await using ControllerFixture fixture = new(seedCheckpoint: false);
		SessionRestorationStore store = new(fixture.Paths.SessionRestorationPath);
		await store.SaveAsync(new(["session-1"], [], ["session-1"], new(null, null, IsDashboard: true), false), CancellationToken.None);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Controller.IsDashboardVisible.ShouldBeTrue();
		fixture.Backends.Count.ShouldBe(1);
		fixture.ViewModel.SelectedSession.ShouldBeNull();
		fixture.Statuses.GetDiagnosticsSnapshot()["session-1"].HasUnreadCompletion.ShouldBeTrue();
		await fixture.Controller.OpenDashboardAsync();
		fixture.Statuses.GetDiagnosticsSnapshot()["session-1"].HasUnreadCompletion.ShouldBeTrue();
	}
	[Test]
	public async Task Newer_project_selection_wins_over_delayed_current_session_close()
	{
		await using ControllerFixture fixture = new(secondGitProject: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Workspaces[0].Sessions[0];
		await fixture.Controller.SelectSessionAsync(session, startIfNeeded: true);
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Store.BeforeUpdateAsync = async () =>
		{
			fixture.Store.BeforeUpdateAsync = null;
			entered.SetResult();
			await release.Task;
		};
		var closing = fixture.Controller.CloseSessionAsync(session);
		await entered.Task;
		var next = fixture.ViewModel.Workspaces[1];
		await fixture.Controller.OpenProjectScreenAsync(next, ProjectScreenTab.Overview);
		release.SetResult();
		await closing;
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(next);
		fixture.ViewModel.SelectedWorkspace.ShouldBeSameAs(next);
	}
	[TestCase(true)]
	[TestCase(false)]
	public async Task Missing_checkpoint_does_not_start_the_saved_active_session(bool withSessions)
	{
		await using ControllerFixture fixture = new(seedCheckpoint: false, withSessions: withSessions);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Backends.ShouldBeEmpty();
		fixture.ViewModel.SelectedSession.ShouldBeNull();
		fixture.ViewModel.SelectedWebPage.ShouldBeNull();
		factory.Hosts.ShouldBeEmpty();
	}

	[Test]
	public async Task Closing_selected_project_session_returns_to_overview_without_starting_neighbor()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		await fixture.Controller.SelectSessionAsync(owner.Sessions[0], startIfNeeded: true);
		var starts = fixture.Backends.Count;
		await fixture.Controller.CloseSessionAsync(owner.Sessions[0]);
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(owner);
		fixture.Controller.CurrentProjectScreen!.SelectedTab.ShouldBe(ProjectScreenTab.Overview);
		fixture.Backends.Count.ShouldBe(starts);
	}

	[Test]
	public async Task Closing_background_project_preserves_current_overview()
	{
		await using ControllerFixture fixture = new(secondGitProject: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var current = fixture.ViewModel.Workspaces[1];
		await fixture.Controller.OpenProjectScreenAsync(current, ProjectScreenTab.Overview);
		await fixture.Controller.CloseWorkspaceAsync(fixture.ViewModel.Workspaces[0]);
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(current);
	}

	[Test]
	public async Task Terminal_readiness_does_not_supersede_a_pending_web_selection()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Backends[0].EmitOutput("ready");
		await fixture.Controller.Runtimes["session-1"].InitialOutputTask!;
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Store.BeforeUpdateAsync = async () =>
		{
			fixture.Store.BeforeUpdateAsync = null;
			entered.SetResult();
			await release.Task;
		};
		var page = fixture.ViewModel.WebPages.Single();
		var selecting = fixture.Controller.SelectWebPageAsync(page);
		await entered.Task;
		fixture.Host.RaiseScreenSnapshotReceived("session-1", "ready", stable: true);
		await fixture.Controller.FocusTerminalAfterLoadingAsync();
		var loading = fixture.Controller.PresentedSurface.ShouldBeOfType<PresentedSurface.Terminal>().Loading;
		release.SetResult();
		await selecting;
		loading.ShouldBeFalse();
		fixture.Controller.PresentedSurface.ShouldBeOfType<PresentedSurface.Web>();
		fixture.ViewModel.SelectedWebPage.ShouldBeSameAs(page);
	}

	[TestCase("flush")]
	[TestCase("host")]
	public async Task Delayed_project_link_final_selection_does_not_show_or_focus_after_newer_intent(string boundary)
	{
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		BlockingNotesStore notes = new() { AppendBlocker = release };
		await using ControllerFixture fixture = new(secondGitProject: true, notesStore: notes);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		await fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Overview);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		if (boundary == "flush")
		{
			fixture.Controller.CurrentNoteDocument!.SetText("keep these notes");
		}
		else
		{
			factory.BeforeCreateAsync = async () => { entered.SetResult(); await release.Task; };
		}
		var link = ProjectLinkRules.Create("Docs", "https://example.test", "other", DateTimeOffset.UtcNow);
		var older = fixture.Controller.OpenProjectLinkAsync(owner, link);
		await (boundary == "flush" ? notes.AppendStarted.Task : entered.Task);
		var second = fixture.ViewModel.Workspaces[1];
		var latest = fixture.Controller.OpenProjectScreenAsync(second, ProjectScreenTab.Overview);
		release.SetResult();
		await Task.WhenAll(older, latest);
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(second);
		fixture.ViewModel.SelectedWorkspace.ShouldBeSameAs(second);
		foreach (var host in factory.Hosts.Values)
		{
			host.Calls.ShouldNotContain("show");
			host.Calls.ShouldNotContain("focus");
		}
	}

	[Test]
	public async Task Superseded_document_open_does_not_reissue_after_default_read_completes()
	{
		GatedMarkdownStore store = new(firstReadOnly: true);
		await using ControllerFixture fixture = new(markdownStore: store);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		foreach (var name in new[] { "README.md", "foo.md", "bar.md" })
		{
			await File.WriteAllTextAsync(Path.Combine(owner.RootPath, name), name);
		}
		await fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Overview);
		var older = fixture.Controller.OpenProjectDocumentAsync(owner.Id, "foo.md");
		await store.Entered.Task;
		(await fixture.Controller.OpenProjectDocumentAsync(owner.Id, "bar.md")).ShouldBeTrue();
		store.Release.SetResult();
		(await older).ShouldBeFalse();
		fixture.Controller.CurrentDocsAndNotes!.ActiveDocument!.Text.ShouldBe("bar.md");
	}

	[TestCase("project")]
	[TestCase("terminal")]
	[TestCase("tab")]
	[TestCase("same-tab")]
	[TestCase("web")]
	[TestCase("pause")]
	[TestCase("none")]
	[TestCase("concurrent")]
	public async Task Delayed_project_link_creation_preserves_latest_navigation(string newer)
	{
		await using ControllerFixture fixture = new(secondGitProject: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		await fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Overview);
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Store.BeforeUpdateAsync = async () =>
		{
			fixture.Store.BeforeUpdateAsync = null;
			entered.SetResult();
			await release.Task;
		};
		var link = ProjectLinkRules.Create("Build", "https://EXAMPLE.test:443/build/42", "ci", DateTimeOffset.UtcNow);
		var older = fixture.Controller.OpenProjectLinkAsync(owner, link);
		await entered.Task;
		Task latest = Task.CompletedTask;
		switch (newer)
		{
			case "project":
				await fixture.Controller.OpenProjectScreenAsync(fixture.ViewModel.Workspaces[1], ProjectScreenTab.Overview);
				break;
			case "terminal":
				await fixture.Controller.SelectSessionAsync(owner.Sessions[0], startIfNeeded: false);
				break;
			case "tab":
				await fixture.Controller.CurrentProjectScreen!.SelectTabAsync(ProjectScreenTab.ReviewLogs, CancellationToken.None);
				break;
			case "same-tab":
				await fixture.Controller.CurrentProjectScreen!.SelectTabAsync(ProjectScreenTab.Overview, CancellationToken.None);
				break;
			case "web":
				await fixture.Controller.SelectWebPageAsync(owner.WebPages[0]);
				break;
			case "pause":
				await fixture.Controller.PauseWorkspaceAsync(owner);
				break;
			case "concurrent":
				latest = fixture.Controller.OpenProjectLinkAsync(owner, link);
				break;
		}
		var surface = fixture.Controller.PresentedSurface;
		var selectedWorkspace = fixture.ViewModel.SelectedWorkspace;
		var selectedSession = fixture.ViewModel.SelectedSession;
		release.SetResult();
		await Task.WhenAll(older, latest);
		owner.WebPages.Count(page => page.ResumeUrl == "https://example.test/build/42").ShouldBe(1);
		(await fixture.Store.LoadAsync(CancellationToken.None)).Projects.Single(project => project.Id == owner.Id)
			.WebPages.Count(page => page.ResumeUrl == "https://example.test/build/42").ShouldBe(1);
		if (newer is "none" or "concurrent")
		{
			fixture.Controller.PresentedSurface.ShouldBeOfType<PresentedSurface.Web>();
			fixture.ViewModel.SelectedWebPage!.ResumeUrl.ShouldBe("https://example.test/build/42");
		}
		else
		{
			fixture.Controller.PresentedSurface.ShouldBeSameAs(surface);
			fixture.ViewModel.SelectedWorkspace.ShouldBeSameAs(selectedWorkspace);
			fixture.ViewModel.SelectedSession.ShouldBeSameAs(selectedSession);
		}
	}

	[Test]
	public async Task Delayed_project_link_active_item_write_preserves_newer_project()
	{
		await using ControllerFixture fixture = new(secondGitProject: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		await fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Overview);
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Store.BeforeUpdateAsync = async () =>
		{
			fixture.Store.BeforeUpdateAsync = null;
			entered.SetResult();
			await release.Task;
		};
		var link = ProjectLinkRules.Create("Docs", "https://example.test", "other", DateTimeOffset.UtcNow);
		var older = fixture.Controller.OpenProjectLinkAsync(owner, link);
		await entered.Task;
		var second = fixture.ViewModel.Workspaces[1];
		await fixture.Controller.OpenProjectScreenAsync(second, ProjectScreenTab.Overview);
		release.SetResult();
		await older;
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Workspace.ShouldBeSameAs(second);
		fixture.ViewModel.SelectedWorkspace.ShouldBeSameAs(second);
	}

	[Test]
	public async Task Returning_to_overview_invalidates_an_older_pending_docs_tab()
	{
		GatedMarkdownStore store = new(separateReads: true);
		await using ControllerFixture fixture = new(withSessions: false, secondGitProject: true, markdownStore: store);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		await File.WriteAllTextAsync(Path.Combine(owner.RootPath, "README.md"), "document");
		await fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Overview);
		var oldDocs = fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Docs);
		await store.Entered.Task;
		await fixture.Controller.OpenProjectScreenAsync(fixture.ViewModel.Workspaces[1], ProjectScreenTab.Overview);
		var returning = fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Overview);
		await store.SecondEntered.Task;

		store.Release.SetResult();
		await oldDocs;
		store.ReleaseSecond.SetResult();
		await returning;

		var screen = fixture.Controller.CurrentProjectScreen.ShouldNotBeNull();
		screen.Workspace.ShouldBeSameAs(owner);
		screen.SelectedTab.ShouldBe(ProjectScreenTab.Overview);
		screen.Documents!.ActiveDocument.ShouldBeSameAs(screen.Documents.NotesDocument);
	}

	[TestCase("terminal")]
	[TestCase("project")]
	[TestCase("tab")]
	[TestCase("none")]
	public async Task Delayed_review_log_respects_newer_navigation_and_ordinary_overview_open(string newerNavigation)
	{
		GatedMarkdownStore store = new();
		await using ControllerFixture fixture = new(secondGitProject: true);
		fixture.Controller.ReviewLogFileStore = store;
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		var log = Path.Combine(owner.RootPath, ".pact", "reviews", "slow.md");
		Directory.CreateDirectory(Path.GetDirectoryName(log)!);
		await File.WriteAllTextAsync(log, "# delayed log");
		await fixture.Controller.OpenProjectScreenAsync(owner, ProjectScreenTab.Overview);
		var opening = fixture.Controller.OpenProjectDocumentAsync(owner.Id, ".pact/reviews/slow.md");
		await store.Entered.Task;
		switch (newerNavigation)
		{
			case "terminal":
				await fixture.Controller.SelectSessionAsync(owner.Sessions[0], startIfNeeded: false);
				break;
			case "project":
				await fixture.Controller.OpenProjectScreenAsync(fixture.ViewModel.Workspaces[1], ProjectScreenTab.Overview);
				break;
			case "tab":
				await fixture.Controller.CurrentProjectScreen!.SelectTabAsync(ProjectScreenTab.Overview, CancellationToken.None);
				break;
		}
		var surface = fixture.Controller.PresentedSurface;
		store.Release.SetResult();
		(await opening).ShouldBe(newerNavigation == "none");
		if (newerNavigation != "none")
		{
			fixture.Controller.PresentedSurface.ShouldBeSameAs(surface);
		}
		if (newerNavigation == "none")
		{
			fixture.Controller.CurrentProjectScreen!.Workspace.ShouldBeSameAs(owner);
			fixture.Controller.CurrentProjectScreen!.SelectedTab.ShouldBe(ProjectScreenTab.ReviewLogs);
			fixture.Controller.CurrentProjectScreen.ReviewLogText.ShouldBe("# delayed log");
		}
		else if (newerNavigation is "tab" or "project")
		{
			fixture.Controller.CurrentProjectScreen!.SelectedTab.ShouldBe(ProjectScreenTab.Overview);
		}
	}

	[Test]
	public async Task An_invalid_review_log_does_not_navigate_to_its_project()
	{
		await using ControllerFixture fixture = new(secondGitProject: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Controller.OpenProjectScreenAsync(fixture.ViewModel.Workspaces[1], ProjectScreenTab.Overview);
		var surface = fixture.Controller.PresentedSurface;
		(await fixture.Controller.OpenProjectDocumentAsync(fixture.ViewModel.Workspaces[0].Id, ".pact/reviews/missing.md")).ShouldBeFalse();
		fixture.Controller.PresentedSurface.ShouldBeSameAs(surface);
	}

	[Test]
	public async Task Overview_loads_existing_notes_even_when_the_legacy_visibility_flag_is_absent()
	{
		using var data = TemporaryDirectory.Create();
		ProjectNotesStore notes = new(new AppPaths(data.Path));
		await using ControllerFixture fixture = new(notesStore: notes);
		await notes.SaveAsync(fixture.Root, "Existing notebook", CancellationToken.None);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		workspace.Record.NotesTab.ShouldBeNull();
		await fixture.Controller.OpenProjectScreenAsync(workspace, ProjectScreenTab.Overview);
		fixture.Controller.CurrentNoteDocument.ShouldNotBeNull().Text.ShouldBe("Existing notebook");
		workspace.TreeItems.OfType<ProjectNoteViewModel>().ShouldBeEmpty();
	}
	[TestCase(false)]
	[TestCase(true)]
	public async Task A_markdown_load_finishing_after_owner_switch_or_pause_cannot_replace_the_surface(bool pause)
	{
		GatedMarkdownStore store = new();
		await using ControllerFixture fixture = new(withSessions: false, secondGitProject: true, markdownStore: store);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var owner = fixture.ViewModel.Workspaces[0];
		await File.WriteAllTextAsync(Path.Combine(owner.RootPath, "slow.md"), "late document");
		var opening = fixture.Controller.OpenProjectDocumentAsync(owner.Id, "slow.md");
		await store.Entered.Task;
		if (pause)
		{
			await fixture.Controller.PauseWorkspaceAsync(owner);
		}
		else
		{
			await fixture.Controller.OpenProjectScreenAsync(fixture.ViewModel.Workspaces[1], ProjectScreenTab.Overview);
		}
		var surface = fixture.Controller.PresentedSurface;
		store.Release.SetResult();
		(await opening).ShouldBeFalse();
		fixture.Controller.PresentedSurface.ShouldBeSameAs(surface);
		fixture.Controller.CurrentDocsAndNotes?.ActiveDocument?.Text.ShouldNotBe("late document");
	}

	private sealed class GatedMarkdownStore(bool separateReads = false, bool firstReadOnly = false) : IProjectMarkdownFileStore
	{
		private readonly ProjectMarkdownFileStore _inner = new();
		private int _reads;
		public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public async Task<ProjectMarkdownFileSnapshot> LoadAsync(string path, CancellationToken cancellationToken)
		{
			var read = Interlocked.Increment(ref _reads);
			if (firstReadOnly && read > 1)
			{
				return await _inner.LoadAsync(path, cancellationToken);
			}
			if (read == 2 && separateReads)
			{
				SecondEntered.TrySetResult();
				await ReleaseSecond.Task;
			}
			else
			{
				Entered.TrySetResult();
				await Release.Task;
			}
			return await _inner.LoadAsync(path, cancellationToken);
		}
		public Task<ProjectMarkdownSaveResult> TrySaveAsync(string path, string text, string expectedRevision, CancellationToken cancellationToken) =>
			_inner.TrySaveAsync(path, text, expectedRevision, cancellationToken);
		public Task<ProjectMarkdownFileSnapshot> OverwriteAsync(string path, string text, CancellationToken cancellationToken) =>
			_inner.OverwriteAsync(path, text, cancellationToken);
	}
	[Test]
	public async Task Slow_ide_discovery_then_project_switch_launches_the_current_root()
	{
		await using ControllerFixture fixture = new(gitRepository: true, secondGitProject: true);
		GatedInstalledIdeService service = new();
		fixture.Controller.InstalledIdeService = service;
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Controller.OpenProjectScreenAsync(fixture.ViewModel.Workspaces[0], ProjectScreenTab.Overview);
		var discovery = fixture.Controller.RefreshInstalledIdesAsync();
		await service.Entered.Task;
		var second = fixture.ViewModel.Workspaces[1];
		await fixture.Controller.OpenProjectScreenAsync(second, ProjectScreenTab.Overview);
		service.Release.SetResult();
		await discovery;
		await fixture.Controller.OpenInstalledIdeAsync(service.Ide);
		service.OpenedRoot.ShouldBe(second.RootPath);
	}

	[Test]
	public async Task Project_link_reuses_the_same_normalized_project_browser_tab()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var link = ProjectLinkRules.Create("Build", "https://EXAMPLE.test:443/build/42", "ci", DateTimeOffset.UtcNow);
		await fixture.Controller.OpenProjectLinkAsync(workspace, link);
		var first = fixture.ViewModel.SelectedWebPage.ShouldNotBeNull();
		await fixture.Controller.OpenProjectScreenAsync(workspace, ProjectScreenTab.Overview);
		await fixture.Controller.OpenProjectLinkAsync(workspace, link);
		fixture.ViewModel.SelectedWebPage.ShouldBeSameAs(first);
		workspace.WebPages.Count(page => page.ResumeUrl == "https://example.test/build/42").ShouldBe(1);
	}

	private sealed class GatedInstalledIdeService : IInstalledIdeService
	{
		public InstalledIde Ide { get; } = new("code", "Code", @"C:\Code.exe", null);
		public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public string? OpenedRoot { get; private set; }
		public async Task<IReadOnlyList<InstalledIde>> DiscoverAsync(bool refresh, CancellationToken cancellationToken)
		{
			Entered.TrySetResult();
			await Release.Task;
			return [Ide];
		}
		public Task OpenAsync(InstalledIde ide, string projectRoot, CancellationToken cancellationToken)
		{
			OpenedRoot = projectRoot;
			return Task.CompletedTask;
		}
	}
	[Test]
	public async Task Terminal_link_creates_and_selects_web_page_in_session_project()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var session = fixture.ViewModel.Workspaces.Single().Sessions[0];

		await fixture.Controller.OpenTerminalLinkAsync(
			session.Record.Id,
			new Uri("https://example.test/review/42"),
			TestContext.CurrentContext.CancellationToken);

		var page = fixture.ViewModel.SelectedWebPage.ShouldNotBeNull();
		page.ResumeUrl.ShouldBe("https://example.test/review/42");
		fixture.ViewModel.SelectedWorkspace.ShouldBe(fixture.ViewModel.Workspaces.Single());
		fixture.ViewModel.Workspaces.Single().WebPages.ShouldContain(page);
	}

	[Test]
	public async Task Terminal_link_creates_and_selects_root_web_page_for_root_session()
	{
		var now = DateTimeOffset.UtcNow;
		SessionRecord rootSession = new(
			"root-session",
			AgentKind.Codex,
			"Root Codex",
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			"codex",
			null,
			SessionStatus.Stopped,
			now,
			now);
		await using ControllerFixture fixture = new(rootTabs: new RootTabsRecord(
			1,
			rootSession.Id,
			[rootSession],
			[],
			[]));
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		await fixture.Controller.OpenTerminalLinkAsync(
			rootSession.Id,
			new Uri("https://example.test/root"),
			TestContext.CurrentContext.CancellationToken);

		var page = fixture.ViewModel.SelectedWebPage.ShouldNotBeNull();
		page.ResumeUrl.ShouldBe("https://example.test/root");
		page.IsRootItem.ShouldBeTrue();
		fixture.ViewModel.RootTabs.WebPages.ShouldContain(page);
		fixture.ViewModel.SelectedWorkspace.ShouldBeNull();
	}

	[Test]
	public async Task Initialize_selects_paused_root_session_without_starting_it()
	{
		var now = DateTimeOffset.UtcNow;
		var rootSession = new SessionRecord(
			"root-session",
			AgentKind.Codex,
			"Root Hermes",
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			"hermes",
			null,
			SessionStatus.Stopped,
			now,
			now);
		await using ControllerFixture fixture = new(rootTabs: new RootTabsRecord(
			1,
			rootSession.Id,
			[rootSession],
			[],
			[rootSession.Id]));

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		fixture.ViewModel.SelectedSession?.Record.Id.ShouldBe(rootSession.Id);
		fixture.Controller.IsPausedItemVisible.ShouldBeTrue();
		fixture.Controller.IsTerminalVisible.ShouldBeFalse();
		fixture.Backends.ShouldBeEmpty();
	}

	[Test]
	public async Task Root_session_resumes_only_through_explicit_resume_action()
	{
		var now = DateTimeOffset.UtcNow;
		var rootSession = new SessionRecord(
			"root-session",
			AgentKind.Codex,
			"Root Hermes",
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			"hermes",
			null,
			SessionStatus.Stopped,
			now,
			now);
		await using ControllerFixture fixture = new(rootTabs: new RootTabsRecord(
			1,
			rootSession.Id,
			[rootSession],
			[],
			[rootSession.Id]));
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var session = fixture.ViewModel.SelectedSession.ShouldNotBeNull();

		await fixture.Controller.SelectItemAsync(
			session,
			TestContext.CurrentContext.CancellationToken);
		fixture.Backends.ShouldBeEmpty();

		await fixture.Controller.ResumeRootSessionAsync(
			session,
			TestContext.CurrentContext.CancellationToken);

		session.IsManuallyPaused.ShouldBeFalse();
		fixture.Controller.IsPausedItemVisible.ShouldBeFalse();
		fixture.Controller.IsTerminalVisible.ShouldBeTrue();
		fixture.Backends.Count.ShouldBe(1);
	}

	[Test]
	public async Task Initialize_removes_abandoned_Pact_reviews_but_preserves_generic_reviews()
	{
		await using ControllerFixture fixture = new();
		Directory.CreateDirectory(Path.Combine(fixture.Root, ".pact-reviews", "abandoned"));
		Directory.CreateDirectory(Path.Combine(fixture.Root, ".reviews", "someone-else"));

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		Directory.Exists(Path.Combine(fixture.Root, ".pact-reviews")).ShouldBeFalse();
		Directory.Exists(Path.Combine(fixture.Root, ".reviews")).ShouldBeTrue();
	}

	[Test]
	public async Task Terminal_loader_covers_a_starting_runtime_until_its_first_stable_screen()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Backends[0].EmitOutput("first-ready");
		await fixture.Controller.Runtimes["session-1"].InitialOutputTask!;
		fixture.Host.RaiseScreenSnapshotReceived("session-1", "first-ready", stable: true);
		List<bool> loadingChanges = [];
		fixture.Controller.TerminalLoadingChanged += (_, isLoading) => loadingChanges.Add(isLoading);
		var first = fixture.ViewModel.Sessions[0];
		var second = fixture.ViewModel.Sessions[1];

		await fixture.Controller.SelectSessionAsync(second, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		loadingChanges.ShouldBe([true]);

		fixture.Backends[^1].EmitOutput("starting");
		await fixture.Controller.Runtimes["session-2"].InitialOutputTask!;
		loadingChanges.ShouldBe([true]);

		fixture.Host.RaiseScreenSnapshotReceived(second.Record.Id, "ready", stable: false);
		loadingChanges.ShouldBe([true]);

		fixture.Host.RaiseScreenSnapshotReceived(second.Record.Id, string.Empty, stable: true);
		loadingChanges.ShouldBe([true]);

		fixture.Host.RaiseScreenSnapshotReceived(second.Record.Id, "ready", stable: true);
		loadingChanges.ShouldBe([true, false]);

		loadingChanges.Clear();
		await fixture.Controller.SelectSessionAsync(first, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		loadingChanges.ShouldBeEmpty();
	}

	[Test]
	public async Task Showing_a_web_page_drops_terminal_loading_and_pending_focus()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var second = fixture.ViewModel.Sessions[1];
		await fixture.Controller.SelectSessionAsync(second, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Controller.PresentedSurface.ShouldBe(new PresentedSurface.Terminal(second, Loading: true, FocusWhenLoaded: true));
		List<bool> loadingChanges = [];
		fixture.Controller.TerminalLoadingChanged += (_, isLoading) => loadingChanges.Add(isLoading);

		await fixture.Controller.SelectWebPageAsync(fixture.ViewModel.WebPages.Single(), TestContext.CurrentContext.CancellationToken);

		loadingChanges.ShouldBe([false]);
		fixture.Controller.PresentedSurface.ShouldBe(new PresentedSurface.Web());
	}

	[Test]
	public async Task Pending_focus_is_dropped_when_the_surface_moves_on()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var second = fixture.ViewModel.Sessions[1];
		await fixture.Controller.SelectSessionAsync(second, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectWebPageAsync(fixture.ViewModel.WebPages.Single(), TestContext.CurrentContext.CancellationToken);
		var focusCalls = fixture.Host.FocusCallCount;

		fixture.Host.RaiseScreenSnapshotReceived(second.Record.Id, "ready", stable: true);
		await fixture.Controller.FocusTerminalAfterLoadingAsync();

		fixture.Host.FocusCallCount.ShouldBe(focusCalls);
		fixture.Controller.PresentedSurface.ShouldBe(new PresentedSurface.Web());
	}

	[Test]
	public async Task Reselecting_a_starting_terminal_clears_its_loading_surface_as_before()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var second = fixture.ViewModel.Sessions[1];
		await fixture.Controller.SelectSessionAsync(second, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		List<bool> loadingChanges = [];
		fixture.Controller.TerminalLoadingChanged += (_, isLoading) => loadingChanges.Add(isLoading);

		await fixture.Controller.SelectSessionAsync(second, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);

		loadingChanges.ShouldBe([false]);
		fixture.Controller.PresentedSurface.ShouldBe(new PresentedSurface.Terminal(second, Loading: false, FocusWhenLoaded: false));
	}

	[Test]
	public async Task Opening_a_project_document_shows_project_docs_without_a_notes_row()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var plan = Path.Combine(fixture.Root, "docs", "plans", "p.md");
		Directory.CreateDirectory(Path.GetDirectoryName(plan)!);
		await File.WriteAllTextAsync(plan, "# Plan", TestContext.CurrentContext.CancellationToken);

		(await fixture.Controller.OpenProjectDocumentAsync(
				workspace.Id,
				"docs/plans/p.md",
				TestContext.CurrentContext.CancellationToken))
			.ShouldBeTrue();

		var screen = fixture.Controller.PresentedSurface.ShouldBeOfType<PresentedSurface.Project>().Screen;
		screen.SelectedTab.ToString().ShouldBe("Docs");
		fixture.Controller.CurrentDocsAndNotes.ShouldNotBeNull().SelectedNode.ShouldNotBeNull().RelativePath.ShouldBe("docs/plans/p.md");
		workspace.TreeItems.OfType<ProjectNoteViewModel>().ShouldBeEmpty();
	}

	[Test]
	public async Task Legacy_notes_selection_opens_overview_with_the_same_document()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var note = await fixture.ViewModel.ShowNotesTabAsync(workspace.Id, CancellationToken.None);
		var document = fixture.ViewModel.GetOrCreateNoteDocument(note);
		await document.LoadAsync(CancellationToken.None);
		document.SetText("retained notes");
		await fixture.Controller.SelectNoteAsync(note);
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().SelectedTab.ShouldBe(ProjectScreenTab.Overview);
		fixture.Controller.CurrentNoteDocument.ShouldBeSameAs(document);
		document.Text.ShouldBe("retained notes");
	}

	[Test]
	public async Task Startup_restores_project_docs_without_starting_stopped_terminals()
	{
		await using ControllerFixture fixture = new();
		await File.WriteAllTextAsync(Path.Combine(fixture.Root, "guide.md"), "restored guide");
		await File.WriteAllTextAsync(fixture.Paths.SessionRestorationPath,
			"""{"schemaVersion":1,"liveTerminalIds":[],"loadedWebPageIds":[],"unreadTerminalIds":[],"selection":{"projectId":"project-1","itemId":null,"projectScreenTab":"Docs","markdownRelativePath":"guide.md"},"orchestratorWasRunning":false}""");
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().SelectedTab.ToString().ShouldBe("Docs");
		fixture.Controller.CurrentDocsAndNotes.ShouldNotBeNull().ActiveDocument.ShouldNotBeNull().Text.ShouldBe("restored guide");
		fixture.Backends.ShouldBeEmpty();
		await fixture.Controller.ShutdownAsync();
		var saved = await File.ReadAllTextAsync(fixture.Paths.SessionRestorationPath);
		saved.ShouldContain("guide.md");
	}

	[Test]
	public async Task Board_conflict_retains_text_across_same_project_navigation_and_blocks_departure()
	{
		await using ControllerFixture fixture = new(seedCheckpoint: false, withBoard: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var project = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.OpenProjectScreenAsync(project, ProjectScreenTab.Board);
		var screen = fixture.Controller.CurrentProjectScreen!;
		var board = screen.Board!;
		await board.CreateAsync("Task", CancellationToken.None);
		var card = board.SelectedCard!;
		board.Editor!.Description = "Mine";
		await board.Workspace.ExecuteAsync(new UpdateCard(card.Id, BoardRevisions.ForCard(card), new() { Description = new("Agent") }), new("agent", "Agent"), CancellationToken.None);
		await screen.SelectTabAsync(ProjectScreenTab.Docs, CancellationToken.None);
		screen.SelectedTab.ShouldBe(ProjectScreenTab.Docs);
		await fixture.Controller.SelectSessionAsync(project.Sessions.First(), startIfNeeded: false);
		fixture.Controller.CurrentProjectScreen.ShouldBeNull();
		await Should.ThrowAsync<InvalidOperationException>(() => fixture.Controller.OpenDashboardAsync());
		await fixture.Controller.OpenProjectScreenAsync(project, ProjectScreenTab.Board);
		board.Editor.Description.ShouldBe("Mine");
		board.Editor.SaveStatus.State.ShouldBe(DocumentSaveState.Conflict);
		board.Editor.Reload();
		await fixture.Controller.OpenDashboardAsync();
	}

	[Test]
	public async Task Startup_restores_board_and_cards_without_starting_terminals()
	{
		await using ControllerFixture fixture = new(withBoard: true);
		var projectRoot = (await fixture.Store.LoadAsync(CancellationToken.None)).Projects[0].RootPath;
		await fixture.ViewModel.GetOrCreateProjectBoard(projectRoot).ExecuteAsync(new CreateCard("Retained", "", null), new(null, "You"), CancellationToken.None);
		await File.WriteAllTextAsync(fixture.Paths.SessionRestorationPath,
			"""{"schemaVersion":1,"liveTerminalIds":[],"loadedWebPageIds":[],"unreadTerminalIds":[],"selection":{"projectId":"project-1","itemId":null,"projectScreenTab":"Board"},"orchestratorWasRunning":false}""");
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Controller.CurrentProjectScreen!.SelectedTab.ShouldBe(ProjectScreenTab.Board);
		fixture.Controller.CurrentProjectScreen.Board!.Cards.Single().Title.ShouldBe("Retained");
		fixture.Backends.ShouldBeEmpty();
	}

	[Test]
	public async Task Clicking_a_project_row_opens_its_screen_on_overview()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();

		await fixture.Controller.SelectItemAsync(workspace, TestContext.CurrentContext.CancellationToken);

		var project = fixture.Controller.PresentedSurface.ShouldBeOfType<PresentedSurface.Project>();
		project.Screen.Workspace.ShouldBeSameAs(workspace);
		project.Screen.SelectedTab.ShouldBe(ProjectScreenTab.Overview);
		fixture.Controller.CurrentProjectScreen.ShouldBeSameAs(project.Screen);
	}

	[Test]
	public async Task Clicking_a_project_row_selects_the_project_instead_of_the_previous_tab()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var session = fixture.ViewModel.Sessions[0];
		await fixture.Controller.SelectSessionAsync(session, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Controller.SelectedTabDetails.ShouldNotBeNull();

		await fixture.Controller.SelectItemAsync(workspace, TestContext.CurrentContext.CancellationToken);

		workspace.IsCurrentProject.ShouldBeTrue();
		fixture.ViewModel.SelectedSession.ShouldBeNull();
		session.IsCurrentTerminal.ShouldBeFalse();
		fixture.ViewModel.VisibleQuickActions.ShouldBeEmpty();
		fixture.Controller.SelectedTabDetails.ShouldBeNull();
	}

	[Test]
	public async Task Selecting_a_tab_after_the_project_screen_unselects_the_project()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.SelectItemAsync(workspace, TestContext.CurrentContext.CancellationToken);

		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[0],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);

		workspace.IsCurrentProject.ShouldBeFalse();
		fixture.ViewModel.Sessions[0].IsCurrentTerminal.ShouldBeTrue();
	}

	[Test]
	public async Task Closing_an_unselected_tab_keeps_the_project_screen()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.SelectItemAsync(workspace, TestContext.CurrentContext.CancellationToken);

		await fixture.Controller.CloseSessionAsync(fixture.ViewModel.Sessions[0], TestContext.CurrentContext.CancellationToken);

		fixture.Controller.PresentedSurface.ShouldBeOfType<PresentedSurface.Project>().Screen.Workspace.ShouldBeSameAs(workspace);
		workspace.IsCurrentProject.ShouldBeTrue();
	}

	[Test]
	public async Task Opening_the_git_popup_does_not_open_the_project_screen()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		await fixture.Controller.SelectWorkspaceAsync(fixture.ViewModel.Workspaces.Single());

		fixture.Controller.PresentedSurface.ShouldNotBeOfType<PresentedSurface.Project>();
	}

	[Test]
	public async Task A_review_log_path_opens_the_review_logs_tab_with_that_log()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var log = Path.Combine(fixture.Root, ".pact", "reviews", "2026-10-26-1200-code-review-a.md");
		Directory.CreateDirectory(Path.GetDirectoryName(log)!);
		await File.WriteAllTextAsync(log, "# Review", TestContext.CurrentContext.CancellationToken);

		(await fixture.Controller.OpenProjectDocumentAsync(
				workspace.Id,
				".pact/reviews/2026-10-26-1200-code-review-a.md",
				TestContext.CurrentContext.CancellationToken))
			.ShouldBeTrue();

		var screen = fixture.Controller.PresentedSurface.ShouldBeOfType<PresentedSurface.Project>().Screen;
		screen.SelectedTab.ShouldBe(ProjectScreenTab.ReviewLogs);
		screen.SelectedReviewLog.ShouldBe(".pact/reviews/2026-10-26-1200-code-review-a.md");
		screen.ReviewLogText.ShouldBe("# Review");
		workspace.Notes.ShouldBeEmpty();
	}

	// A confirmation dialog awaits the user while other surfaces can come up,
	// so deletion acts on the screen that was confirmed.
	[Test]
	public async Task Review_logs_are_deleted_on_the_confirmed_screen_even_after_it_is_left()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var folder = Path.Combine(fixture.Root, ".pact", "reviews");
		Directory.CreateDirectory(folder);
		await File.WriteAllTextAsync(Path.Combine(folder, "2026-10-26-1200-code-review-a.md"), "# A", TestContext.CurrentContext.CancellationToken);
		await File.WriteAllTextAsync(Path.Combine(folder, "2026-10-26-1300-code-review-b.md"), "# B", TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.OpenProjectScreenAsync(workspace, ProjectScreenTab.ReviewLogs, TestContext.CurrentContext.CancellationToken);
		var screen = fixture.Controller.CurrentProjectScreen.ShouldNotBeNull();
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[0],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CurrentProjectScreen.ShouldBeNull();

		await fixture.Controller.DeleteReviewLogAsync(screen, ".pact/reviews/2026-10-26-1300-code-review-b.md");
		File.Exists(Path.Combine(folder, "2026-10-26-1300-code-review-b.md")).ShouldBeFalse();

		await fixture.Controller.DeleteAllReviewLogsAsync(screen);
		Directory.EnumerateFiles(folder).ShouldBeEmpty();
	}

	[Test]
	public async Task Current_changes_follow_the_project_of_the_shown_session()
	{
		await using ControllerFixture fixture = new(gitRepository: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();

		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[0],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);

		var changes = fixture.Controller.CurrentChanges.ShouldNotBeNull();
		fixture.Reader.ChangeReads.ShouldBeGreaterThan(0);
		await fixture.Controller.OpenProjectScreenAsync(
			workspace,
			ProjectScreenTab.Changes,
			TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Changes.ShouldBeSameAs(changes);
		fixture.Controller.CurrentProjectScreen!.SelectedTab.ShouldBe(ProjectScreenTab.Changes);
	}

	[Test]
	public async Task Right_panel_navigation_selects_branch_or_working_tree_in_the_same_project_review()
	{
		await using ControllerFixture fixture = new(gitRepository: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.OpenProjectScreenAsync(workspace, ProjectScreenTab.Overview, CancellationToken.None);
		await fixture.Controller.OpenReviewScopeAsync(GitReviewScope.Unmerged, CancellationToken.None);
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().SelectedTab.ShouldBe(ProjectScreenTab.Changes);
		fixture.Controller.CurrentChanges.ShouldNotBeNull().SelectedReviewScope.ShouldBe(GitReviewScope.Unmerged);
		await fixture.Controller.OpenCurrentChangesAsync(CancellationToken.None);
		fixture.Controller.CurrentChanges.ShouldNotBeNull().IsWorkingTree.ShouldBeTrue();
		fixture.Controller.CurrentProjectScreen!.Workspace.ShouldBeSameAs(workspace);
	}

	[TestCase(true)]
	[TestCase(false)]
	public async Task Pending_sidebar_navigation_cannot_replace_a_newer_source_choice(bool olderBranch)
	{
		GatedMarkdownStore store = new();
		await using ControllerFixture fixture = new(gitRepository: true, markdownStore: store);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await File.WriteAllTextAsync(Path.Combine(workspace.RootPath, "README.md"), "# Readme");
		await fixture.Controller.OpenProjectScreenAsync(workspace, ProjectScreenTab.Overview, CancellationToken.None);
		var screen = fixture.Controller.CurrentProjectScreen!;
		var docs = screen.SelectTabAsync(ProjectScreenTab.Docs, CancellationToken.None);
		await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
		await screen.SelectTabAsync(ProjectScreenTab.Changes, CancellationToken.None);
		var changes = fixture.Controller.CurrentChanges!;
		if (!olderBranch)
		{ await changes.SelectReviewScopeAsync(GitReviewScope.Unmerged, CancellationToken.None); }
		var older = olderBranch ? fixture.Controller.OpenReviewScopeAsync(GitReviewScope.Unmerged, CancellationToken.None)
			: fixture.Controller.OpenCurrentChangesAsync(CancellationToken.None);
		older.IsCompleted.ShouldBeFalse();
		if (olderBranch)
		{ await changes.SelectCommitAsync(null, CancellationToken.None); }
		else
		{ await changes.SelectReviewScopeAsync(GitReviewScope.Unmerged, CancellationToken.None); }
		store.Release.SetResult();
		await older;
		await docs;
		changes.SelectedReviewScope.ShouldBe(olderBranch ? GitReviewScope.Uncommitted : GitReviewScope.Unmerged);
	}

	[Test]
	public async Task Remarks_follow_the_shown_project()
	{
		await using ControllerFixture fixture = new(gitRepository: true, secondGitProject: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var first = fixture.ViewModel.Workspaces.Single(workspace => workspace.RootPath == fixture.Root);
		var second = fixture.ViewModel.Workspaces.Single(workspace => workspace.RootPath == fixture.SecondRoot);

		await fixture.Controller.OpenProjectScreenAsync(first, ProjectScreenTab.Changes, TestContext.CurrentContext.CancellationToken);
		var remarks = fixture.Controller.CurrentRemarks.ShouldNotBeNull();
		fixture.Controller.CurrentProjectScreen!.Remarks.ShouldBeSameAs(remarks);

		await fixture.Controller.OpenProjectScreenAsync(second, ProjectScreenTab.Changes, TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CurrentRemarks.ShouldNotBeNull().ShouldNotBeSameAs(remarks);

		await fixture.Controller.CloseWorkspaceAsync(second, TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CurrentRemarks.ShouldNotBeSameAs(remarks);
	}

	[Test]
	public async Task An_agent_reply_reaches_the_open_changes_tab()
	{
		await using ControllerFixture fixture = new(gitRepository: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.OpenProjectScreenAsync(workspace, ProjectScreenTab.Changes, TestContext.CurrentContext.CancellationToken);
		var remarks = fixture.Controller.CurrentRemarks.ShouldNotBeNull();
		var book = fixture.Controller.RemarkBooks.For(fixture.Root);
		await book.AddAsync(new RemarkAnchor("a.cs", RemarkSide.Old, 1, "x", [], [], "head", null), null, "why?", CancellationToken.None);
		await book.CompleteSendAsync(
			(await book.BeginSendAsync("s1", CancellationToken.None))!,
			new PromptDeliveryResult(PromptDeliveryOutcome.Confirmed, WriteAttempted: true, SubmitAttempted: true),
			CancellationToken.None);

		await book.AgentReplyAsync("C1", "because", resolve: false, CancellationToken.None);

		await WaitUntilAsync(() => remarks.Elsewhere.Any(thread => thread.Id == "C1" && thread.StateText == "Answered"));
		remarks.OpenCount.ShouldBe(1);
	}

	[Test]
	public async Task Sending_remarks_delivers_to_the_picked_session()
	{
		await using ControllerFixture fixture = new(gitRepository: true);
		List<(string Session, string Text)> delivered = [];
		fixture.Controller.RemarkDelivery = (session, text, _) =>
		{
			delivered.Add((session, text));
			return Task.FromResult(new PromptDeliveryResult(PromptDeliveryOutcome.Confirmed, WriteAttempted: true, SubmitAttempted: true));
		};
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.OpenProjectScreenAsync(workspace, ProjectScreenTab.Changes, TestContext.CurrentContext.CancellationToken);
		var remarks = fixture.Controller.CurrentRemarks.ShouldNotBeNull();
		await fixture.Controller.RemarkBooks.For(fixture.Root)
			.AddAsync(new RemarkAnchor("a.cs", RemarkSide.Old, 1, "x", [], [], "head", null), null, "why?", CancellationToken.None);
		var target = remarks.SendTargets[^1];
		target.Title.ShouldBe(workspace.Sessions[^1].Title);

		await remarks.SendAsync(target.SessionId, CancellationToken.None);

		var (session, text) = delivered.ShouldHaveSingleItem();
		session.ShouldBe(workspace.Sessions[^1].Record.Id);
		text.ShouldContain("C1 · a.cs, removed line 1 of base head · why?");
	}

	[Test]
	public async Task Transfer_opens_a_new_profile_with_an_independent_conversation_and_file_links()
	{
		await using ControllerFixture fixture = new(withSessions: false);
		var token = TestContext.CurrentContext.CancellationToken;
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), token);
		var workspace = fixture.ViewModel.Workspaces.Single();
		AgentProfileRecord codex = new("source", AgentKind.Codex, "Codex", "codex", "codex resume", "pwsh")
		{
			NativeConfigDirectory = Path.Combine(fixture.Root, "source")
		};
		AgentProfileRecord claude = new("dest", AgentKind.Claude, "Claude PT", "claude", "claude --resume", "pwsh")
		{
			NativeConfigDirectory = Path.Combine(fixture.Root, "target")
		};
		AgentProfileRecord agy = new("agy", AgentKind.Agy, "Agy", "agy", "agy --continue", "pwsh");
		fixture.ViewModel.ReplaceShellProfiles([codex, claude, agy, claude with { Id = "missing", ResumeCommandTemplate = null },
			agy with { Id = "fixed", ResumeCommandTemplate = "agy --conversation abc" }]);
		var original = Guid.NewGuid();
		var folder = Directory.CreateDirectory(Path.Combine(codex.NativeConfigDirectory, "sessions", "2026"));
		var log = Path.Combine(folder.FullName, $"rollout-test-{original}.jsonl");
		const string dialogue = """
			{"type":"event_msg","timestamp":"2026-01-01T10:00:00Z","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"text","text":"first question"}]}}}
			{"type":"event_msg","timestamp":"2026-01-01T10:00:01Z","payload":{"type":"item_completed","item":{"type":"AgentMessage","content":[{"type":"Text","text":"first answer"}]}}}
			""";
		await File.WriteAllTextAsync(log, dialogue, token);
		AgentFileLink file = new(Path.Combine(fixture.Root, "report.pdf"), "Report", DateTimeOffset.UtcNow);
		var source = await fixture.ViewModel.CreateSessionAsync("original", workspace.Id, codex.Kind, codex.DisplayName,
			fixture.Root, codex.CommandTemplate, $"codex resume {original}", token, launchProfile: codex, fileLinks: [file]);
		await fixture.Controller.SelectSessionAsync(source, startIfNeeded: false, cancellationToken: token);
		fixture.Controller.TransferTargets(source).ShouldBe([claude, agy]);

		await fixture.Controller.TransferSessionAsync(source, claude, token);

		var copy = fixture.ViewModel.SelectedSession.ShouldNotBeNull().Record;
		copy.LaunchProfileId.ShouldBe(claude.Id);
		copy.NativeConfigDirectory.ShouldBe(claude.NativeConfigDirectory);
		copy.FileLinks.ShouldHaveSingleItem().ShouldBe(file);
		var id = Guid.Parse(AgentResumeCommandExtractor.TryGetResumeId(copy.ResumeCommand)!);
		id.ShouldNotBe(original);
		fixture.Backends.Last().LastStartOptions.ShouldNotBeNull().CommandLine.ShouldContain(id.ToString());
		var imported = Directory.GetFiles(claude.NativeConfigDirectory, $"{id}.jsonl", SearchOption.AllDirectories).Single();
		var lines = await File.ReadAllLinesAsync(imported, token);
		lines.Length.ShouldBe(2);
		lines[0].ShouldContain("first question");
		lines[1].ShouldContain("first answer");
		await fixture.ViewModel.RemoveSessionFileLinkAsync(copy.Id, file.Path, token);
		source.Record.FileLinks.ShouldHaveSingleItem().ShouldBe(file);
		(await File.ReadAllTextAsync(log, token)).ShouldBe(dialogue);
	}

	[Test]
	public async Task Agent_files_follow_the_shown_session()
	{
		await using ControllerFixture fixture = new(gitRepository: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var token = TestContext.CurrentContext.CancellationToken;
		await fixture.Controller.SelectSessionAsync(fixture.ViewModel.Sessions[0], startIfNeeded: true, cancellationToken: token);
		var file = Path.Combine(Path.GetTempPath(), "agent-file.txt");

		await fixture.ViewModel.AddSessionFileLinkAsync("session-2", new AgentFileLink(file, null, DateTimeOffset.UtcNow), token);

		fixture.Controller.CurrentAgentFiles.ShouldNotBeNull().Items.ShouldBeEmpty();
		await fixture.Controller.SelectSessionAsync(fixture.ViewModel.Sessions[1], startIfNeeded: true, cancellationToken: token);
		fixture.Controller.CurrentAgentFiles.ShouldNotBeNull().Items.ShouldHaveSingleItem().Path.ShouldBe(file);
		await fixture.Controller.SelectItemAsync(workspace, token);
		fixture.Controller.CurrentAgentFiles.ShouldBeNull();
	}

	[Test]
	public async Task Opening_an_agent_file_shows_its_document()
	{
		await using var fixture = await AgentFileFixtureAsync();
		var item = new AgentFileItem(@"C:\x\a.txt", "a.txt", "x", @"C:\x\a.txt");

		await fixture.Controller.OpenAgentFileAsync(item, CancellationToken.None);

		fixture.Controller.ShownAgentFile.ShouldNotBeNull().FullPath.ShouldBe(@"C:\x\a.txt");
		fixture.Controller.ShownAgentFileProjectId.ShouldBe("project-1");
	}

	[Test]
	public async Task Changing_the_shown_surface_closes_the_agent_file()
	{
		await using var fixture = await AgentFileFixtureAsync();
		await fixture.Controller.OpenAgentFileAsync(new AgentFileItem(@"C:\x\a.txt", "a.txt", "x", ""), CancellationToken.None);

		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[1],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);

		fixture.Controller.ShownAgentFile.ShouldBeNull();
	}

	[Test]
	public async Task A_slower_earlier_open_does_not_replace_a_later_one()
	{
		await using var fixture = await AgentFileFixtureAsync();
		var loads = GateLoads(fixture.Controller);

		var first = fixture.Controller.OpenAgentFileAsync(new AgentFileItem(@"C:\x\a.txt", "a.txt", "x", ""), CancellationToken.None);
		var second = fixture.Controller.OpenAgentFileAsync(new AgentFileItem(@"C:\x\b.txt", "b.txt", "x", ""), CancellationToken.None);
		loads[@"C:\x\b.txt"].SetResult(Document(@"C:\x\b.txt"));
		await second;
		loads[@"C:\x\a.txt"].SetResult(Document(@"C:\x\a.txt"));
		await first;

		fixture.Controller.ShownAgentFile.ShouldNotBeNull().FullPath.ShouldBe(@"C:\x\b.txt");
	}

	[Test]
	public async Task A_load_finishing_after_close_does_not_reopen_the_panel()
	{
		await using var fixture = await AgentFileFixtureAsync();
		var loads = GateLoads(fixture.Controller);

		var open = fixture.Controller.OpenAgentFileAsync(new AgentFileItem(@"C:\x\a.txt", "a.txt", "x", ""), CancellationToken.None);
		fixture.Controller.CloseAgentFile();
		loads[@"C:\x\a.txt"].SetResult(Document(@"C:\x\a.txt"));
		await open;

		fixture.Controller.ShownAgentFile.ShouldBeNull();
	}

	[Test]
	public async Task A_load_finishing_after_switching_away_and_back_does_not_open_the_panel()
	{
		await using var fixture = await AgentFileFixtureAsync();
		var loads = GateLoads(fixture.Controller);
		var token = TestContext.CurrentContext.CancellationToken;

		var open = fixture.Controller.OpenAgentFileAsync(new AgentFileItem(@"C:\x\a.txt", "a.txt", "x", ""), CancellationToken.None);
		await fixture.Controller.SelectSessionAsync(fixture.ViewModel.Sessions[1], startIfNeeded: true, cancellationToken: token);
		await fixture.Controller.SelectSessionAsync(fixture.ViewModel.Sessions[0], startIfNeeded: true, cancellationToken: token);
		loads[@"C:\x\a.txt"].SetResult(Document(@"C:\x\a.txt"));
		await open;

		fixture.Controller.ShownAgentFile.ShouldBeNull();
	}

	[Test]
	public async Task Removing_a_link_updates_the_list_and_leaves_an_open_panel_open()
	{
		await using var fixture = await AgentFileFixtureAsync();
		var token = TestContext.CurrentContext.CancellationToken;
		var file = Path.Combine(Path.GetTempPath(), "agent-file.txt");
		await fixture.ViewModel.AddSessionFileLinkAsync("session-1", new AgentFileLink(file, null, DateTimeOffset.UtcNow), token);
		var files = fixture.Controller.CurrentAgentFiles.ShouldNotBeNull();
		await fixture.Controller.OpenAgentFileAsync(files.Items.Single(), token);

		await files.RemoveAsync(files.Items.Single(), token);

		files.Items.ShouldBeEmpty();
		fixture.Controller.ShownAgentFile.ShouldNotBeNull();
	}

	[Test]
	public async Task Pausing_the_project_closes_an_open_agent_file_and_its_list()
	{
		await using var fixture = await AgentFileFixtureAsync(withSecondSession: false);
		var token = TestContext.CurrentContext.CancellationToken;
		await fixture.Controller.OpenAgentFileAsync(new AgentFileItem(@"C:\x\a.txt", "a.txt", "x", ""), token);
		fixture.Controller.ShownAgentFile.ShouldNotBeNull();

		await fixture.Controller.PauseWorkspaceAsync(fixture.ViewModel.Workspaces.Single(), token);

		fixture.Controller.ShownAgentFile.ShouldBeNull();
		fixture.Controller.CurrentAgentFiles.ShouldBeNull();
	}

	[Test]
	public async Task A_load_finishing_after_the_project_paused_does_not_open_the_panel()
	{
		await using var fixture = await AgentFileFixtureAsync(withSecondSession: false);
		var loads = GateLoads(fixture.Controller);
		var token = TestContext.CurrentContext.CancellationToken;

		var open = fixture.Controller.OpenAgentFileAsync(new AgentFileItem(@"C:\x\a.txt", "a.txt", "x", ""), token);
		await fixture.Controller.PauseWorkspaceAsync(fixture.ViewModel.Workspaces.Single(), token);
		loads[@"C:\x\a.txt"].SetResult(Document(@"C:\x\a.txt"));
		await open;

		fixture.Controller.ShownAgentFile.ShouldBeNull();
	}

	private static async Task<ControllerFixture> AgentFileFixtureAsync(bool withSecondSession = true)
	{
		ControllerFixture fixture = new(withSecondSession: withSecondSession);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[0],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Controller.AgentFileLoader = (path, root, _) => Task.FromResult(Document(path));
		return fixture;
	}

	private static Dictionary<string, TaskCompletionSource<AgentFileDocument>> GateLoads(AvaloniaMainShellController controller)
	{
		Dictionary<string, TaskCompletionSource<AgentFileDocument>> loads = new(StringComparer.Ordinal);
		controller.AgentFileLoader = (path, _, _) =>
		{
			TaskCompletionSource<AgentFileDocument> load = new(TaskCreationOptions.RunContinuationsAsynchronously);
			loads[path] = load;
			return load.Task;
		};
		return loads;
	}

	private static AgentFileDocument Document(string path) =>
		new(path, Path.GetFileName(path), "text", null, IsMarkdown: false, null, null);

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		for (var attempt = 0; attempt < 200 && !condition(); attempt++)
		{
			await Task.Delay(10);
		}

		condition().ShouldBeTrue();
	}

	[Test]
	public async Task Pausing_a_project_without_sessions_while_its_screen_is_shown_leaves_the_screen()
	{
		ManualTimeProvider time = new();
		await using ControllerFixture fixture = new(withSessions: false, gitRepository: true, timeProvider: time);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.SelectItemAsync(workspace, TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CurrentChanges.ShouldNotBeNull();

		await fixture.Controller.PauseWorkspaceAsync(workspace, TestContext.CurrentContext.CancellationToken);

		fixture.Controller.PresentedSurface.ShouldNotBeOfType<PresentedSurface.Project>();
		fixture.Controller.CurrentChanges.ShouldBeNull();
		var reads = fixture.Reader.ChangeReads;
		time.Advance(ProjectChangesViewModel.ReconcileInterval);
		time.Advance(ProjectChangesViewModel.ReconcileInterval);
		fixture.Reader.ChangeReads.ShouldBe(reads);
	}

	[Test]
	public async Task Closing_a_project_while_its_screen_is_shown_leaves_the_screen()
	{
		await using ControllerFixture fixture = new(gitRepository: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.SelectItemAsync(workspace, TestContext.CurrentContext.CancellationToken);

		await fixture.Controller.CloseWorkspaceAsync(workspace, TestContext.CurrentContext.CancellationToken);

		fixture.Controller.PresentedSurface.ShouldNotBeOfType<PresentedSurface.Project>();
		fixture.Controller.CurrentChanges.ShouldBeNull();
	}

	[Test]
	public async Task Switching_browser_pages_moves_current_changes_between_projects()
	{
		var now = DateTimeOffset.UtcNow;
		var rootTabs = RootTabsRecord.CreateDefault() with
		{
			WebPages = [new WebPageRecord("web-root", "Root page", "https://root.example.test", "https://root.example.test", now, now)]
		};
		await using ControllerFixture fixture = new(gitRepository: true, secondGitProject: true, rootTabs: rootTabs);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var token = TestContext.CurrentContext.CancellationToken;
		WebPageViewModel Page(string id)
		{
			return fixture.ViewModel.Workspaces.SelectMany(workspace => workspace.WebPages)
				.Concat(fixture.ViewModel.RootTabs.WebPages)
				.Single(page => page.Record.Id == id);
		}

		await fixture.Controller.SelectWebPageAsync(Page("web-1"), token);
		fixture.Controller.CurrentChanges.ShouldNotBeNull().ProjectRoot.ShouldBe(fixture.Root);

		await fixture.Controller.SelectWebPageAsync(Page("web-second"), token);
		fixture.Controller.CurrentChanges.ShouldNotBeNull().ProjectRoot.ShouldBe(fixture.SecondRoot);

		await fixture.Controller.SelectWebPageAsync(Page("web-root"), token);
		fixture.Controller.CurrentChanges.ShouldBeNull();

		await fixture.Controller.SelectWebPageAsync(Page("web-1"), token);
		fixture.Controller.CurrentChanges.ShouldNotBeNull().ProjectRoot.ShouldBe(fixture.Root);
	}

	[Test]
	public async Task Moving_a_project_to_another_repository_reads_the_new_one()
	{
		await using ControllerFixture fixture = new(gitRepository: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.SelectItemAsync(workspace, TestContext.CurrentContext.CancellationToken);
		var before = fixture.Controller.CurrentChanges.ShouldNotBeNull();
		var other = Path.Combine(fixture.Root, "other");
		Directory.CreateDirectory(Path.Combine(other, ".git"));

		workspace.UpdateRecord(workspace.Record with { RootPath = other });

		var after = fixture.Controller.CurrentChanges.ShouldNotBeNull();
		after.ShouldNotBeSameAs(before);
		after.ProjectRoot.ShouldBe(other);
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().Changes.ShouldBeSameAs(after);
	}

	[Test]
	public async Task Pausing_after_a_resume_capture_leaves_no_change_list_running()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty, gitRepository: true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[0],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CurrentChanges.ShouldNotBeNull();

		await fixture.Controller.PauseWorkspaceAsync(workspace, TestContext.CurrentContext.CancellationToken);

		fixture.Controller.CurrentChanges.ShouldBeNull();
	}

	[Test]
	public async Task Leaving_notes_unsubscribes_and_invalidates_a_notes_selection()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var note = await fixture.ViewModel.ShowNotesTabAsync(workspace.Id, TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectNoteAsync(note, TestContext.CurrentContext.CancellationToken);
		var docs = fixture.Controller.CurrentDocsAndNotes.ShouldNotBeNull();
		fixture.Controller.CompleteNotesSelection("selected note", new(SelectionActionSourceKind.Notes, 40, 60, true));
		fixture.Controller.IsNotesSelectionSource.ShouldBeTrue();

		await fixture.Controller.SelectSessionAsync(fixture.ViewModel.Sessions[0], startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.IsNotesSelectionSource.ShouldBeFalse();
		List<string?> changes = [];
		fixture.Controller.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
		await docs.SelectSectionAsync(DocsAndNotesSection.Docs, TestContext.CurrentContext.CancellationToken);
		changes.ShouldBeEmpty();
	}

	[Test]
	public async Task Pausing_a_root_session_from_notes_shows_only_its_paused_placeholder()
	{
		await using ControllerFixture fixture = new(
			firstResumeCommand: string.Empty,
			rootTabs: RootTabsWithLiveCodex(resumeCommand: null));
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var root = await StartRootThenShowNotesAsync(fixture);

		await fixture.Controller.PauseRootSessionAsync(root, TestContext.CurrentContext.CancellationToken);

		AssertOnlyPausedPlaceholder(fixture, root);
	}

	[Test]
	public async Task Pausing_a_root_session_from_notes_after_a_capture_timeout_shows_only_its_paused_placeholder()
	{
		ManualTimeProvider time = new(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero));
		// The project's own Codex keeps a concrete resume command, so disposing the fixture does
		// not wait on a capture deadline that nobody advances.
		await using ControllerFixture fixture = new(
			rootTabs: RootTabsWithLiveCodex(resumeCommand: "codex resume"),
			timeProvider: time);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var root = await StartRootThenShowNotesAsync(fixture);
		var deadlineCreated = time.WaitForTimerCreatedAsync(TimeSpan.FromSeconds(20));

		var pause = fixture.Controller.PauseRootSessionAsync(root, TestContext.CurrentContext.CancellationToken);
		await deadlineCreated.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CurrentContext.CancellationToken);
		time.Advance(TimeSpan.FromSeconds(20));
		await pause.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CurrentContext.CancellationToken);

		AssertOnlyPausedPlaceholder(fixture, root);
	}

	private static RootTabsRecord RootTabsWithLiveCodex(string? resumeCommand)
	{
		var now = DateTimeOffset.UtcNow;
		SessionRecord rootSession = new(
			"root-session",
			AgentKind.Codex,
			"Root Codex",
			Path.GetTempPath(),
			"codex",
			resumeCommand,
			SessionStatus.Stopped,
			now,
			now);
		return new RootTabsRecord(1, null, [rootSession], [], []);
	}

	private static async Task<SessionViewModel> StartRootThenShowNotesAsync(ControllerFixture fixture)
	{
		var root = fixture.ViewModel.RootTabs.Sessions.Single();
		await fixture.Controller.SelectSessionAsync(root, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Controller.HasActiveTerminalProcess(root).ShouldBeTrue();
		var workspace = fixture.ViewModel.Workspaces.Single();
		var note = await fixture.ViewModel.ShowNotesTabAsync(workspace.Id, TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectNoteAsync(note, TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CurrentDocsAndNotes.ShouldNotBeNull();
		return root;
	}

	private static void AssertOnlyPausedPlaceholder(ControllerFixture fixture, SessionViewModel root)
	{
		fixture.Controller.PresentedSurface.ShouldBe(new PresentedSurface.PausedSession(root));
		fixture.Controller.CurrentDocsAndNotes.ShouldBeNull();
		fixture.Controller.CurrentNoteDocument.ShouldBeNull();
		fixture.Controller.IsPausedItemVisible.ShouldBeTrue();
		fixture.Controller.IsTerminalVisible.ShouldBeFalse();
		fixture.ViewModel.SelectedSession.ShouldBeSameAs(root);
	}

	[Test]
	public async Task Rapid_webview_resizes_are_observed_and_finish_at_the_latest_dimensions()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		TaskCompletionSource firstResizeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource releaseFirstResize = new(TaskCreationOptions.RunContinuationsAsynchronously);
		var resizeCount = 0;
		fixture.Backends[0].ResizeHandler = async (_, _) =>
		{
			if (Interlocked.Increment(ref resizeCount) == 1)
			{
				firstResizeEntered.SetResult();
				await releaseFirstResize.Task;
			}
		};

		fixture.Host.RaiseResize("session-1", 100, 30);
		await firstResizeEntered.Task.WaitAsync(TestContext.CurrentContext.CancellationToken);
		fixture.Host.RaiseResize("session-1", 101, 37);
		var drain = fixture.Controller.GetEventTasks().CompleteAndDrainAsync();

		drain.IsCompleted.ShouldBeFalse();
		releaseFirstResize.SetResult();
		await drain;

		fixture.Backends[0].ResizeRequests.ShouldBe([(100, 30), (101, 37)]);
		fixture.Controller.SelectedTabDetails.ShouldNotBeNull()
			.Rows.Single(row => row.Label == "Viewport").Value.ShouldBe("101 × 37");
		fixture.Controller.StatusText.ShouldBeNull();
	}

	[Test]
	public async Task External_process_metrics_poll_only_for_the_selected_live_terminal_when_enabled()
	{
		var sampledAt = new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero);
		ManualTimeProvider time = new(sampledAt);
		FakeProcessTreeSnapshotReader reader = new(
			new ProcessTreeSnapshot(
				42,
				2,
				1024 * 1024,
				new Dictionary<int, TimeSpan> { [42] = TimeSpan.FromSeconds(1) },
				sampledAt),
			new ProcessTreeSnapshot(
				42,
				2,
				2 * 1024 * 1024,
				new Dictionary<int, TimeSpan> { [42] = TimeSpan.FromSeconds(1.2) },
				sampledAt.AddSeconds(2)));
		await using ControllerFixture fixture = new(
			timeProvider: time,
			processTreeSnapshotReader: reader,
			terminalProcessId: 42);
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		fixture.Controller.SetExternalProcessMetricsEnabled(true);
		time.Advance(TimeSpan.Zero);

		fixture.Controller.SelectedTabDetails.ShouldNotBeNull()
			.Rows.Single(row => row.Label == "Working set").Value.ShouldBe("1.0 MiB");
		reader.RootProcessIds.ShouldBe([42]);

		time.Advance(TimeSpan.FromSeconds(2));
		fixture.Controller.SelectedTabDetails.ShouldNotBeNull()
			.Rows.Single(row => row.Label == "CPU").Value.ShouldNotBe("Sampling…");

		await fixture.Controller.SelectWebPageAsync(
			fixture.ViewModel.WebPages.Single(),
			TestContext.CurrentContext.CancellationToken);
		time.Advance(TimeSpan.FromSeconds(2));

		reader.RootProcessIds.ShouldBe([42, 42]);
		fixture.Controller.SelectedTabDetails.ShouldNotBeNull()
			.Rows.ShouldNotContain(row => row.Label == "Working set");
	}

	[Test]
	public async Task External_process_metrics_show_selected_web_page_and_shared_runtime_groups()
	{
		var sampledAt = new DateTimeOffset(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);
		FakeWebProcessMetricsReader reader = new(new WebProcessMetricsSnapshot(
			new ProcessSetSnapshot(
				2,
				2 * 1024 * 1024,
				new Dictionary<int, TimeSpan> { [20] = TimeSpan.FromSeconds(1) },
				sampledAt),
			new ProcessSetSnapshot(
				4,
				8 * 1024 * 1024,
				new Dictionary<int, TimeSpan> { [100] = TimeSpan.FromSeconds(2) },
				sampledAt)));
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false,
			webProcessMetricsSnapshotReader: reader);
		fixture.Controller.WebPageHostFactory = new FakeWebPageHostFactory();
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		fixture.Controller.SetExternalProcessMetricsEnabled(true);
		await reader.WaitForReadAsync();
		await WaitForDetailRowAsync(fixture.Controller, "Page renderers");

		reader.PageIds.ShouldBe(["web-1"]);
		fixture.Controller.SelectedTabDetails.ShouldNotBeNull()
			.Rows.Single(row => row.Label == "Page working set").Value.ShouldBe("2.0 MiB");
		fixture.Controller.SelectedTabDetails.Rows
			.Single(row => row.Label == "Shared working set").Value.ShouldBe("8.0 MiB");
	}

	[Test]
	public async Task External_metrics_refresh_preserves_selected_details_and_unchanged_rows()
	{
		var sampledAt = new DateTimeOffset(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);
		ManualTimeProvider time = new(sampledAt);
		using QueuedUiTaskDispatcher dispatcher = new();
		FakeWebProcessMetricsReader reader = new(
			WebMetricsSnapshot(sampledAt, pageCpuSeconds: 1),
			WebMetricsSnapshot(sampledAt.AddSeconds(2), pageCpuSeconds: 1.2));
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false,
			timeProvider: time,
			uiTaskDispatcher: dispatcher,
			webProcessMetricsSnapshotReader: reader);
		fixture.Controller.WebPageHostFactory = new FakeWebPageHostFactory();
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		fixture.Controller.SetExternalProcessMetricsEnabled(true);
		await reader.WaitForReadCountAsync(1);
		await dispatcher.RunUntilAsync(() =>
			fixture.Controller.SelectedTabDetails?.Rows.Any(
				row => row.Label == "Page renderers") == true);
		var details = fixture.Controller.SelectedTabDetails.ShouldNotBeNull();
		var address = details.Rows.Single(row => row.Label == "Address");

		await time.WaitForTimerCountAsync(TimeSpan.FromSeconds(2), 1)
			.WaitAsync(TimeSpan.FromSeconds(1));
		time.Advance(TimeSpan.FromSeconds(2));
		await reader.WaitForReadCountAsync(2);
		await dispatcher.RunUntilAsync(() =>
			fixture.Controller.SelectedTabDetails?.Rows
				.FirstOrDefault(row => row.Label == "Page CPU")?.Value is { } value
			&& value != "Sampling…");

		fixture.Controller.SelectedTabDetails.ShouldBeSameAs(details);
		fixture.Controller.SelectedTabDetails.Rows
			.Single(row => row.Label == "Address").ShouldBeSameAs(address);
	}

	[Test]
	public async Task External_process_metrics_do_not_load_a_paused_web_page()
	{
		FakeWebProcessMetricsReader reader = new();
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false,
			webProcessMetricsSnapshotReader: reader);
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		fixture.Controller.SetExternalProcessMetricsEnabled(true);

		reader.PageIds.ShouldBeEmpty();
		fixture.Controller.SelectedTabDetails.ShouldNotBeNull()
			.Rows.Single(row => row.Label == "External metrics").Value.ShouldBe("Not loaded");
	}

	[Test]
	public async Task CopyWebPageAddressWritesFullResumeUrlToClipboard()
	{
		await using ControllerFixture fixture = new();
		var now = DateTimeOffset.UtcNow;
		WebPageViewModel page = new(new WebPageRecord(
			"web-copy",
			"GitLab",
			"https://gitlab.example/project",
			"https://gitlab.example/project/-/tags",
			now,
			now));

		await fixture.Controller.CopyWebPageAddressAsync(page);

		fixture.Clipboard.WrittenText.ShouldBe(page.ResumeUrl);
	}

	[Test]
	public async Task CopyWebPageAddressReportsClipboardFailure()
	{
		await using ControllerFixture fixture = new();
		fixture.Clipboard.NextWriteResult = false;
		var now = DateTimeOffset.UtcNow;
		WebPageViewModel page = new(new WebPageRecord(
			"web-copy",
			"GitLab",
			"https://gitlab.example/project",
			"https://gitlab.example/project/-/tags",
			now,
			now));

		await fixture.Controller.CopyWebPageAddressAsync(page);

		fixture.Controller.StatusText.ShouldBe("Could not copy the web page address to the clipboard.");
	}

	[Test]
	public async Task CopyTerminalSelectionReportsClipboardFailure()
	{
		await using ControllerFixture fixture = new();
		fixture.Host.SelectedTextBlocker = CompletedSelection("selected text");
		fixture.Clipboard.NextWriteResult = false;

		await fixture.Controller.CopyAsync();

		fixture.Controller.StatusText.ShouldBe("Could not copy the terminal selection to the clipboard.");
	}

	[Test]
	public async Task Concurrent_right_click_paste_requests_write_normalized_bracketed_text_once()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		TaskCompletionSource<string> clipboardRead = new(
			TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Clipboard.NextRead = clipboardRead.Task;

		fixture.Host.RaisePasteRequested();
		fixture.Host.RaisePasteRequested();
		clipboardRead.SetResult("first\r\nsecond\rthird");

		await WaitForEventTasksAsync(fixture);
		fixture.Backends[0].Inputs.ShouldBe(["\u001b[200~first\nsecond\nthird\u001b[201~"]);

		fixture.Clipboard.NextRead = Task.FromResult("again");
		fixture.Host.RaisePasteRequested();
		await WaitForEventTasksAsync(fixture);
		fixture.Backends[0].Inputs.ShouldBe(
			[
				"\u001b[200~first\nsecond\nthird\u001b[201~",
				"\u001b[200~again\u001b[201~"
			]);
	}

	[Test]
	public async Task Clipboard_paste_is_no_op_without_selected_session_and_never_starts_a_stopped_session()
	{
		await using ControllerFixture fixture = new();
		await fixture.ViewModel.LoadAsync(TestContext.CurrentContext.CancellationToken);
		fixture.Clipboard.NextRead = Task.FromResult("text");

		await Should.ThrowAsync<InvalidOperationException>(fixture.Controller.PasteAsync);

		fixture.Backends.ShouldBeEmpty();
		fixture.ViewModel.SelectedSession = null;
		await fixture.Controller.PasteAsync();
		fixture.Backends.ShouldBeEmpty();
	}

	[Test]
	public async Task GetActiveSessions_uses_live_controllers_instead_of_saved_status()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var workspace = fixture.ViewModel.Workspaces.Single();

		fixture.Controller.GetActiveSessions().Select(session => session.Record.Id)
			.ShouldBe(["session-1"]);
		fixture.Controller.GetActiveSessions(workspace.Sessions).Select(session => session.Record.Id)
			.ShouldBe(["session-1"]);
		fixture.Controller.HasActiveTerminalProcess(workspace.Sessions[1]).ShouldBeFalse();

		await fixture.Controller.SelectSessionAsync(
			workspace.Sessions[1],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);

		fixture.Controller.GetActiveSessions().Select(session => session.Record.Id)
			.ShouldBe(["session-1", "session-2"]);
	}

	[Test]
	public async Task ReloadExternalSettings_updates_catalogs_and_invalidates_cached_git_panel()
	{
		await using ControllerFixture fixture = new();
		Directory.CreateDirectory(Path.Combine(fixture.Root, ".git"));
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.SelectWorkspaceAsync(workspace);
		var firstPanel = fixture.Controller.CurrentGitPanel.ShouldBeOfType<GitPanelViewModel>();

		await fixture.SettingsFileStore.SaveAsync(
			"shell-profiles.json",
								 /*lang=json,strict*/
								 """
            [
              {
                "id": "custom",
                "kind": "custom",
                "displayName": "Reloaded profile",
                "commandTemplate": "custom",
                "defaultShell": "pwsh"
              }
            ]
            """,
			TestContext.CurrentContext.CancellationToken);

		(await fixture.Controller.ReloadExternalSettingsAsync(TestContext.CurrentContext.CancellationToken)).ShouldBeTrue();
		fixture.ViewModel.ShellProfiles.ShouldHaveSingleItem().DisplayName.ShouldBe("Reloaded profile");
		fixture.Controller.CurrentGitPanel.ShouldBeNull();

		await fixture.Controller.SelectWorkspaceAsync(workspace);
		fixture.Controller.CurrentGitPanel.ShouldNotBeSameAs(firstPanel);
	}

	[Test]
	public async Task ReloadExternalSettings_reports_the_first_failure()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await File.WriteAllTextAsync(
			fixture.Paths.ShellProfilesPath,
			"{",
			TestContext.CurrentContext.CancellationToken);

		(await fixture.Controller.ReloadExternalSettingsAsync(TestContext.CurrentContext.CancellationToken)).ShouldBeFalse();
		fixture.Controller.StatusText.ShouldStartWith("Settings load failed: shell-profiles.json:");
		fixture.ViewModel.ShellProfiles.ShouldNotBeEmpty();
	}

	[Test]
	public async Task ReloadExternalSettingsAppliesMonitorRulesToAnAlreadyLoadedPage()
	{
		await using ControllerFixture fixture = new(withSessions: false);
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host =>
			{
				host.RaiseNavigationEventsOnNavigate = true;
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
			}
		};
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var page = fixture.ViewModel.WebPages.Single();
		await fixture.Controller.SelectWebPageAsync(page, CancellationToken.None);
		var host = factory.Hosts[page.Record.Id];
		host.EvaluationQueries.ShouldBeEmpty();
		await SaveMonitorRulesAsync(fixture, MonitorRule());

		(await fixture.Controller.ReloadExternalSettingsAsync(
			TestContext.CurrentContext.CancellationToken)).ShouldBeTrue();
		await host.WaitForNonNullQueryAsync().WaitAsync(TimeSpan.FromSeconds(5));

		host.EvaluationQueries.ShouldContain(query => query != null);
	}

	[Test]
	public async Task TestWebMonitorRuleOnCurrentTabReturnsErrorForSelectedUnloadedPage()
	{
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false);
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var page = fixture.ViewModel.WebPages.Single();
		fixture.ViewModel.SelectedWebPage.ShouldBeSameAs(page);
		page.IsBrowserLoaded.ShouldBeFalse();

		var result =
			await fixture.Controller.TestWebMonitorRuleOnCurrentTabAsync(
				MonitorRule(),
				TestContext.CurrentContext.CancellationToken);

		result.UrlMatched.ShouldBeFalse();
		result.Activity.ShouldBeNull();
		result.Revision.ShouldBeNull();
		result.Error.ShouldBe("No selected loaded web tab is available for testing.");
	}

	[Test]
	public async Task TestWebMonitorRuleOnCurrentTabUsesLoadedSelectedPageWithoutMutatingLiveState()
	{
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false);
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host => host.EvaluationResults.Enqueue(Task.FromResult(
				Evaluation("https://example.test", activity: true, revision: "1842")))
		};
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var page = fixture.ViewModel.WebPages.Single();
		var host = factory.Hosts["web-1"];
		page.SetMonitorUnread(true);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true),
			TestContext.CurrentContext.CancellationToken);
		var beforeStatus = page.MonitorStatus;
		var beforeSnapshot =
			(await fixture.SnapshotStore.LoadAsync("web-1", CancellationToken.None))
			.ShouldNotBeNull();
		var beforeRules = await File.ReadAllTextAsync(
			fixture.Paths.WebMonitorRulesPath,
			TestContext.CurrentContext.CancellationToken);

		var result =
			await fixture.Controller.TestWebMonitorRuleOnCurrentTabAsync(
				MonitorRule(),
				TestContext.CurrentContext.CancellationToken);

		result.UrlMatched.ShouldBeTrue();
		result.Activity.ShouldBe(true);
		result.Revision.ShouldBe("1842");
		result.Error.ShouldBeNull();
		host.EvaluationQueries.ShouldHaveSingleItem()
			.ShouldNotBeNull();
		page.MonitorStatus.ShouldBe(beforeStatus);
		(await fixture.SnapshotStore.LoadAsync("web-1", CancellationToken.None))
			.ShouldBe(beforeSnapshot);
		(await File.ReadAllTextAsync(
			fixture.Paths.WebMonitorRulesPath,
			TestContext.CurrentContext.CancellationToken))
			.ShouldBe(beforeRules);
	}

	[Test]
	public async Task SelectedPageAndWindowFactsAcknowledgeRetainedUnread()
	{
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false);
		await SaveMonitorRulesAsync(fixture, MonitorRule());
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true),
			TestContext.CurrentContext.CancellationToken);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var page = fixture.ViewModel.WebPages.Single();
		page.MonitorStatus.ShouldBe(WebMonitorStatus.Unread);
		fixture.Controller.SelectedTabDetails.ShouldNotBeNull()
			.Rows.Single(row => row.Label == "Address").Value.ShouldBe(page.ResumeUrl);
		fixture.Controller.SelectedTabDetails.Rows.Single(row => row.Label == "Monitor")
			.Value.ShouldBe("Unread");

		fixture.Controller.SetWebMonitorWindowFacts(visible: true, active: true);
		await WaitForMonitorStatusAsync(page, WebMonitorStatus.None);
		page.MonitorStatus.ShouldBe(WebMonitorStatus.None);
		fixture.Controller.SelectedTabDetails.Rows.Single(row => row.Label == "Monitor")
			.Value.ShouldBe("None");
		await fixture.MonitorCoordinator.UnregisterAsync(
			"web-1",
			deleteSnapshot: false,
			TestContext.CurrentContext.CancellationToken);

		((await fixture.SnapshotStore.LoadAsync("web-1", CancellationToken.None))?.Unread)
			.ShouldBe(false);
	}

	[Test]
	public async Task Opening_an_active_web_page_clears_its_unread_attention()
	{
		ManualTimeProvider time = new(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
		await using ControllerFixture fixture = new(activeItemId: "web-1", withSessions: false, timeProvider: time);
		var token = TestContext.CurrentContext.CancellationToken;
		var rule = MonitorRule();
		await SaveMonitorRulesAsync(fixture, rule);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true, activity: true, ruleFingerprint: WebMonitorRuleCompiler.Compile(rule).Fingerprint),
			token);
		fixture.Controller.WebPageHostFactory = new FakeWebPageHostFactory
		{
			ConfigureHost = host =>
			{
				host.RaiseNavigationEventsOnNavigate = true;
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: true, revision: "1")));
			}
		};
		var settleTimer = time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), token);
		var page = fixture.ViewModel.WebPages.Single();
		await settleTimer.WaitAsync(token);
		time.Advance(TimeSpan.FromMilliseconds(500));
		await WaitForMonitorStatusAsync(page, WebMonitorStatus.Activity);
		await fixture.Controller.OpenDashboardAsync(token);
		fixture.Controller.SetWebMonitorWindowFacts(visible: true, active: true);
		var feed = fixture.ViewModel.Attention;
		feed.Items.ShouldContain(item => item.Target == page);

		await fixture.Controller.SelectWebPageAsync(page, token);

		page.MonitorStatus.ShouldBe(WebMonitorStatus.Activity);
		feed.Items.ShouldNotContain(item => item.Target == page);
		await fixture.MonitorCoordinator.UnregisterAsync(page.Record.Id, deleteSnapshot: false, token);
		(await fixture.SnapshotStore.LoadAsync(page.Record.Id, token)).ShouldNotBeNull().Unread.ShouldBeFalse();
	}

	[Test]
	public async Task CoordinatorStatusAndDiagnosticCallbacksTargetOnlyTheirOwningPage()
	{
		ManualTimeProvider time = new(
			new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
		await using ControllerFixture fixture = new(
			withSecondWebPage: true,
			timeProvider: time);
		await SaveMonitorRulesAsync(fixture, MonitorRule());
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true),
			TestContext.CurrentContext.CancellationToken);
		TaskCompletionSource<WebMonitorEvaluation> evaluation =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host =>
			{
				host.RaiseNavigationEventsOnNavigate = true;
				host.EvaluationResults.Enqueue(evaluation.Task);
			}
		};
		fixture.Controller.WebPageHostFactory = factory;
		TaskCompletionSource<WebMonitorDiagnosticEventArgs> diagnostic =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.MonitorCoordinator.DiagnosticChanged += (_, change) =>
		{
			if (change.WebPageId == "web-1")
			{
				diagnostic.TrySetResult(change);
			}
		};
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var first = fixture.ViewModel.WebPages.Single(page => page.Record.Id == "web-1");
		var second = fixture.ViewModel.WebPages.Single(page => page.Record.Id == "web-2");

		var settleTimer =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		await fixture.Controller.SelectWebPageAsync(first, CancellationToken.None);
		await settleTimer.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		time.Advance(TimeSpan.FromMilliseconds(500));
		var host = factory.Hosts["web-1"];
		await host.WaitForEvaluationAsync(1);
		evaluation.SetException(new InvalidOperationException("Evaluation failed."));
		await diagnostic.Task.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);

		first.MonitorStatus.ShouldBe(WebMonitorStatus.Unread);
		first.MonitorDiagnostic.ShouldNotBeNull();
		second.MonitorStatus.ShouldBe(WebMonitorStatus.Paused);
		second.MonitorDiagnostic.ShouldBeNull();
	}

	[Test]
	public async Task ShutdownUnregistersWebPagesBeforeHostsAndLeavesCoordinatorUsable()
	{
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true),
			TestContext.CurrentContext.CancellationToken);
		var host = factory.Hosts["web-1"];
		var pageUnregisteredBeforeHost = false;
		host.Disposing = () =>
		{
			var result = fixture.MonitorCoordinator
				.TestAsync("web-1", MonitorRule(), CancellationToken.None)
				.GetAwaiter()
				.GetResult();
			result.Error.ShouldBe("No loaded web tab is registered for testing.");
			fixture.MonitorCoordinator
				.SetRulesAsync([], CancellationToken.None)
				.GetAwaiter()
				.GetResult();
			pageUnregisteredBeforeHost = true;
		};

		await fixture.Controller.ShutdownAsync();

		pageUnregisteredBeforeHost.ShouldBeTrue();
		(await fixture.SnapshotStore.LoadAsync("web-1", CancellationToken.None)).ShouldNotBeNull();
	}

	[Test]
	public async Task ControllerDisposalWaitsForInFlightMonitoringBeforeDisposingWebViews()
	{
		ManualTimeProvider time = new(
			new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false,
			timeProvider: time);
		await SaveMonitorRulesAsync(fixture, MonitorRule());
		TaskCompletionSource<WebMonitorEvaluation> evaluation =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host =>
			{
				host.RaiseNavigationEventsOnNavigate = true;
				host.EvaluationResults.Enqueue(evaluation.Task);
			}
		};
		fixture.Controller.WebPageHostFactory = factory;
		var settleTimer =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var host = factory.Hosts["web-1"];
		await settleTimer.WaitAsync(TestContext.CurrentContext.CancellationToken);
		time.Advance(TimeSpan.FromMilliseconds(500));
		await host.WaitForEvaluationAsync(1);

		var dispose = fixture.Controller.DisposeAsync().AsTask();
		dispose.IsCompleted.ShouldBeFalse();
		host.WaitForDisposalAsync().IsCompleted.ShouldBeFalse();
		host.Calls.ShouldNotContain("dispose");

		evaluation.SetResult(
			Evaluation("https://example.test", activity: false, revision: "1"));
		await dispose;
		await host.WaitForDisposalAsync();

		host.Calls.ShouldContain("dispose");
	}

	[Test]
	public void WebPageMonitorStatusNotifiesAndUsesActivityUnreadPausedNonePriority()
	{
		var now = DateTimeOffset.UtcNow;
		WebPageViewModel page = new(new WebPageRecord(
			"web-status",
			"Status",
			"https://example.test",
			"https://example.test",
			now,
			now));
		List<string?> changed = [];
		page.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

		page.MonitorStatus.ShouldBe(WebMonitorStatus.Paused);
		page.SetMonitorUnread(true);
		page.MonitorStatus.ShouldBe(WebMonitorStatus.Unread);
		page.SetMonitorStatus(WebMonitorStatus.Activity);
		page.MonitorStatus.ShouldBe(WebMonitorStatus.Activity);
		page.SetLoading(true);
		page.ShowMonitorActivity.ShouldBeFalse();
		page.SetLoading(false);
		page.SetMonitorStatus(WebMonitorStatus.None);
		page.MonitorStatus.ShouldBe(WebMonitorStatus.Paused);
		page.SetBrowserLoaded(true);
		page.MonitorStatus.ShouldBe(WebMonitorStatus.None);
		page.SetMonitorDiagnostic("web-1 / rule-1 / timeout");

		page.MonitorDiagnostic.ShouldBe("web-1 / rule-1 / timeout");
		page.MonitorToolTip.ShouldContain("web-1 / rule-1 / timeout");
		changed.ShouldContain(nameof(WebPageViewModel.MonitorStatus));
		changed.ShouldContain(nameof(WebPageViewModel.IsMonitorActive));
		changed.ShouldContain(nameof(WebPageViewModel.HasMonitorUnread));
		changed.ShouldContain(nameof(WebPageViewModel.MonitorDiagnostic));
		changed.ShouldContain(nameof(WebPageViewModel.MonitorToolTip));
		changed.ShouldContain(nameof(WebPageViewModel.ShowMonitorActivity));
	}

	[Test]
	public async Task AddProjectFromDirectoryCreatesSelectsAndRecordsRecentDirectory()
	{
		await using ControllerFixture fixture = new();
		var directory = Path.Combine(fixture.Root, "added-project");
		Directory.CreateDirectory(directory);

		await fixture.Controller.AddProjectFromDirectoryAsync(
			directory,
			TestContext.CurrentContext.CancellationToken);

		var selected = fixture.ViewModel.SelectedWorkspace.ShouldBeOfType<WorkspaceViewModel>();
		selected.RootPath.ShouldBe(Path.GetFullPath(directory));
		fixture.ViewModel.Workspaces.ShouldContain(workspace =>
			string.Equals(
				workspace.RootPath,
				Path.GetFullPath(directory),
				StringComparison.OrdinalIgnoreCase));
		(await fixture.RecentDirectoryStore.LoadAsync(TestContext.CurrentContext.CancellationToken)).ShouldHaveSingleItem().ShouldBe(Path.GetFullPath(directory));
	}

	[Test]
	public async Task AddingPausedProjectDirectoryRestoresItsSavedSessions()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces[0];
		var sessionIds = workspace.Sessions.Select(session => session.Record.Id).ToArray();
		sessionIds.ShouldNotBeEmpty();
		await fixture.Controller.PauseWorkspaceAsync(workspace);
		fixture.ViewModel.PausedWorkspaces.ShouldContain(workspace);

		await fixture.Controller.AddProjectFromDirectoryAsync(workspace.RootPath);

		fixture.ViewModel.PausedWorkspaces.ShouldNotContain(workspace);
		var restored = fixture.ViewModel.Workspaces.Single(item => item.Id == workspace.Id);
		restored.Sessions.Select(session => session.Record.Id).ShouldBe(sessionIds);
	}

	[Test]
	public async Task TerminalInputEventRecordsProductionControllerBoundary()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];

		fixture.Host.RaiseInputReceived(session.Record.Id, "\u001b[c");
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.DiagnosticSnapshot.Any(entry =>
			entry.Phase == "terminal-input-received"
			&& entry.Detail?.Contains($"session={session.Record.Id}", StringComparison.Ordinal) == true)
			.ShouldBeTrue();
		fixture.Controller.DiagnosticSnapshot.Any(entry =>
			entry.Phase == "terminal-input-processed"
			&& entry.Detail?.Contains("runtimeActive=True", StringComparison.Ordinal) == true)
			.ShouldBeTrue();
	}

	[Test]
	public async Task TerminalInputEventIsIgnoredAfterShutdownStarts()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		await fixture.Controller.ShutdownAsync();
		var inputCount = fixture.Backends[0].Inputs.Count;

		fixture.Host.RaiseInputReceived(session.Record.Id, "late-input");

		fixture.Backends[0].Inputs.Count.ShouldBe(inputCount);
		fixture.Controller.DiagnosticSnapshot.Any(entry =>
			entry.Phase == "terminal-input-received"
			&& entry.Detail?.Contains("length=10", StringComparison.Ordinal) == true)
			.ShouldBeFalse();
	}

	[Test]
	public async Task FirstBrowserActivationShowsHostBeforeNavigation()
	{
		await using ControllerFixture fixture = new();
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var page = fixture.ViewModel.WebPages.Single();
		page.IsBrowserLoaded.ShouldBeFalse();

		await fixture.Controller.SelectWebPageAsync(page, CancellationToken.None);

		var host = factory.Hosts[page.Record.Id];
		host.Calls.Count(call => call == "navigate").ShouldBe(1);
		host.Calls.Count(call => call == "show").ShouldBe(1);
		host.Calls.Count(call => call == "focus").ShouldBe(1);
		page.IsBrowserLoaded.ShouldBeTrue();
		fixture.Controller.IsTerminalVisible.ShouldBeFalse();
	}

	[Test]
	public async Task InitializeSweepsActiveAndPausedSnapshotsAndRestoresUnreadWithoutCreatingHosts()
	{
		await using ControllerFixture fixture = new(includePausedWorkspace: true);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true),
			TestContext.CurrentContext.CancellationToken);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-paused", unread: true),
			TestContext.CurrentContext.CancellationToken);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("orphan", unread: true),
			TestContext.CurrentContext.CancellationToken);

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		(await fixture.SnapshotStore.LoadAsync("web-1", CancellationToken.None)).ShouldNotBeNull();
		(await fixture.SnapshotStore.LoadAsync("web-paused", CancellationToken.None)).ShouldNotBeNull();
		(await fixture.SnapshotStore.LoadAsync("orphan", CancellationToken.None)).ShouldBeNull();
		fixture.ViewModel.WebPages.Single().MonitorStatus.ShouldBe(WebMonitorStatus.Unread);
		fixture.ViewModel.PausedWorkspaces.Single().WebPages.Single().MonitorStatus
			.ShouldBe(WebMonitorStatus.Unread);
		factory.Hosts.ShouldBeEmpty();
	}

	[Test]
	public async Task SnapshotSweepFailureDoesNotPreventRulesLoadsOrPersistedPageActivation()
	{
		FakeWebMonitorSnapshotReader snapshotReader = new()
		{
			SweepFailure = new IOException(@"snapshot sweep failed at C:\private\retained.json")
		};
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false,
			snapshotReader: snapshotReader);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		snapshotReader.LoadedWebPageIds.ShouldContain("web-1");
		fixture.Controller.DiagnosticSnapshot
			.ShouldContain(entry => entry.Phase == "web-monitor-rules-applied");
		var failure = fixture.Controller.DiagnosticSnapshot
			.Single(entry => entry.Phase == "web-monitor-snapshot-sweep-failed");
		var detail = failure.Detail.ShouldNotBeNull();
		detail.ShouldBe("category=io");
		detail.ShouldNotContain("private", Case.Insensitive);
		(fixture.ViewModel.SelectedWebPage?.Record.Id).ShouldBe("web-1");
		factory.Hosts.ShouldContainKey("web-1");
	}

	[Test]
	public async Task LockedRealSnapshotDoesNotBlockCoordinatorRegistrationOrPersistedPageActivation()
	{
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true),
			TestContext.CurrentContext.CancellationToken);
		var snapshotPath = Path.Combine(
			fixture.Paths.WebMonitorSnapshotsDirectory,
			"web-1.json");
		await using var snapshotLock = File.Open(
			snapshotPath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.None);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		var page = fixture.ViewModel.WebPages.Single();
		page.MonitorStatus.ShouldBe(WebMonitorStatus.None);
		(fixture.ViewModel.SelectedWebPage?.Record.Id).ShouldBe("web-1");
		factory.Hosts.ShouldContainKey("web-1");
		fixture.Controller.GetWebPageHostForDiagnostics("web-1").ShouldNotBeNull();
		fixture.Controller.DiagnosticSnapshot
			.ShouldContain(entry =>
				entry.Phase == "web-monitor-snapshot-sweep-failed"
				&& entry.Detail == "category=io");
		fixture.Controller.DiagnosticSnapshot
			.ShouldContain(entry =>
				entry.Phase == "web-monitor-register"
				&& entry.Detail == "page=web-1");
	}

	[Test]
	public async Task SnapshotLoadFailureIsolatedToPageWhileAnotherUnreadRestoresAndSelectionActivates()
	{
		FakeWebMonitorSnapshotReader snapshotReader = new();
		snapshotReader.LoadFailures.Add(
			"web-1",
			new UnauthorizedAccessException(
				@"snapshot denied at C:\private\web-1.json"));
		snapshotReader.Snapshots.Add(
			"web-2",
			Snapshot("web-2", unread: true));
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false,
			withSecondWebPage: true,
			snapshotReader: snapshotReader);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		var failed =
			fixture.ViewModel.WebPages.Single(page => page.Record.Id == "web-1");
		var restored =
			fixture.ViewModel.WebPages.Single(page => page.Record.Id == "web-2");
		failed.MonitorStatus.ShouldBe(WebMonitorStatus.None);
		restored.MonitorStatus.ShouldBe(WebMonitorStatus.Unread);
		snapshotReader.LoadedWebPageIds.ShouldBe(["web-1", "web-2"]);
		var failure = fixture.Controller.DiagnosticSnapshot
			.Single(entry => entry.Phase == "web-monitor-snapshot-load-failed");
		var detail = failure.Detail.ShouldNotBeNull();
		detail.ShouldBe("page=web-1;category=access");
		detail.ShouldNotContain("private", Case.Insensitive);
		(fixture.ViewModel.SelectedWebPage?.Record.Id).ShouldBe("web-1");
		factory.Hosts.ShouldContainKey("web-1");
	}

	[Test]
	public async Task SnapshotRestoreDoesNotSwallowCancellation()
	{
		FakeWebMonitorSnapshotReader snapshotReader = new()
		{
			SweepFailure = new OperationCanceledException("snapshot restore canceled")
		};
		await using ControllerFixture fixture = new(snapshotReader: snapshotReader);

		await Should.ThrowAsync<OperationCanceledException>(
			() => fixture.Controller.InitializeAsync(
				new Uri("file:///terminal.html"),
				TestContext.CurrentContext.CancellationToken));
	}

	[Test]
	public async Task PausedPageSnapshotLoadFailureKeepsPausedProjection()
	{
		FakeWebMonitorSnapshotReader snapshotReader = new();
		snapshotReader.LoadFailures.Add(
			"web-paused",
			new JsonException("invalid retained snapshot payload"));
		await using ControllerFixture fixture = new(
			includePausedWorkspace: true,
			snapshotReader: snapshotReader);

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		var paused =
			fixture.ViewModel.PausedWorkspaces.Single().WebPages.Single();
		paused.MonitorStatus.ShouldBe(WebMonitorStatus.Paused);
		fixture.Controller.DiagnosticSnapshot
			.ShouldContain(entry =>
				entry.Phase == "web-monitor-snapshot-load-failed"
				&& entry.Detail == "page=web-paused;category=data");
	}

	[Test]
	public async Task InitializeLoadsRulesBeforeRegisteringThePersistedActiveWebPage()
	{
		await using ControllerFixture fixture = new(activeItemId: "web-1");
		await SaveMonitorRulesAsync(fixture, MonitorRule());
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host =>
			{
				host.RaiseNavigationEventsOnNavigate = true;
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
			}
		};
		fixture.Controller.WebPageHostFactory = factory;

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var host = factory.Hosts["web-1"];
		await host.WaitForNonNullQueryAsync().WaitAsync(TimeSpan.FromSeconds(5));

		host.EvaluationQueries.ShouldContain(query => query != null);
		host.Calls.IndexOf("subscribe-navigation-started")
			.ShouldBeLessThan(host.Calls.IndexOf("read-source"));
		host.Calls.IndexOf("read-source").ShouldBeLessThan(host.Calls.IndexOf("navigate"));
	}

	[Test]
	public async Task StartupDefersSelectedPageAndWindowFactsUntilRulesAreAppliedBeforeRegistration()
	{
		await using ControllerFixture fixture = new(activeItemId: "web-1");
		await SaveMonitorRulesAsync(fixture, MonitorRule());
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;

		fixture.Controller.SetWebMonitorWindowFacts(visible: true, active: true);
		fixture.Controller.DiagnosticSnapshot
			.ShouldNotContain(entry => entry.Phase == "web-monitor-presentation-facts");

		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);

		var phases = fixture.Controller.DiagnosticSnapshot
			.Select(entry => entry.Phase)
			.Where(phase => phase.StartsWith("web-monitor-", StringComparison.Ordinal))
			.ToArray();
		var rulesApplied = Array.IndexOf(phases, "web-monitor-rules-applied");
		var presentationFacts = Array.IndexOf(phases, "web-monitor-presentation-facts");
		var registration = Array.IndexOf(phases, "web-monitor-register");
		rulesApplied.ShouldBeGreaterThanOrEqualTo(0);
		presentationFacts.ShouldBeGreaterThan(rulesApplied);
		registration.ShouldBeGreaterThan(presentationFacts);
		(fixture.ViewModel.SelectedWebPage?.Record.Id).ShouldBe("web-1");
	}

	[Test]
	public async Task NavigationStartedSuspendsEvaluationUntilCompletionAndDomSettle()
	{
		ManualTimeProvider time = new(
			new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
		await using ControllerFixture fixture = new(timeProvider: time);
		var rule = MonitorRule() with { PollIntervalSeconds = 6 };
		await SaveMonitorRulesAsync(fixture, rule);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot(
				"web-1",
				unread: false,
				ruleFingerprint: WebMonitorRuleCompiler.Compile(rule).Fingerprint),
			TestContext.CurrentContext.CancellationToken);
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host =>
			{
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "2")));
			}
		};
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var page = fixture.ViewModel.WebPages.Single();
		await fixture.Controller.SelectWebPageAsync(page, CancellationToken.None);
		var host = factory.Hosts[page.Record.Id];

		var initialSettleTimer =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		host.RaiseNavigationCompleted();
		await initialSettleTimer.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		var pollingTimer =
			time.WaitForTimerCreatedAsync(TimeSpan.FromSeconds(rule.PollIntervalSeconds));
		time.Advance(TimeSpan.FromMilliseconds(500));
		await host.WaitForEvaluationAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
		await pollingTimer.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		var baselineEvaluationCount = host.EvaluationQueries.Count;
		baselineEvaluationCount.ShouldBe(1);

		host.RaiseNavigationStarted();
		time.Advance(TimeSpan.FromSeconds(rule.PollIntervalSeconds + 1));
		await Task.Yield();
		host.EvaluationQueries.Count.ShouldBe(baselineEvaluationCount);

		var settleTimerCreated =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		host.RaiseNavigationCompleted();
		await settleTimerCreated.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		time.Advance(TimeSpan.FromMilliseconds(499));
		await Task.Yield();
		host.EvaluationQueries.Count.ShouldBe(baselineEvaluationCount);

		time.Advance(TimeSpan.FromMilliseconds(1));
		await host.WaitForEvaluationAsync(baselineEvaluationCount + 1)
			.WaitAsync(TimeSpan.FromSeconds(5));
		host.EvaluationQueries.Count.ShouldBe(baselineEvaluationCount + 1);

		var navigationPhases = fixture.Controller.DiagnosticSnapshot
			.Where(entry => entry.Phase.StartsWith(
				"web-monitor-navigation-",
				StringComparison.Ordinal))
			.Select(entry => entry.Phase)
			.ToArray();
		navigationPhases.ShouldContain("web-monitor-navigation-started");
		navigationPhases.ShouldContain("web-monitor-navigation-completed");
	}

	[Test]
	public async Task SelectingAnUnloadedPageCreatesAndRegistersExactlyOneHost()
	{
		await using ControllerFixture fixture = new();
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var page = fixture.ViewModel.WebPages.Single();

		await fixture.Controller.SelectWebPageAsync(page, CancellationToken.None);
		await fixture.Controller.SelectWebPageAsync(page, CancellationToken.None);

		factory.Hosts.Count.ShouldBe(1);
		var host = factory.Hosts[page.Record.Id];
		host.Calls.Count(call => call == "navigate").ShouldBe(1);
		host.Calls.IndexOf("subscribe-navigation-started")
			.ShouldBeLessThan(host.Calls.IndexOf("read-source"));
		host.Calls.IndexOf("read-source").ShouldBeLessThan(host.Calls.IndexOf("navigate"));
	}

	[Test]
	public async Task ConfirmedSpaUrlPersistsRawAddressAndMainFrameConfirmationDoesNotWriteTwice()
	{
		ManualTimeProvider time = new(
			new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
		await using ControllerFixture fixture = new(timeProvider: time);
		var rule = MonitorRule() with { PollIntervalSeconds = 6 };
		await SaveMonitorRulesAsync(fixture, rule);
		Uri spa = new("https://example.test/spa#details");
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host =>
			{
				host.RaiseNavigationEventsOnNavigate = true;
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation(spa.AbsoluteUri, activity: false, revision: "2")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation(spa.AbsoluteUri, activity: false, revision: "2")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation(spa.AbsoluteUri, activity: false, revision: "2")));
			}
		};
		fixture.Controller.WebPageHostFactory = factory;
		ConcurrentQueue<WebMonitorStableUrlChangedEventArgs> stableUrls = new();
		fixture.MonitorCoordinator.StableUrlChanged +=
			(_, change) => stableUrls.Enqueue(change);
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var page = fixture.ViewModel.WebPages.Single();
		var initialSettle =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		await fixture.Controller.SelectWebPageAsync(page, CancellationToken.None);
		var host = factory.Hosts[page.Record.Id];
		await initialSettle.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		var initialConfirmation =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		time.Advance(TimeSpan.FromMilliseconds(500));
		await initialConfirmation.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		var initialPolling =
			time.WaitForTimerCreatedAsync(TimeSpan.FromSeconds(rule.PollIntervalSeconds));
		time.Advance(TimeSpan.FromMilliseconds(500));
		await host.WaitForEvaluationAsync(3).WaitAsync(TimeSpan.FromSeconds(5));
		await initialPolling.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);

		var spaConfirmation =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		time.Advance(TimeSpan.FromSeconds(rule.PollIntervalSeconds));
		await spaConfirmation.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		var spaPolling =
			time.WaitForTimerCreatedAsync(TimeSpan.FromSeconds(rule.PollIntervalSeconds));
		time.Advance(TimeSpan.FromMilliseconds(500));
		await host.WaitForEvaluationAsync(6).WaitAsync(TimeSpan.FromSeconds(5));
		page.ResumeUrl.ShouldBe(spa.AbsoluteUri);
		await spaPolling.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		stableUrls.Count.ShouldBe(1);
		stableUrls.Single().DocumentUrl.ShouldBe(spa);

		var writesBeforeMainFrame = fixture.Store.ResumeUrlUpdateCount;
		var evaluationsBeforeMainFrame = host.EvaluationQueries.Count;
		var stableUrlsBeforeMainFrame = stableUrls.Count;
		Uri mainFrame = new("https://example.test/main#fragment");
		host.EvaluationResults.Enqueue(Task.FromResult(
			Evaluation(mainFrame.AbsoluteUri, activity: false, revision: "3")));
		host.EvaluationResults.Enqueue(Task.FromResult(
			Evaluation(mainFrame.AbsoluteUri, activity: false, revision: "3")));
		host.EvaluationResults.Enqueue(Task.FromResult(
			Evaluation(mainFrame.AbsoluteUri, activity: false, revision: "3")));
		host.RaiseNavigationStarted();
		host.RaiseSourceChanged(mainFrame);
		await fixture.Store.WaitForResumeUrlUpdateCountAsync(writesBeforeMainFrame + 1)
			.WaitAsync(TimeSpan.FromSeconds(5));
		var mainFrameSettle =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		host.RaiseNavigationCompleted();
		await mainFrameSettle.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		var mainFrameConfirmation =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		time.Advance(TimeSpan.FromMilliseconds(500));
		await mainFrameConfirmation.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		time.Advance(TimeSpan.FromMilliseconds(500));
		await host.WaitForEvaluationAsync(evaluationsBeforeMainFrame + 3)
			.WaitAsync(TimeSpan.FromSeconds(5));

		host.EvaluationQueries[evaluationsBeforeMainFrame].ShouldNotBeNull();
		host.EvaluationQueries[evaluationsBeforeMainFrame + 1].ShouldBeNull();
		host.EvaluationQueries[evaluationsBeforeMainFrame + 2].ShouldNotBeNull();
		stableUrls.Count.ShouldBe(stableUrlsBeforeMainFrame);
		fixture.Store.ResumeUrlUpdateCount.ShouldBe(writesBeforeMainFrame + 1);
		page.ResumeUrl.ShouldBe(mainFrame.AbsoluteUri);
	}

	[Test]
	public async Task CloseWebPageDeletesSnapshotBeforeDisposingItsHost()
	{
		await using ControllerFixture fixture = new(withSessions: false);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var page = fixture.ViewModel.WebPages.Single();
		await fixture.Controller.SelectWebPageAsync(page, CancellationToken.None);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true),
			TestContext.CurrentContext.CancellationToken);
		var host = factory.Hosts[page.Record.Id];
		var snapshotWasDeletedBeforeDispose = false;
		host.Disposing = () => snapshotWasDeletedBeforeDispose =
				!File.Exists(Path.Combine(fixture.Paths.WebMonitorSnapshotsDirectory, "web-1.json"));

		await fixture.Controller.CloseWebPageAsync(
			page,
			TestContext.CurrentContext.CancellationToken);

		snapshotWasDeletedBeforeDispose.ShouldBeTrue();
		host.Calls.Last().ShouldBe("dispose");
	}

	[Test]
	public async Task PauseUnregistersAndUnloadsWebHostsPreservesSnapshotsAndResumeStaysLazy()
	{
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: false),
			TestContext.CurrentContext.CancellationToken);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var page = workspace.WebPages.Single();
		var host = factory.Hosts[page.Record.Id];

		await fixture.Controller.PauseWorkspaceAsync(
			workspace,
			TestContext.CurrentContext.CancellationToken);

		page.IsBrowserLoaded.ShouldBeFalse();
		page.MonitorStatus.ShouldBe(WebMonitorStatus.Paused);
		host.Calls.ShouldContain("dispose");
		(await fixture.SnapshotStore.LoadAsync("web-1", CancellationToken.None)).ShouldNotBeNull();
		fixture.ViewModel.PausedWorkspaces.ShouldHaveSingleItem();
		var hostsBeforeResume = factory.Hosts.Count;

		await fixture.Controller.ResumeWorkspaceAsync(
			fixture.ViewModel.PausedWorkspaces.Single(),
			TestContext.CurrentContext.CancellationToken);

		factory.Hosts.Count.ShouldBe(hostsBeforeResume);
		page.IsBrowserLoaded.ShouldBeFalse();
		page.MonitorStatus.ShouldBe(WebMonitorStatus.Paused);
	}

	[Test]
	public async Task PauseReceivesFinalCoordinatorStatusBeforeUnloadingAnActivePage()
	{
		ManualTimeProvider time = new(
			new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false,
			timeProvider: time);
		var rule = MonitorRule();
		await SaveMonitorRulesAsync(fixture, rule);
		var compiled = WebMonitorRuleCompiler.Compile(rule);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot(
				"web-1",
				unread: true,
				activity: true,
				ruleFingerprint: compiled.Fingerprint),
			TestContext.CurrentContext.CancellationToken);
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host =>
			{
				host.RaiseNavigationEventsOnNavigate = true;
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: true, revision: "1")));
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: true, revision: "1")));
			}
		};
		fixture.Controller.WebPageHostFactory = factory;
		TaskCompletionSource<WebMonitorStatusChangedEventArgs> activity =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.MonitorCoordinator.StatusChanged += (_, change) =>
		{
			if (change.WebPageId == "web-1"
				&& change.Status == WebMonitorStatus.Activity)
			{
				activity.TrySetResult(change);
			}
		};
		var settleTimer =
			time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(500));
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var page = workspace.WebPages.Single();
		await settleTimer.WaitAsync(TestContext.CurrentContext.CancellationToken);
		time.Advance(TimeSpan.FromMilliseconds(500));
		await activity.Task.WaitAsync(TestContext.CurrentContext.CancellationToken);

		await fixture.Controller.PauseWorkspaceAsync(
			workspace,
			TestContext.CurrentContext.CancellationToken);

		page.MonitorStatus.ShouldBe(WebMonitorStatus.Unread);
		page.IsBrowserLoaded.ShouldBeFalse();
	}

	[Test]
	public async Task CloseWorkspaceDeletesSnapshotsBeforeDisposingAffectedHosts()
	{
		await using ControllerFixture fixture = new(
			activeItemId: "web-1",
			withSessions: false);
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		await fixture.SnapshotStore.SaveAsync(
			Snapshot("web-1", unread: true),
			TestContext.CurrentContext.CancellationToken);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var host = factory.Hosts["web-1"];
		var snapshotDeletedAtDispose = false;
		host.Disposing = () => snapshotDeletedAtDispose =
				!File.Exists(Path.Combine(fixture.Paths.WebMonitorSnapshotsDirectory, "web-1.json"));

		await fixture.Controller.CloseWorkspaceAsync(
			workspace,
			TestContext.CurrentContext.CancellationToken);

		snapshotDeletedAtDispose.ShouldBeTrue();
	}

	[Test]
	public async Task InitializeActivatesPersistedWebPageWithoutAnotherSelection()
	{
		await using ControllerFixture fixture = new(activeItemId: "web-1");
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;

		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		var page = fixture.ViewModel.WebPages.Single();
		fixture.ViewModel.SelectedWebPage.ShouldBeSameAs(page);
		page.IsBrowserLoaded.ShouldBeTrue();
		var host = factory.Hosts[page.Record.Id];
		host.Calls.Count(call => call == "show").ShouldBe(1);
		host.Calls.Count(call => call == "navigate").ShouldBe(1);
		host.Calls.Count(call => call == "focus").ShouldBe(1);
		fixture.Controller.IsTerminalVisible.ShouldBeFalse();
		fixture.Backends.ShouldBeEmpty();
	}

	[Test]
	public async Task BrowserNavigationFailureKeepsSelectedBrowserVisible()
	{
		await using ControllerFixture fixture = new();
		FakeWebPageHostFactory factory = new();
		fixture.Controller.WebPageHostFactory = factory;
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var page = fixture.ViewModel.WebPages.Single();
		await fixture.Controller.SelectWebPageAsync(page, CancellationToken.None);
		var host = factory.Hosts[page.Record.Id];
		host.Calls.Clear();

		host.RaiseNavigationFailed("unreachable");
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsTerminalVisible.ShouldBeFalse();
		fixture.ViewModel.SelectedWebPage.ShouldBeSameAs(page);
		host.Calls.ShouldNotContain("hide");
	}

	[Test]
	public async Task InitializeLoadsTreeBeforeWebViewAndStartsOnlyAfterReady()
	{
		await using ControllerFixture fixture = new();
		fixture.Host.InitializeBlocker = new(TaskCreationOptions.RunContinuationsAsynchronously);

		var initialize = fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Host.InitializeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

		fixture.Backends.Sum(backend => backend.StartCount).ShouldBe(0);
		fixture.Host.InitializeBlocker.SetResult(true);
		await initialize;

		fixture.Backends.Sum(backend => backend.StartCount).ShouldBe(1);
		fixture.Host.ShownSessions.Single().ShouldBe("session-1");
	}

	[Test]
	public async Task SelectingAnotherSessionPreservesPriorController()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var first = fixture.ViewModel.Sessions[0];
		var second = fixture.ViewModel.Sessions[1];
		fixture.Controller.Runtimes[first.Record.Id]
			.TryGetController(out var firstController).ShouldBeTrue();

		await fixture.Controller.SelectSessionAsync(second, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);

		fixture.Controller.Runtimes[first.Record.Id]
			.TryGetController(out var currentFirstController).ShouldBeTrue();
		currentFirstController.ShouldBeSameAs(firstController);
		firstController.IsActive.ShouldBeTrue();
		fixture.Controller.Runtimes[second.Record.Id]
			.TryGetController(out var secondController).ShouldBeTrue();
		secondController.IsActive.ShouldBeTrue();
	}

	[Test]
	public async Task RapidDoubleSelectionShowsOnlyLatestSession()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Host.ShownSessions.Clear();
		var first = fixture.ViewModel.Sessions[0];
		var second = fixture.ViewModel.Sessions[1];
		TaskCompletionSource<bool> secondShow = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource secondShowStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Host.ShowBlockers[second.Record.Id] = secondShow;
		fixture.Host.ShowStarted[second.Record.Id] = secondShowStarted;

		var firstSelection = fixture.Controller.SelectSessionAsync(second, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		await secondShowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
		var secondSelection = fixture.Controller.SelectSessionAsync(first, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		secondShow.SetResult(true);
		await Task.WhenAll(firstSelection, secondSelection);

		(fixture.ViewModel.SelectedSession?.Record.Id).ShouldBe(first.Record.Id);
		fixture.Host.ShownSessions.Last().ShouldBe(first.Record.Id);
		fixture.Controller.Runtimes.ContainsKey(second.Record.Id).ShouldBeFalse();
	}

	[Test]
	public async Task SelectingWebPageHidesTerminalWithoutStoppingController()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Controller.Runtimes["session-1"]
			.TryGetController(out var controller).ShouldBeTrue();

		await fixture.Controller.SelectWebPageAsync(fixture.ViewModel.WebPages.Single(), TestContext.CurrentContext.CancellationToken);

		fixture.Controller.IsTerminalVisible.ShouldBeFalse();
		controller.IsActive.ShouldBeTrue();
	}

	[Test]
	public async Task SelectingWebPageAfterNoteClearsNoteDocument()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var note = await fixture.ViewModel.ShowNotesTabAsync(workspace.Id, TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectNoteAsync(note, TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CurrentNoteDocument.ShouldNotBeNull();
		fixture.Controller.CurrentDocsAndNotes.ShouldNotBeNull();

		await fixture.Controller.SelectWebPageAsync(fixture.ViewModel.WebPages.Single(), TestContext.CurrentContext.CancellationToken);

		fixture.Controller.CurrentNoteDocument.ShouldBeNull();
		fixture.Controller.CurrentDocsAndNotes.ShouldBeNull();
		fixture.Controller.IsTerminalVisible.ShouldBeFalse();
	}

	[Test]
	public async Task RawSelectionIsDefaultAndQuickActionSubmitFollowsSendByDefault()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		(fixture.ViewModel.SelectedSelectionAction?.IsRaw).ShouldBe(true);
		await fixture.Controller.RunQuickActionAsync(new PromptTemplateRecord("manual", "Manual", "hello", false), TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.RunQuickActionAsync(new PromptTemplateRecord("submit", "Submit", "go", true), TestContext.CurrentContext.CancellationToken);

		fixture.Backends[0].Inputs[^2].EndsWith("\u001b[201~", StringComparison.Ordinal).ShouldBeTrue();
		fixture.Backends[0].Inputs[^1].EndsWith('\r').ShouldBeTrue();
	}

	[Test]
	public async Task A_template_sent_to_a_session_with_a_question_writes_nothing_and_says_why()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Host.RaiseScreenSnapshotReceived(
			"session-1",
			"Question 1/1 (1 unanswered)\n  Approve this edit?\n\n  › 1. Yes\n    2. No\n\n  tab to add notes | enter to submit answer | esc to interrupt");
		var inputsBefore = fixture.Backends[0].Inputs.Count;

		await fixture.Controller.RunQuickActionAsync(
			new PromptTemplateRecord("submit", "Submit", "go", true),
			TestContext.CurrentContext.CancellationToken);

		fixture.Backends[0].Inputs.Count.ShouldBe(inputsBefore);
		fixture.Controller.StatusText.ShouldNotBeNull().ShouldContain("waiting for an answer (Approve this edit?)");
	}

	[Test]
	public async Task ShutdownOverlayForwardsForceCloseUntilTerminalHostCleanup()
	{
		await using ControllerFixture fixture = new();
		var requests = 0;
		fixture.Controller.BusyOverlayActionRequested += (_, _) => requests++;

		fixture.Controller.BeginShutdown();
		await fixture.Controller.SetBusyOverlayAsync("Saving session state...", true, true, "Force close");
		fixture.Host.RaiseBusyOverlayActionRequested();

		fixture.Host.BusyOverlayCalls.Single().ShouldBe(("Saving session state...", true, true, "Force close"));
		requests.ShouldBe(1);

		await fixture.Controller.ShutdownAsync();
		fixture.Host.RaiseBusyOverlayActionRequested();
		requests.ShouldBe(1);
	}

	[Test]
	public async Task ReopeningGitWorkspaceReusesPanelAndRetainsLastLog()
	{
		await using ControllerFixture fixture = new();
		var now = DateTimeOffset.UtcNow;
		WorkspaceViewModel workspace = new(
			new ProjectRecord("git-project", "Git project", Path.GetTempPath(), now, now, null),
			_ => true);

		await fixture.Controller.SelectWorkspaceAsync(workspace);
		var first = fixture.Controller.CurrentGitPanel.ShouldBeOfType<GitPanelViewModel>();
		first.ReportError("last operation log");
		await fixture.Controller.SelectWorkspaceAsync(workspace);

		fixture.Controller.CurrentGitPanel.ShouldBeSameAs(first);
		fixture.Controller.CurrentGitPanel.LogText.Contains("last operation log", StringComparison.Ordinal).ShouldBeTrue();
	}

	[Test]
	public async Task TerminalSelectionCompletionOpensActionsAtTerminalAnchor()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Host.SelectedTextBlocker = CompletedSelection("selected");

		fixture.Host.RaiseSelectionChanged("session-1", true);
		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();

		fixture.Host.RaiseSelectionCompleted(
			new TerminalSelectionCompleted(
				"session-1",
				new TerminalSelectionAnchor(120, 80, 3)));
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
		fixture.Controller.SelectionActionsAnchor.ShouldBe(
			new SelectionActionAnchor(SelectionActionSourceKind.Terminal, 120, 80, true));
	}

	[Test]
	public async Task LateTerminalSelectionCompletionCannotReopenPanelAfterSelectionWasCleared()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Host.SelectedTextBlocker = new(TaskCreationOptions.RunContinuationsAsynchronously);

		fixture.Host.RaiseSelectionChanged("session-1", true);
		fixture.Host.RaiseSelectionCompleted(
			new TerminalSelectionCompleted(
				"session-1",
				new TerminalSelectionAnchor(120, 80, 3)));
		fixture.Host.RaiseSelectionChanged("session-1", false);
		fixture.Host.SelectedTextBlocker.SetResult("stale selection");
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task Selection_loss_closes_actions_and_restores_terminal_focus()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Host.SelectedTextBlocker = CompletedSelection("selected");
		var initialFocusCalls = fixture.Host.FocusCallCount;

		fixture.Host.RaiseSelectionCompleted(
			new TerminalSelectionCompleted(
				"session-1",
				new TerminalSelectionAnchor(120, 80, 3)));
		await WaitForEventTasksAsync(fixture);
		fixture.Host.RaiseSelectionChanged("session-1", false);

		await WaitForEventTasksAsync(fixture);
		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Host.FocusCallCount.ShouldBeGreaterThan(initialFocusCalls);
	}

	[Test]
	public async Task Terminal_interaction_closes_actions_opened_by_an_agent_owned_copy()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		fixture.Host.RaiseCopyRequested(
			new TerminalCopyRequest("session-1", "copied by the agent", new TerminalSelectionAnchor(120, 80, 3)));
		await WaitForEventTasksAsync(fixture);
		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();

		fixture.Host.RaiseSelectionDismissed("session-1");

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task Interaction_in_another_session_leaves_the_open_selection_actions_alone()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		fixture.Host.RaiseCopyRequested(
			new TerminalCopyRequest("session-1", "copied by the agent", new TerminalSelectionAnchor(120, 80, 3)));
		await WaitForEventTasksAsync(fixture);

		fixture.Host.RaiseSelectionDismissed("session-2");

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
	}

	[Test]
	public async Task Switching_sessions_invalidates_pending_selection_capture()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Host.SelectedTextBlocker = new(TaskCreationOptions.RunContinuationsAsynchronously);

		fixture.Host.RaiseSelectionCompleted(
			new TerminalSelectionCompleted(
				"session-1",
				new TerminalSelectionAnchor(120, 80, 3)));
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[1],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Host.SelectedTextBlocker.SetResult("stale selection");
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
	}

	[Test]
	public async Task Replacing_selected_session_invalidates_the_captured_source()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Controller.UpdateSelectionText("selected");

		fixture.ViewModel.SelectedSession = fixture.ViewModel.Sessions[1];

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task Closing_the_last_selected_session_invalidates_its_snapshot()
	{
		await using ControllerFixture fixture = new(withSecondSession: false);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var source = fixture.ViewModel.SelectedSession.ShouldNotBeNull();
		fixture.Controller.UpdateSelectionText("selected");

		await fixture.Controller.CloseSessionAsync(
			source,
			TestContext.CurrentContext.CancellationToken);

		fixture.ViewModel.SelectedSession.ShouldBeNull();
		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task Pausing_the_source_project_invalidates_its_snapshot()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var sourceProject = fixture.ViewModel.Workspaces.Single();
		fixture.Controller.UpdateSelectionText("selected");

		await fixture.Controller.PauseWorkspaceAsync(
			sourceProject,
			TestContext.CurrentContext.CancellationToken);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task Root_selection_survives_project_root_lifecycle(bool closeProject)
	{
		var now = DateTimeOffset.UtcNow;
		SessionRecord rootSession = new(
			"root-session",
			AgentKind.Codex,
			"Root Codex",
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			"codex",
			null,
			SessionStatus.Stopped,
			now,
			now);
		await using ControllerFixture fixture = new(
			projectId: "root",
			rootTabs: new RootTabsRecord(
				1,
				rootSession.Id,
				[rootSession],
				[],
				[]));
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		fixture.ViewModel.SelectedSession.ShouldBeSameAs(fixture.ViewModel.RootTabs.Sessions.Single());
		fixture.Controller.UpdateSelectionText("root selection");
		var project = fixture.ViewModel.Workspaces.Single();

		if (closeProject)
		{
			await fixture.Controller.CloseWorkspaceAsync(
				project,
				TestContext.CurrentContext.CancellationToken);
		}
		else
		{
			await fixture.Controller.PauseWorkspaceAsync(
				project,
				TestContext.CurrentContext.CancellationToken);
		}

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
		await fixture.Controller.SendSelectionToSessionAsync(
			target: fixture.ViewModel.RootTabs.Sessions.Single(),
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Backends.Single().Inputs.ShouldContain(
			input => input.Contains("root selection", StringComparison.Ordinal));
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task Project_root_selection_routes_then_invalidates_with_its_project(bool closeProject)
	{
		var now = DateTimeOffset.UtcNow;
		SessionRecord rootSession = new(
			"root-session",
			AgentKind.Codex,
			"Root Codex",
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			"codex",
			null,
			SessionStatus.Stopped,
			now,
			now);
		await using ControllerFixture fixture = new(
			projectId: "root",
			rootTabs: new RootTabsRecord(
				1,
				rootSession.Id,
				[rootSession],
				[],
				[]));
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var project = fixture.ViewModel.Workspaces.Single();
		var source = project.Sessions[0];
		await fixture.Controller.SelectSessionAsync(
			source,
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Controller.UpdateSelectionText("project selection");

		await fixture.Controller.SendSelectionToSessionAsync(
			source,
			TestContext.CurrentContext.CancellationToken);

		fixture.Backends[^1].Inputs.ShouldContain(
			input => input.Contains("project selection", StringComparison.Ordinal));
		fixture.Controller.UpdateSelectionText("project selection");
		if (closeProject)
		{
			await fixture.Controller.CloseWorkspaceAsync(
				project,
				TestContext.CurrentContext.CancellationToken);
		}
		else
		{
			await fixture.Controller.PauseWorkspaceAsync(
				project,
				TestContext.CurrentContext.CancellationToken);
		}

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task Closing_the_last_notes_project_invalidates_its_snapshot()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var sourceProject = fixture.ViewModel.Workspaces.Single();
		var note = await fixture.ViewModel.ShowNotesTabAsync(
			sourceProject.Id,
			TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectNoteAsync(note, TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CompleteNotesSelection(
			"selected",
			new SelectionActionAnchor(SelectionActionSourceKind.Notes, 40, 60, true));

		await fixture.Controller.CloseWorkspaceAsync(
			sourceProject,
			TestContext.CurrentContext.CancellationToken);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task Switching_the_active_notes_document_invalidates_its_snapshot()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var sourceProject = fixture.ViewModel.Workspaces.Single();
		var note = await fixture.ViewModel.ShowNotesTabAsync(
			sourceProject.Id,
			TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectNoteAsync(note, TestContext.CurrentContext.CancellationToken);
		fixture.Controller.CompleteNotesSelection(
			"selected",
			new SelectionActionAnchor(SelectionActionSourceKind.Notes, 40, 60, true));

		await fixture.Controller.CurrentDocsAndNotes.ShouldNotBeNull().SelectSectionAsync(
			DocsAndNotesSection.Docs,
			TestContext.CurrentContext.CancellationToken);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task Successful_session_route_does_not_close_a_replacement_snapshot()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var source = fixture.ViewModel.Sessions[0];
		var target = fixture.ViewModel.Sessions[1];
		await fixture.Controller.SelectSessionAsync(
			target,
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectSessionAsync(
			source,
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		TaskCompletionSource releaseWrite =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.Backends[1].InputWriteBlocker = releaseWrite;
		fixture.Controller.UpdateSelectionText("first snapshot");

		var send = fixture.Controller.SendSelectionToSessionAsync(
			target,
			TestContext.CurrentContext.CancellationToken);
		await fixture.Backends[1].InputWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
		fixture.Controller.UpdateSelectionText("replacement snapshot");
		releaseWrite.SetResult();
		await send;

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
	}

	[Test]
	public async Task Successful_notes_route_does_not_close_a_replacement_snapshot()
	{
		TaskCompletionSource releaseAppend =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		BlockingNotesStore notesStore = new() { AppendBlocker = releaseAppend };
		await using ControllerFixture fixture = new(notesStore: notesStore);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var project = fixture.ViewModel.Workspaces.Single();
		fixture.Controller.UpdateSelectionText("first snapshot");

		var send = fixture.Controller.SendSelectionToNotesAsync(
			new ProjectNotesTargetViewModel(project.Id, project.Name),
			TestContext.CurrentContext.CancellationToken);
		await notesStore.AppendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
		fixture.Controller.UpdateSelectionText("replacement snapshot");
		releaseAppend.SetResult();
		await send;

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
	}

	[Test]
	public async Task SendTo_with_nothing_selected_says_so()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		var sent = await fixture.Controller.SendSelectionToSessionAsync(
			fixture.ViewModel.Sessions[1],
			TestContext.CurrentContext.CancellationToken);

		sent.ShouldBeFalse();
		fixture.Controller.StatusText.ShouldBe("Nothing to send: no selected text.");
	}

	[Test]
	public async Task SendTo_after_switching_tabs_reports_that_nothing_is_selected()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Controller.UpdateSelectionText("selected");
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[1],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);

		var sent = await fixture.Controller.SendSelectionToSessionAsync(
			fixture.ViewModel.Sessions[1],
			TestContext.CurrentContext.CancellationToken);

		sent.ShouldBeFalse();
		fixture.Controller.StatusText.ShouldBe("Nothing to send: no selected text.");
	}

	[Test]
	public async Task Failed_session_route_keeps_the_current_snapshot_open()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var source = fixture.ViewModel.Sessions[0];
		var target = fixture.ViewModel.Sessions[1];
		await fixture.Controller.SelectSessionAsync(
			target,
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectSessionAsync(
			source,
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		fixture.Backends[1].InputWriteFailure = new IOException("write failed");
		fixture.Controller.UpdateSelectionText("selected");

		await Should.ThrowAsync<InvalidOperationException>(() =>
			fixture.Controller.SendSelectionToSessionAsync(
				target,
				TestContext.CurrentContext.CancellationToken));

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
	}

	[Test]
	public async Task Osc52CopyOpensSelectionActionsAtTerminalAnchor()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		fixture.Host.RaiseCopyRequested(
			new TerminalCopyRequest(
				"session-1",
				"copied by claude",
				new TerminalSelectionAnchor(120, 80, 3)));
		await WaitForEventTasksAsync(fixture);

		(fixture.ViewModel.SelectedSelectionAction?.IsRaw).ShouldBe(true);
		fixture.Controller.SelectionActionsAnchor.ShouldBe(
			new SelectionActionAnchor(SelectionActionSourceKind.Terminal, 120, 80, true));
	}

	[Test]
	public async Task Osc52CopyFromInactiveSessionIsIgnored()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[1],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);

		fixture.Host.RaiseCopyRequested(
			new TerminalCopyRequest(
				"session-1",
				"copied by hidden terminal",
				new TerminalSelectionAnchor(120, 80, 3)));
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task Osc52CopyInvalidatesPendingTerminalSelectionCapture()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Host.SelectedTextBlocker = new(TaskCreationOptions.RunContinuationsAsynchronously);

		fixture.Host.RaiseSelectionCompleted(
			new TerminalSelectionCompleted(
				"session-1",
				new TerminalSelectionAnchor(120, 80, 3)));
		fixture.Host.RaiseCopyRequested(
			new TerminalCopyRequest(
				"session-1",
				"new OSC 52 copy",
				new TerminalSelectionAnchor(200, 160, 4)));
		fixture.Host.SelectedTextBlocker.SetResult("stale terminal selection");
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
		fixture.Controller.SelectionActionsAnchor.ShouldBe(
			new SelectionActionAnchor(SelectionActionSourceKind.Terminal, 200, 160, true));
	}

	[Test]
	public async Task Osc52CopyWithoutAnchorOpensSelectionActionsWithUnavailableTerminalAnchor()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		fixture.Host.RaiseCopyRequested(new TerminalCopyRequest("session-1", "copied by claude", null));
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.SelectionActionsAnchor.ShouldBe(
			new SelectionActionAnchor(SelectionActionSourceKind.Terminal, 0, 0, false));
	}

	[Test]
	public async Task Native_copy_after_an_agent_mouse_release_opens_selection_actions_at_the_release()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		fixture.Host.RaiseAgentMouseReleased(
			new TerminalMouseReleased("session-1", new TerminalSelectionAnchor(120, 80, 3)));
		fixture.Clipboard.NextRead = Task.FromResult("copied by codex");
		fixture.Clipboard.ChangeSequence++;
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
		fixture.Controller.SelectionActionsAnchor.ShouldBe(
			new SelectionActionAnchor(SelectionActionSourceKind.Terminal, 120, 80, true));
		fixture.Clipboard.WrittenText.ShouldBeNull();
	}

	[Test]
	public async Task Agent_mouse_release_skips_native_copy_when_the_host_cannot_track_clipboard_changes()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Clipboard.SupportsChangeSequence = false;
		fixture.Clipboard.NextRead = Task.FromResult("unrelated clipboard text");

		fixture.Host.RaiseAgentMouseReleased(
			new TerminalMouseReleased("session-1", new TerminalSelectionAnchor(120, 80, 3)));
		fixture.Clipboard.ChangeSequence++;
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
	}

	[Test]
	public async Task Agent_mouse_release_without_a_clipboard_change_opens_nothing()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Clipboard.NextRead = Task.FromResult("older clipboard text");

		fixture.Host.RaiseAgentMouseReleased(
			new TerminalMouseReleased("session-1", new TerminalSelectionAnchor(120, 80, 3)));
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
	}

	[Test]
	public async Task Osc52_copy_after_an_agent_mouse_release_is_not_reported_twice()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);

		fixture.Host.RaiseAgentMouseReleased(
			new TerminalMouseReleased("session-1", new TerminalSelectionAnchor(120, 80, 3)));
		fixture.Host.RaiseCopyRequested(
			new TerminalCopyRequest("session-1", "copied by claude", new TerminalSelectionAnchor(200, 160, 4)));
		fixture.Clipboard.NextRead = Task.FromResult("copied by claude");
		fixture.Clipboard.ChangeSequence++;
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.SelectionActionsAnchor.ShouldBe(
			new SelectionActionAnchor(SelectionActionSourceKind.Terminal, 200, 160, true));
	}

	[Test]
	public async Task Native_copy_from_an_inactive_session_is_ignored()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[1],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);

		fixture.Host.RaiseAgentMouseReleased(
			new TerminalMouseReleased("session-1", new TerminalSelectionAnchor(120, 80, 3)));
		fixture.Clipboard.NextRead = Task.FromResult("copied by hidden codex");
		fixture.Clipboard.ChangeSequence++;
		await WaitForEventTasksAsync(fixture);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
	}

	[Test]
	public async Task NotesSelectionCompletionOpensActionsAtNotesAnchorAndEmptyTextClearsIt()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			TestContext.CurrentContext.CancellationToken);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var note = await fixture.ViewModel.ShowNotesTabAsync(
			workspace.Id,
			TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectNoteAsync(
			note,
			TestContext.CurrentContext.CancellationToken);
		SelectionActionAnchor anchor = new(SelectionActionSourceKind.Notes, 40, 60, true);

		fixture.Controller.CompleteNotesSelection("selected note", anchor);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeTrue();
		fixture.Controller.SelectionActionsAnchor.ShouldBe(anchor);

		fixture.Controller.CompleteNotesSelection(string.Empty, anchor);

		fixture.Controller.IsSelectionActionsOpen.ShouldBeFalse();
		fixture.Controller.SelectionActionsAnchor.ShouldBeNull();
	}

	[Test]
	public async Task OneSessionExitDoesNotStopAnotherController()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var first = fixture.ViewModel.Sessions[0];
		var second = fixture.ViewModel.Sessions[1];
		await fixture.Controller.SelectSessionAsync(second, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		var exited = WaitForSessionStatusAsync(second, SessionStatus.Exited);

		fixture.Backends[1].CompleteOutput();
		await exited;

		fixture.Controller.Runtimes.ShouldNotContainKey(second.Record.Id);
		fixture.Controller.Runtimes[first.Record.Id]
			.TryGetController(out var firstController).ShouldBeTrue();
		firstController.IsActive.ShouldBeTrue();
		second.Status.ShouldBe(SessionStatus.Exited.ToString());
	}

	[Test]
	public async Task TerminalExitFromWorkerProjectsStatusThroughInjectedUiDispatcher()
	{
		RecordingUiTaskDispatcher dispatcher = new();
		await using ControllerFixture fixture = new(uiTaskDispatcher: dispatcher);
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		var exited = WaitForSessionStatusAsync(session, SessionStatus.Exited);

		await Task.Run(fixture.Backends[0].CompleteOutput);

		await exited;
		dispatcher.InvokeCount.ShouldBeGreaterThan(0);
	}

	[Test]
	public async Task Successful_input_and_screen_snapshot_drive_the_status_engine()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		fixture.Controller.SetTerminalWindowFacts(visible: true, active: true, DateTimeOffset.UtcNow);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		session.Indicator.ShouldBe(TerminalTabIndicator.None);

		fixture.Host.RaiseInputReceived(session.Record.Id, "\r");
		await WaitForEventTasksAsync(fixture);
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		fixture.Backends[0].EmitOutput("Worked for 1s");
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);

		fixture.Host.RaiseScreenSnapshotReceived(session.Record.Id, "Worked for 1s");

		session.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public async Task Read_later_requires_ready_evidence_and_only_another_toggle_clears_it()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		await fixture.Controller.ToggleReadLaterAsync(session);
		session.IsMarkedForLater.ShouldBeFalse();
		fixture.Host.RaiseScreenSnapshotReceived(session.Record.Id, "Worked for 1s");
		await fixture.Controller.ToggleReadLaterAsync(session);
		session.IsMarkedForLater.ShouldBeTrue();
		await fixture.Controller.SelectSessionAsync(fixture.ViewModel.Sessions[1], startIfNeeded: true);
		await fixture.Controller.SelectSessionAsync(session, startIfNeeded: true);
		fixture.Host.RaiseInputReceived(session.Record.Id, "\r");
		await WaitForEventTasksAsync(fixture);
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		session.IsMarkedForLater.ShouldBeTrue();
		await fixture.Controller.ToggleReadLaterAsync(session);
		session.IsMarkedForLater.ShouldBeFalse();
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
	}

	[Test]
	public async Task Fresh_ready_screen_received_while_publishing_running_status_is_not_erased()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		var injected = false;
		fixture.ViewModel.TerminalTabStatuses.DiagnosticsChanged += (_, args) =>
		{
			if (!injected && args.Diagnostics.SessionId == "session-1"
				&& args.Diagnostics.LifecycleStatus == SessionStatus.Running)
			{
				injected = true;
				fixture.Host.RaiseScreenSnapshotReceived("session-1", "Worked for 1s");
			}
		};
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		injected.ShouldBeTrue();
		fixture.ViewModel.TerminalTabStatuses.TryGetScreenState("session-1", out var state).ShouldBeTrue();
		state.VerdictState.ShouldBe(TerminalScreenVerdictState.Done);
	}

	[Test]
	public async Task Ordinary_startup_restores_live_tabs_selection_and_unread_without_old_classifier_facts()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		fixture.Controller.WebPageHostFactory = new FakeWebPageHostFactory();
		fixture.Controller.SetTerminalWindowFacts(true, true, DateTimeOffset.UtcNow);
		SessionRestorationStore store = new(Path.Combine(fixture.Paths.SettingsDirectory, "session-state.json"));
		await store.SaveAsync(new(["session-1", "session-2"], ["web-1"], ["session-1"],
			new("project-1", "session-2"), false), CancellationToken.None);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Backends.Count.ShouldBe(2);
		fixture.ViewModel.SelectedSession?.Record.Id.ShouldBe("session-2");
		fixture.ViewModel.Sessions[0].Indicator.ShouldBe(TerminalTabIndicator.Unread);
		fixture.ViewModel.TerminalTabStatuses.TryGetScreenState("session-1", out var state).ShouldBeTrue();
		state.InputRequested.ShouldBeFalse();
		state.VerdictState.ShouldBeNull();
		fixture.Controller.GetWebPageHostForDiagnostics("web-1").ShouldNotBeNull();
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task Startup_resumes_retained_activity_in_background_and_marks_a_completed_job_unread(bool hasCheckpoint)
	{
		await using ControllerFixture fixture = new(seedCheckpoint: false);
		var token = TestContext.CurrentContext.CancellationToken;
		var rule = MonitorRule();
		await SaveMonitorRulesAsync(fixture, rule);
		await fixture.SnapshotStore.SaveAsync(Snapshot("web-1", unread: false, activity: true,
			ruleFingerprint: WebMonitorRuleCompiler.Compile(rule).Fingerprint), token);
		if (hasCheckpoint)
		{
			SessionRestorationStore store = new(fixture.Paths.SessionRestorationPath);
			await store.SaveAsync(new([], ["web-1"], [], new(null, null, IsDashboard: true), false), token);
		}
		FakeWebPageHostFactory factory = new()
		{
			ConfigureHost = host =>
			{
				host.RaiseNavigationEventsOnNavigate = true;
				host.EvaluationResults.Enqueue(Task.FromResult(
					Evaluation("https://example.test", activity: false, revision: "1")));
			}
		};
		fixture.Controller.WebPageHostFactory = factory;
		TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.MonitorCoordinator.StatusChanged += (_, change) =>
		{
			if (change.WebPageId == "web-1" && change.Status == WebMonitorStatus.Unread)
			{
				completion.TrySetResult();
			}
		};

		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), token);

		factory.Hosts.ShouldContainKey("web-1");
		await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
		fixture.Controller.IsDashboardVisible.ShouldBeTrue();
		factory.Hosts["web-1"].Calls.ShouldNotContain("focus");
		(await fixture.SnapshotStore.LoadAsync("web-1", token)).ShouldNotBeNull().Unread.ShouldBeTrue();
	}

	[Test]
	public async Task Ordinary_shutdown_keeps_the_live_set_before_processes_and_selection_are_stopped()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		await fixture.Controller.SelectSessionAsync(fixture.ViewModel.Sessions[1], startIfNeeded: true);
		fixture.Host.RaiseInputReceived("session-1", "\r");
		await WaitForEventTasksAsync(fixture);
		fixture.Host.RaiseScreenSnapshotReceived("session-1", "Worked for 1s");
		await fixture.Controller.ShutdownAsync();
		SessionRestorationStore store = new(Path.Combine(fixture.Paths.SettingsDirectory, "session-state.json"));
		var state = (await store.LoadAsync(CancellationToken.None)).ShouldNotBeNull();
		state.LiveTerminalIds.ShouldBe(["session-1", "session-2"]);
		state.UnreadTerminalIds.ShouldBe(["session-1"]);
		state.Selection?.ItemId.ShouldBe("session-2");
	}

	[Test]
	public async Task Ordinary_startup_keeps_a_selected_paused_root_terminal_paused()
	{
		var now = DateTimeOffset.UtcNow;
		SessionRecord root = new("paused", AgentKind.Codex, "Paused", Path.GetTempPath(), "codex", null, SessionStatus.Stopped, now, now);
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty,
			rootTabs: new RootTabsRecord(1, "paused", [root], [], ["paused"]));
		SessionRestorationStore store = new(fixture.Paths.SessionRestorationPath);
		await store.SaveAsync(new(["session-1"], [], [], new(null, "paused"), false), CancellationToken.None);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Backends.Count.ShouldBe(1);
		fixture.ViewModel.SelectedSession?.Record.Id.ShouldBe("paused");
		fixture.Controller.IsPausedItemVisible.ShouldBeTrue();
	}

	[Test]
	public async Task Malformed_startup_checkpoint_opens_dashboard_without_cold_start()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await File.WriteAllTextAsync(fixture.Paths.SessionRestorationPath, "{");
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.Backends.ShouldBeEmpty();
		fixture.Controller.IsDashboardVisible.ShouldBeTrue();
	}

	[Test]
	public async Task Startup_does_not_acknowledge_browser_unread_on_the_temporary_root_selection()
	{
		var now = DateTimeOffset.UtcNow;
		WebPageRecord root = new("root-web", "Root", "https://example.test/", "https://example.test/", now, now);
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty,
			rootTabs: new RootTabsRecord(1, "root-web", [], [root], []));
		await SaveMonitorRulesAsync(fixture, MonitorRule());
		await fixture.SnapshotStore.SaveAsync(Snapshot("root-web", unread: true), CancellationToken.None);
		SessionRestorationStore store = new(fixture.Paths.SessionRestorationPath);
		await store.SaveAsync(new(["session-1"], ["root-web"], [], new("project-1", "session-1"), false), CancellationToken.None);
		fixture.Controller.WebPageHostFactory = new FakeWebPageHostFactory();
		fixture.Controller.SetWebMonitorWindowFacts(true, true);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.ViewModel.SelectedSession?.Record.Id.ShouldBe("session-1");
		fixture.ViewModel.RootTabs.WebPages.Single().HasMonitorUnread.ShouldBeTrue();
		(await fixture.SnapshotStore.LoadAsync("root-web", CancellationToken.None)).ShouldNotBeNull().Unread.ShouldBeTrue();
	}

	[Test]
	public async Task Hidden_orchestrator_keeps_its_saved_bookmark_without_adding_an_attention_item()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		OrchestratorStore store = new(fixture.Paths.OrchestratorPath);
		await store.SaveAsync(OrchestratorRecord.CreateDefault() with
		{
			Enabled = true,
			LaunchCommand = "hermes",
			WorkingDirectory = fixture.Root,
			Credential = "test-orchestrator",
			IsMarkedForLater = true
		}, CancellationToken.None);
		SessionRestorationStore checkpoint = new(fixture.Paths.SessionRestorationPath);
		await checkpoint.SaveAsync(new(["session-1"], [], [], new("project-1", "session-1"), false), CancellationToken.None);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		fixture.ViewModel.OrchestratorSlot.Session.ShouldBeNull();
		fixture.ViewModel.OrchestratorSlot.IsRunning.ShouldBeFalse();
		(await store.LoadAsync(CancellationToken.None)).IsMarkedForLater.ShouldBeTrue();
		fixture.Backends.Count.ShouldBe(1);
	}

	[Test]
	public async Task Successful_enter_resets_the_browser_snapshot_baseline()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		var resetBeforeBackendWrite = false;
		fixture.Backends[0].InputWritten = input =>
		{
			if (input.Contains('\r', StringComparison.Ordinal))
			{
				resetBeforeBackendWrite = fixture.Host.SnapshotBaselineResetSessions.Contains(
					session.Record.Id,
					StringComparer.Ordinal);
			}
		};

		fixture.Host.RaiseInputReceived(session.Record.Id, "\r");
		await WaitForEventTasksAsync(fixture);

		resetBeforeBackendWrite.ShouldBeTrue();
		fixture.Host.SnapshotBaselineResetSessions.ShouldContain(session.Record.Id);
	}

	[Test]
	public async Task Atomic_window_fact_swap_does_not_acknowledge_unread_completion()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		fixture.Controller.SetTerminalWindowFacts(visible: false, active: true, DateTimeOffset.UtcNow);
		fixture.Host.RaiseInputReceived(session.Record.Id, "\r");
		await WaitForEventTasksAsync(fixture);
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		fixture.Host.RaiseScreenSnapshotReceived(session.Record.Id, "Worked for 1s");
		session.Indicator.ShouldBe(TerminalTabIndicator.Unread);

		fixture.Controller.SetTerminalWindowFacts(visible: true, active: false, DateTimeOffset.UtcNow);

		session.Indicator.ShouldBe(TerminalTabIndicator.Unread);
		fixture.Controller.SetTerminalWindowFacts(visible: true, active: true, DateTimeOffset.UtcNow);
		session.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public async Task Screen_snapshot_refreshes_window_facts_before_status_engine()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		fixture.Host.RaiseInputReceived(session.Record.Id, "\r");
		await WaitForEventTasksAsync(fixture);
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		var refreshed = false;
		fixture.Controller.RefreshWindowFacts = () =>
		{
			session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
			refreshed = true;
			fixture.Controller.SetTerminalWindowFacts(visible: true, active: true, DateTimeOffset.UtcNow);
		};

		fixture.Host.RaiseScreenSnapshotReceived(session.Record.Id, "Worked for 1s");

		refreshed.ShouldBeTrue();
		session.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public async Task Dispose_unsubscribes_screen_snapshots()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		var refreshCount = 0;
		fixture.Controller.RefreshWindowFacts = () => refreshCount++;

		await fixture.Controller.DisposeAsync();
		fixture.Host.RaiseScreenSnapshotReceived("session-1", "Worked for 1s");

		refreshCount.ShouldBe(0);
	}

	[Test]
	public async Task Display_filtered_control_only_output_does_not_start_activity()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];

		fixture.Backends[0].EmitOutput("\u001bc");
		await fixture.Backends[0].FirstOutputProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));

		session.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public async Task Resume_start_is_busy_while_normal_start_is_idle()
	{
		await using ControllerFixture resumeFixture = new(firstResumeCommand: "codex resume abc12345");
		await resumeFixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		resumeFixture.ViewModel.Sessions[0].Indicator.ShouldBe(TerminalTabIndicator.Busy);

		await using ControllerFixture normalFixture = new(firstResumeCommand: string.Empty);
		await normalFixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		normalFixture.ViewModel.Sessions[0].Indicator.ShouldBe(TerminalTabIndicator.None);

		await using ControllerFixture templateOnlyFixture = new(firstResumeCommand: "codex resume");
		await templateOnlyFixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		templateOnlyFixture.ViewModel.Sessions[0].Indicator.ShouldBe(TerminalTabIndicator.None);
		templateOnlyFixture.Backends[0].LastStartOptions.ShouldNotBeNull()
			.CommandLine.ShouldStartWith("codex resume");
	}

	[Test]
	public async Task Output_from_replaced_controller_is_ignored_by_status_engine()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		var replacedBackend = fixture.Backends[0];

		await fixture.Controller.RestartSessionAsync(
			session,
			preferResumeCommand: false,
			TestContext.CurrentContext.CancellationToken);
		session.Indicator.ShouldBe(TerminalTabIndicator.None);

		replacedBackend.EmitOutput("late output from detached controller");

		session.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public async Task ResumingWorkspaceEagerlyStartsEverySessionBackendNotJustTheActiveOne()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var first = fixture.ViewModel.Sessions[0];
		var second = fixture.ViewModel.Sessions[1];

		await fixture.Controller.PauseWorkspaceAsync(workspace, TestContext.CurrentContext.CancellationToken);
		fixture.ViewModel.Workspaces.ShouldBeEmpty();
		var backendsBeforeResume = fixture.Backends.Count;

		await fixture.Controller.ResumeWorkspaceAsync(workspace, TestContext.CurrentContext.CancellationToken);

		var resumedWorkspace = fixture.ViewModel.Workspaces.Single();
		fixture.Controller.Runtimes[first.Record.Id]
			.TryGetController(out var firstController).ShouldBeTrue();
		firstController.IsActive.ShouldBeTrue();
		fixture.Controller.Runtimes[second.Record.Id]
			.TryGetController(out var secondController).ShouldBeTrue();
		secondController.IsActive.ShouldBeTrue();
		(fixture.Backends.Count > backendsBeforeResume + 1).ShouldBeTrue(
			"Both sessions should start new backends on resume.");

		// Only the previously-active session becomes visible/selected.
		(fixture.ViewModel.SelectedSession?.Record.Id).ShouldBe(first.Record.Id);
		fixture.Host.ShownSessions.ShouldNotContain(second.Record.Id);
		resumedWorkspace.ShouldNotBeNull();
	}

	[Test]
	public async Task Pausing_a_project_keeps_the_item_selected_before_capture_as_its_active_item()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		fixture.Controller.HasActiveTerminalProcess(fixture.ViewModel.Sessions[0]).ShouldBeTrue();
		await fixture.Controller.SelectWebPageAsync(fixture.ViewModel.WebPages.Single(), TestContext.CurrentContext.CancellationToken);

		await fixture.Controller.PauseWorkspaceAsync(workspace, TestContext.CurrentContext.CancellationToken);

		var stored = (await fixture.Store.LoadAsync(CancellationToken.None)).Projects.Single();
		stored.ActiveItemId.ShouldBe("web-1");
	}

	[Test]
	public async Task Pausing_a_project_from_outside_it_keeps_its_stored_active_item()
	{
		await using ControllerFixture fixture = new(
			firstResumeCommand: string.Empty,
			activeItemId: "web-1",
			rootTabs: RootTabsWithLiveCodex(resumeCommand: "codex resume abc12345"));
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.Sessions[0],
			startIfNeeded: true,
			cancellationToken: TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectWebPageAsync(fixture.ViewModel.WebPages.Single(), TestContext.CurrentContext.CancellationToken);
		await fixture.Controller.SelectSessionAsync(
			fixture.ViewModel.RootTabs.Sessions.Single(),
			startIfNeeded: false,
			cancellationToken: TestContext.CurrentContext.CancellationToken);

		await fixture.Controller.PauseWorkspaceAsync(workspace, TestContext.CurrentContext.CancellationToken);

		var stored = (await fixture.Store.LoadAsync(CancellationToken.None)).Projects.Single();
		stored.ActiveItemId.ShouldBe("web-1");
	}

	[Test]
	public async Task PausingWorkspaceCapturesConcreteResumeIdBeforeStoppingCodex()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: "codex resume");
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var workspace = fixture.ViewModel.Workspaces.Single();
		var codex = fixture.ViewModel.Sessions[0];
		fixture.Backends[0].InputWritten = input =>
		{
			if (input == "/exit")
			{
				fixture.Backends[0].EmitOutput("To continue, run codex resume 019f6050-35a4-7951-9748-47239487c08d\r\n");
			}
		};

		await fixture.Controller.PauseWorkspaceAsync(workspace, TestContext.CurrentContext.CancellationToken);

		codex.Record.ResumeCommand.ShouldBe("codex resume 019f6050-35a4-7951-9748-47239487c08d");
		fixture.Backends[0].Inputs.ShouldContain("/exit");
	}

	[Test]
	public async Task ShutdownCapturesAnAlreadyExitedAgyWithoutSendingAnotherExit()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: "agy --continue", firstKind: AgentKind.Agy);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var backend = fixture.Backends[0];
		backend.EmitOutput("agy --conversation=f94ff02a-d8c8-458b-9360-9a8f5d886161\r\n");
		await backend.FirstOutputProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));
		backend.HasChildExited = true;
		await fixture.Controller.ShutdownAsync();
		backend.Inputs.ShouldBeEmpty();
		fixture.ViewModel.Sessions[0].Record.ResumeCommand.ShouldNotBeNull().ShouldContain("f94ff02a-d8c8-458b-9360-9a8f5d886161");
	}

	[Test]
	public async Task ShutdownDoesNotWaitForAnAgyResumeLineAfterTheChildExitedWithAnOpenPipe()
	{
		const string old = "agy --conversation 019f6050-35a4-7951-9748-47239487c08d";
		ManualTimeProvider time = new();
		await using ControllerFixture fixture = new(firstResumeCommand: old, firstKind: AgentKind.Agy, timeProvider: time);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var backend = fixture.Backends[0];
		var session = fixture.ViewModel.Sessions[0];
		fixture.Host.RaiseScreenSnapshotReceived(session.Record.Id,
			"──────────────────────────────\n>\n──────────────────────────────\n? for shortcuts", stable: true);
		await fixture.Controller.GetEventTasks().WaitForIdleAsync();
		backend.InputWritten = input => backend.HasChildExited = input == "\r";
		var enter = time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(75));
		var drain = time.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(300));
		var shutdown = fixture.Controller.ShutdownAsync();
		await enter.WaitAsync(TimeSpan.FromSeconds(5));
		time.Advance(TimeSpan.FromMilliseconds(75));
		await drain.WaitAsync(TimeSpan.FromSeconds(5));
		time.Advance(TimeSpan.FromMilliseconds(300));
		await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
		backend.StopStarted.Task.IsCompleted.ShouldBeTrue();
		session.Record.ResumeCommand.ShouldBe(old);
	}

	[Test]
	public async Task ShutdownCapturesTheCurrentAgyConversationAfterSwitchingInTheTerminal()
	{
		const string old = "agy-personal --mode plan --conversation=019f6050-35a4-7951-9748-47239487c08d";
		await using ControllerFixture fixture = new(firstResumeCommand: old, firstKind: AgentKind.Agy);
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var backend = fixture.Backends[0];
		backend.EmitOutput("agy --conversation=019f6050-35a4-7951-9748-47239487c08d\r\n");
		await backend.FirstOutputProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));
		fixture.Host.RaiseScreenSnapshotReceived(fixture.ViewModel.Sessions[0].Record.Id,
			"──────────────────────────────\n>\n──────────────────────────────\n? for shortcuts", stable: true);
		await fixture.Controller.GetEventTasks().WaitForIdleAsync();
		backend.ExitResponse = "Resume with -c (or command below):\r\nagy --conversation=f94ff02a-d8c8-458b-9360-9a8f5d886161\r\n";

		await fixture.Controller.ShutdownAsync();

		backend.Inputs.ShouldContain("/exit");
		fixture.ViewModel.Sessions[0].Record.ResumeCommand.ShouldBe(
			"agy-personal --mode plan --conversation f94ff02a-d8c8-458b-9360-9a8f5d886161");
	}

	[Test]
	public async Task ShutdownCapturesExtractedResumeCommandWhenSavedCommandIsEmpty()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: string.Empty);
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			CancellationToken.None);

		await fixture.Controller.ShutdownAsync();

		fixture.ViewModel.Sessions[0].Record.ResumeCommand.ShouldBe(
			"codex resume 019f6050-35a4-7951-9748-47239487c08d");
		fixture.Backends[0].Inputs.ShouldContain("/exit");
	}

	[Test]
	public async Task ShutdownUsesOneDeadlineForAllResumeCaptureAttemptsAndStillStopsSessions()
	{
		ManualTimeProvider time = new(
			new DateTimeOffset(2026, 7, 28, 12, 0, 0, TimeSpan.Zero));
		await using ControllerFixture fixture = new(
			resumeCaptureSessionCount: 3,
			timeProvider: time);
		await fixture.Controller.InitializeAsync(
			new Uri("file:///terminal.html"),
			CancellationToken.None);
		foreach (var session in fixture.ViewModel.Sessions.Skip(1))
		{
			await fixture.Controller.SelectSessionAsync(
				session,
				startIfNeeded: true,
				cancellationToken: TestContext.CurrentContext.CancellationToken);
		}

		List<string> statuses = [];
		fixture.Controller.StatusMessage += (_, message) => statuses.Add(message);
		var deadlineCreated =
			time.WaitForTimerCreatedAsync(TimeSpan.FromSeconds(20));

		var shutdown = fixture.Controller.ShutdownAsync();
		await deadlineCreated.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);
		fixture.Backends.Count.ShouldBe(3);
		fixture.Backends.ShouldAllBe(backend => backend.Inputs.Contains("/exit"));

		time.Advance(TimeSpan.FromSeconds(20));
		await shutdown.WaitAsync(
			TimeSpan.FromSeconds(5),
			TestContext.CurrentContext.CancellationToken);

		fixture.Backends.ShouldAllBe(backend => backend.StopStarted.Task.IsCompleted);
		foreach (var session in fixture.ViewModel.Sessions)
		{
			statuses.ShouldContain($"Resume capture timed out: {session.Record.Id}");
		}
	}

	[Test]
	public async Task ShutdownShowsTheAgentSessionWhoseResumeIdIsBeingCaptured()
	{
		await using ControllerFixture fixture = new(firstResumeCommand: "codex resume");
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var codex = fixture.ViewModel.Sessions[0];
		var pwsh = fixture.ViewModel.Sessions[1];
		await fixture.Controller.SelectSessionAsync(pwsh, startIfNeeded: true, cancellationToken: TestContext.CurrentContext.CancellationToken);
		SessionViewModel? selectedWhenCaptureWasReported = null;
		fixture.Controller.StatusMessage += (_, message) =>
		{
			if (message.StartsWith("Capturing resume session id:", StringComparison.Ordinal))
			{
				selectedWhenCaptureWasReported = fixture.ViewModel.SelectedSession;
			}
		};
		fixture.Backends[0].InputWritten = input =>
		{
			if (input == "/exit")
			{
				fixture.Backends[0].EmitOutput("To continue, run codex resume 019f6050-35a4-7951-9748-47239487c08d\r\n");
			}
		};

		await fixture.Controller.ShutdownAsync();

		fixture.Host.ShownSessions.Last().ShouldBe(codex.Record.Id);
		selectedWhenCaptureWasReported.ShouldBeSameAs(codex);
	}

	[Test]
	public async Task RestartSessionFreshClearsResumeIdAndStartsLaunchCommand()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];

		await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: false, TestContext.CurrentContext.CancellationToken);

		// The agent kind contributes its agent-control arguments after the launch command, so
		// this assertion covers the command itself.
		(fixture.Backends[^1].LastStartOptions?.CommandLine).ShouldStartWith("codex");
		session.Record.ResumeCommand.ShouldBe("codex resume");
		fixture.Host.DisposedSessions.ShouldContain(session.Record.Id);
		fixture.Backends.Count.ShouldBe(2);
	}

	[Test]
	public async Task Any_saved_session_of_a_supported_kind_receives_the_launch_arguments()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];
		session.Record.Kind.ShouldBe(AgentKind.Codex);

		await fixture.Controller.RestartSessionAsync(
			session,
			preferResumeCommand: false,
			TestContext.CurrentContext.CancellationToken);

		var started = fixture.Backends[^1].LastStartOptions.ShouldNotBeNull();
		started.CommandLine.ShouldContain("mcp_servers.pact.url=");
		started.EnvironmentVariables.ShouldNotBeNull()
			.ShouldContainKey("PACT_AGENT_CONTROL_TOKEN");
	}

	[Test]
	public async Task RestartSessionCurrentPreservesAndStartsSavedResumeCommand()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var session = fixture.ViewModel.Sessions[0];

		await fixture.Controller.RestartSessionAsync(session, preferResumeCommand: true, TestContext.CurrentContext.CancellationToken);

		(fixture.Backends[^1].LastStartOptions?.CommandLine).ShouldStartWith("codex resume abc12345");
		session.Record.ResumeCommand.ShouldBe("codex resume abc12345");
		fixture.Host.DisposedSessions.ShouldContain(session.Record.Id);
		fixture.Backends.Count.ShouldBe(2);
	}

	[Test]
	public async Task ClosingSelectedSessionOpensOverviewWithoutShowingReplacementHost()
	{
		await using ControllerFixture fixture = new();
		await fixture.Controller.InitializeAsync(new Uri("file:///terminal.html"), CancellationToken.None);
		var first = fixture.ViewModel.Sessions[0];
		var second = fixture.ViewModel.Sessions[1];
		fixture.Host.ShownSessions.Clear();

		await fixture.Controller.CloseSessionAsync(first, TestContext.CurrentContext.CancellationToken);

		fixture.ViewModel.SelectedSession.ShouldBeNull();
		fixture.Controller.CurrentProjectScreen.ShouldNotBeNull().SelectedTab.ShouldBe(ProjectScreenTab.Overview);
		fixture.Host.ShownSessions.ShouldNotContain(second.Record.Id);
	}

	private static async Task SaveMonitorRulesAsync(
		ControllerFixture fixture,
		params WebMonitorRule[] rules)
	{
		var json = JsonSerializer.Serialize(rules, SettingsFileStore.JsonOptions);
		await fixture.SettingsFileStore.SaveAsync(
			"web-monitor-rules.json",
			json,
			TestContext.CurrentContext.CancellationToken);
	}

	private static WebMonitorRule MonitorRule() =>
		new(
			"rule-1",
			"Example",
			Enabled: true,
			"^https://example\\.test(?:/|$)",
			PollIntervalSeconds: WebMonitorRuleCompiler.MinimumPollIntervalSeconds,
			Activity: new WebMonitorExtractor(
				".busy",
				WebMonitorValueSource.Exists,
				AttributeName: null,
				MatchPattern: null,
				CaptureGroup: null),
			Revision: new WebMonitorExtractor(
				".revision",
				WebMonitorValueSource.Text,
				AttributeName: null,
				MatchPattern: null,
				CaptureGroup: null));

	private static WebMonitorEvaluation Evaluation(
		string url,
		bool? activity,
		string? revision) =>
		new(
			new Uri(url),
			new WebMonitorObservation(activity, revision));

	private static WebMonitorSnapshot Snapshot(
		string webPageId,
		bool unread,
		bool? activity = false,
		string ruleFingerprint = "retained-fingerprint") =>
		new(
			webPageId,
			webPageId == "web-paused"
				? "https://paused.example.test/"
				: "https://example.test/",
			"rule-1",
			ruleFingerprint,
			activity,
			Revision: "1",
			unread,
			DateTimeOffset.UtcNow);

	private sealed class ControllerFixture : IAsyncDisposable
	{
		private readonly TemporaryDirectory _temporaryDirectory = TemporaryDirectory.Create();
		private readonly ShellControllerTestBuilder _builder;

		public ControllerFixture(
			string firstResumeCommand = "codex resume abc12345",
			string? activeItemId = null,
			bool includePausedWorkspace = false,
			bool withSessions = true,
			bool withSecondWebPage = false,
			TimeProvider? timeProvider = null,
			IWebMonitorSnapshotReader? snapshotReader = null,
			IUiTaskDispatcher? uiTaskDispatcher = null,
			int resumeCaptureSessionCount = 0,
			RootTabsRecord? rootTabs = null,
			bool withSecondSession = true,
			IProjectNotesStore? notesStore = null,
			string projectId = "project-1",
			IProcessTreeSnapshotReader? processTreeSnapshotReader = null,
			int? terminalProcessId = null,
			IWebProcessMetricsSnapshotReader? webProcessMetricsSnapshotReader = null,
			bool gitRepository = false,
			bool secondGitProject = false,
			IProjectMarkdownFileStore? markdownStore = null,
			bool seedCheckpoint = true,
			AgentKind firstKind = AgentKind.Codex,
			bool withBoard = false)
		{
			if (gitRepository)
			{
				Directory.CreateDirectory(Path.Combine(Root, ".git"));
			}

			var now = DateTimeOffset.UtcNow;
			SessionRecord first = new(
				"session-1",
				firstKind,
				"First",
				Path.GetTempPath(),
				"codex",
				firstResumeCommand,
				SessionStatus.Stopped,
				now,
				now);
			var second = Session("session-2", "Second", now);
			var sessions = resumeCaptureSessionCount > 0
				? Enumerable.Range(1, resumeCaptureSessionCount)
					.Select(index =>
					{
						var claude = index == 2;
						return new SessionRecord(
							$"session-{index}",
							claude ? AgentKind.Claude : AgentKind.Codex,
							$"Agent {index}",
							Path.GetTempPath(),
							claude ? "claude" : "codex",
							claude ? "claude --resume" : "codex resume",
							SessionStatus.Stopped,
							now,
							now);
					})
					.ToArray()
				: withSecondSession ? [first, second] : [first];
			WebPageRecord[] webPages = withSecondWebPage
				?
				[
					new WebPageRecord(
						"web-1",
						"Docs",
						"https://example.test",
						"https://example.test",
						now,
						now),
					new WebPageRecord(
						"web-2",
						"Builds",
						"https://example.test/builds",
						"https://example.test/builds",
						now,
						now)
				]
				:
				[
					new WebPageRecord(
						"web-1",
						"Docs",
						"https://example.test",
						"https://example.test",
						now,
						now)
				];
			ProjectRecord project = new(projectId, "Project", Root, now, now, null)
			{
				ActiveItemId = activeItemId ?? (withSessions ? first.Id : webPages[0].Id),
				Sessions = withSessions ? sessions : [],
				WebPages = webPages
			};
			ProjectRecord[] projects = includePausedWorkspace
				?
				[
					project,
					new ProjectRecord(
						"project-paused",
						"Paused",
						Root + "-paused",
						now,
						now,
						null)
					{
						Status = WorkspaceStatus.Paused,
						ActiveItemId = "web-paused",
						WebPages =
						[
							new WebPageRecord(
								"web-paused",
								"Paused docs",
								"https://paused.example.test",
								"https://paused.example.test",
								now,
								now)
						]
					}
				]
				: [project];
			if (secondGitProject)
			{
				Directory.CreateDirectory(Path.Combine(SecondRoot, ".git"));
				projects =
				[
					.. projects,
					new ProjectRecord("project-2", "Second", SecondRoot, now, now, null)
					{
						ActiveItemId = "web-second",
						WebPages =
						[
							new WebPageRecord(
								"web-second",
								"Second docs",
								"https://second.example.test",
								"https://second.example.test",
								now,
								now)
						]
					}
				];
			}

			Store = new InMemoryProjectStore(new ProjectsDocument(1, projects));
			Statuses = new TerminalTabStatusCoordinator(action => action());
			RootStore = new InMemoryRootTabsStore(rootTabs ?? RootTabsRecord.CreateDefault());
			ViewModel = new MainWindowViewModel(
				Store,
				notesStore ?? new EmptyNotesStore(),
				markdownStore ?? new ProjectMarkdownFileStore(),
				Statuses,
				RootStore,
				withBoard ? new ProjectBoardStore(new(Root), TimeProvider.System) : null);
			Host = new FakeTerminalWebViewHost();
			Host.KindOf = id => ViewModel.FindSession(id)?.Record.Kind;
			AppPaths paths = new(Root);
			DataRootHousekeeping.Prepare(paths);
			Paths = paths;
			// Runtime/controller tests begin with a genuinely restorable active tab.
			// First-run behavior has its own seedCheckpoint:false test.
			if (seedCheckpoint)
			{
				var selectedId = rootTabs?.ActiveItemId ?? project.ActiveItemId;
				var isRoot = rootTabs?.ActiveItemId is not null;
				var terminal = (isRoot ? rootTabs!.Sessions : project.Sessions).FirstOrDefault(s => s.Id == selectedId);
				var paused = isRoot && rootTabs!.PausedItemIds.Contains(selectedId!);
				Pact.Core.Updates.SessionRestorationState initial = new(
					terminal is not null && !paused ? [terminal.Id] : [], [], [],
					selectedId is null ? null : new(isRoot ? null : project.Id, selectedId), false);
				new SessionRestorationStore(paths.SessionRestorationPath).SaveAsync(initial, CancellationToken.None).GetAwaiter().GetResult();
			}
			SettingsFileStore = new SettingsFileStore(paths);
			RecentDirectoryStore = new RecentDirectoryStore(paths.RecentDirectoriesPath);
			SnapshotStore = new WebMonitorSnapshotStore(paths);
			MonitorCoordinator = new WebMonitorCoordinator(
				SnapshotStore,
				timeProvider ?? TimeProvider.System,
				action => action());
			_builder = new ShellControllerTestBuilder(
				ViewModel,
				SettingsFileStore,
				paths,
				Host,
				() =>
				{
					FakeTerminalBackend backend = new()
					{
						ProcessId = terminalProcessId,
						ExitResponse = string.IsNullOrEmpty(firstResumeCommand)
							? "To continue, run codex resume 019f6050-35a4-7951-9748-47239487c08d\r\n"
							: null
					};
					Backends.Add(backend);
					return backend;
				});
			_builder
				.WithSnapshotReader(snapshotReader ?? new WebMonitorSnapshotReader(SnapshotStore))
				.WithRecentDirectoryStore(RecentDirectoryStore)
				.WithWebMonitorCoordinator(MonitorCoordinator)
				.WithUiTaskDispatcher(uiTaskDispatcher ?? new ImmediateUiTaskDispatcher())
				.WithClipboard(Clipboard)
				.WithTimeProvider(timeProvider ?? TimeProvider.System);
			if (processTreeSnapshotReader is not null)
			{
				_builder.WithProcessTreeSnapshotReader(processTreeSnapshotReader);
			}
			if (webProcessMetricsSnapshotReader is not null)
			{
				_builder.WithWebProcessMetricsSnapshotReader(webProcessMetricsSnapshotReader);
			}
			Controller = _builder.Build();
			Controller.WorkingTreeReader = Reader;
		}

		public CountingWorkingTreeReader Reader { get; } = new();

		public InMemoryProjectStore Store { get; }
		public InMemoryRootTabsStore RootStore { get; }
		public string Root => _temporaryDirectory.Path;
		public string SecondRoot => Path.Combine(_temporaryDirectory.Path, "second");
		public RecentDirectoryStore RecentDirectoryStore { get; }
		public AppPaths Paths { get; }
		public SettingsFileStore SettingsFileStore { get; }
		public WebMonitorSnapshotStore SnapshotStore { get; }
		public WebMonitorCoordinator MonitorCoordinator { get; }
		public MainWindowViewModel ViewModel { get; }
		public TerminalTabStatusCoordinator Statuses { get; }
		public FakeTerminalWebViewHost Host { get; }
		public FakeClipboardService Clipboard { get; } = new();
		public List<FakeTerminalBackend> Backends { get; } = [];
		public AvaloniaMainShellController Controller { get; }

		public async ValueTask DisposeAsync()
		{
			await Controller.DisposeAsync();
			await _builder.DisposeAsync();
			await MonitorCoordinator.DisposeAsync();
			await _temporaryDirectory.DisposeAsync();
		}

		private static SessionRecord Session(string id, string title, DateTimeOffset now) =>
			new(id, AgentKind.Pwsh, title, Path.GetTempPath(), "pwsh", null, SessionStatus.Stopped, now, now);
	}

	private sealed class CountingWorkingTreeReader : IGitWorkingTreeReader, IGitCommitReader, IGitComparisonReader, IGitReviewReader
	{
		public async Task<GitReviewChanges> ReadReviewChangesAsync(string root, GitReviewScope scope, string? targetBranch, CancellationToken cancellationToken)
		{
			var working = await ReadChangesAsync(root, cancellationToken);
			return new GitReviewChanges(scope, "main", "origin/main", new GitLocalChanges("base", working!.HeadCommit, working.Files, 0, 0), 0, 0, false, null);
		}
		public Task<GitLocalChanges> ReadLocalChangesAsync(string root, string? baseCommit, CancellationToken cancellationToken) => Task.FromResult(new GitLocalChanges(baseCommit, "head", [], 0, 0));
		public Task<FileDiff> ReadLocalDiffAsync(string root, GitFileEntry entry, string? baseCommit, CancellationToken cancellationToken) => ReadDiffAsync(root, entry, baseCommit, cancellationToken);
		public Task<IReadOnlyList<string>> ReadBranchesAsync(string root, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(["main"]);
		public Task<IReadOnlyList<GitCommitInfo>> ReadScopeCommitsAsync(string root, string? baseCommit, string headCommit, int skip, int count, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<GitCommitInfo>>([_head]);
		private readonly GitCommitInfo _head = new(new string('b', 40), [new string('a', 40)], "author", DateTimeOffset.MinValue, "head");
		public Task<GitRevisionChanges> ReadComparisonChangesAsync(string root, string? baseCommit, string targetCommit, CancellationToken cancellationToken) => Task.FromResult(new GitRevisionChanges(baseCommit, targetCommit, [], 0, 0));
		public Task<FileDiff> ReadComparisonDiffAsync(string root, GitFileEntry entry, string? baseCommit, string targetCommit, CancellationToken cancellationToken) => Task.FromResult(new FileDiff(null, []));
		public Task<IReadOnlyList<GitCommitInfo>> ReadCommitsAsync(string root, int skip, int count, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<GitCommitInfo>>([_head]);
		public Task<GitCommitInfo?> ResolveCommitAsync(string root, string revision, CancellationToken cancellationToken) => Task.FromResult<GitCommitInfo?>(revision == "head" ? _head with { Id = "head" } : _head);
		public Task<CommitChanges> ReadCommitChangesAsync(string root, GitCommitInfo commit, CancellationToken cancellationToken) => Task.FromResult(new CommitChanges(commit, [], 0, 0));
		public Task<FileDiff> ReadCommitDiffAsync(string root, GitFileEntry entry, GitCommitInfo commit, CancellationToken cancellationToken) => Task.FromResult(new FileDiff(null, []));
		public Task<string?> ReadCommitTextAsync(string root, string path, string commitId, CancellationToken cancellationToken) => Task.FromResult<string?>("x\n");
		public Task<int?> ReadChangedFileCountAsync(string root, CancellationToken cancellationToken) => Task.FromResult<int?>(0);
		public Task<string?> ReadWorkingTextAsync(string root, string path, CancellationToken cancellationToken) =>
			Task.FromResult<string?>(null);

		private int _changeReads;

		public int ChangeReads => Volatile.Read(ref _changeReads);

		public Task<WorkingTreeChanges?> ReadChangesAsync(string root, CancellationToken cancellationToken)
		{
			Interlocked.Increment(ref _changeReads);
			return Task.FromResult<WorkingTreeChanges?>(new WorkingTreeChanges("head", "main", [], 0, 0));
		}

		public Task<FileDiff> ReadDiffAsync(
			string root,
			GitFileEntry entry,
			string? headCommit,
			CancellationToken cancellationToken) =>
			Task.FromResult(new FileDiff(null, []));
	}

	private static Task WaitForEventTasksAsync(ControllerFixture fixture) =>
		fixture.Controller.GetEventTasks()
			.WaitForIdleAsync()
			.WaitAsync(TimeSpan.FromSeconds(5));

	private static async Task WaitForDetailRowAsync(
		AvaloniaMainShellController controller,
		string label)
	{
		var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
		while (DateTimeOffset.UtcNow < deadline)
		{
			if (controller.SelectedTabDetails?.Rows.Any(row => row.Label == label) == true)
			{
				return;
			}

			await Task.Yield();
		}

		throw new TimeoutException($"Detail row '{label}' was not published.");
	}

	private static WebProcessMetricsSnapshot WebMetricsSnapshot(
		DateTimeOffset sampledAt,
		double pageCpuSeconds) =>
		new(
			new ProcessSetSnapshot(
				2,
				2 * 1024 * 1024,
				new Dictionary<int, TimeSpan> { [20] = TimeSpan.FromSeconds(pageCpuSeconds) },
				sampledAt),
			new ProcessSetSnapshot(
				4,
				8 * 1024 * 1024,
				new Dictionary<int, TimeSpan> { [100] = TimeSpan.FromSeconds(2) },
				sampledAt));

	private sealed class FakeWebProcessMetricsReader(
		params WebProcessMetricsSnapshot[] snapshots) : IWebProcessMetricsSnapshotReader
	{
		private readonly Queue<WebProcessMetricsSnapshot> _snapshots = new(snapshots);
		private readonly TaskCompletionSource _read =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _readCount;

		internal List<string> PageIds { get; } = [];

		public Task<WebProcessMetricsSnapshot> ReadAsync(
			string pageId,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			PageIds.Add(pageId);
			Interlocked.Increment(ref _readCount);
			_read.TrySetResult();
			return Task.FromResult(_snapshots.Dequeue());
		}

		internal Task WaitForReadAsync() => _read.Task;

		internal async Task WaitForReadCountAsync(int expected)
		{
			var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
			while (DateTimeOffset.UtcNow < deadline)
			{
				if (Volatile.Read(ref _readCount) >= expected)
				{
					return;
				}

				await Task.Yield();
			}

			throw new TimeoutException($"Expected {expected} web metrics reads.");
		}
	}

	private static async Task WaitForSessionStatusAsync(
		SessionViewModel session,
		SessionStatus expected)
	{
		var expectedText = expected.ToString();
		if (session.Status == expectedText)
		{
			return;
		}

		TaskCompletionSource reached =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
		{
			if (args.PropertyName == nameof(SessionViewModel.Status)
				&& session.Status == expectedText)
			{
				reached.TrySetResult();
			}
		}

		session.PropertyChanged += OnPropertyChanged;
		try
		{
			if (session.Status == expectedText)
			{
				return;
			}

			await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
		}
		finally
		{
			session.PropertyChanged -= OnPropertyChanged;
		}
	}

	private static async Task WaitForMonitorStatusAsync(
		WebPageViewModel page,
		WebMonitorStatus expected)
	{
		if (page.MonitorStatus == expected)
		{
			return;
		}

		TaskCompletionSource reached =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
		{
			if (args.PropertyName == nameof(WebPageViewModel.MonitorStatus)
				&& page.MonitorStatus == expected)
			{
				reached.TrySetResult();
			}
		}

		page.PropertyChanged += OnPropertyChanged;
		try
		{
			if (page.MonitorStatus == expected)
			{
				return;
			}

			await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
		}
		finally
		{
			page.PropertyChanged -= OnPropertyChanged;
		}
	}

	private sealed class RecordingUiTaskDispatcher : IUiTaskDispatcher
	{
		public int InvokeCount { get; private set; }

		public void Post(Action action) => action();

		public async Task InvokeAsync(Func<Task> operation)
		{
			InvokeCount++;
			await operation();
		}
	}

	private sealed class QueuedUiTaskDispatcher : IUiTaskDispatcher, IDisposable
	{
		private readonly ConcurrentQueue<Action> _actions = new();
		private readonly SemaphoreSlim _available = new(0);

		public void Post(Action action)
		{
			_actions.Enqueue(action);
			_available.Release();
		}

		public Task InvokeAsync(Func<Task> operation) => operation();

		public void Dispose() => _available.Dispose();

		internal async Task RunUntilAsync(Func<bool> condition)
		{
			using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
			while (!condition())
			{
				await _available.WaitAsync(timeout.Token);
				if (_actions.TryDequeue(out var action))
				{
					action();
				}
			}
		}
	}

	private sealed class FakeWebMonitorSnapshotReader : IWebMonitorSnapshotReader
	{
		public Exception? SweepFailure { get; init; }
		public Dictionary<string, Exception> LoadFailures { get; } =
			new(StringComparer.Ordinal);
		public Dictionary<string, WebMonitorSnapshot?> Snapshots { get; } =
			new(StringComparer.Ordinal);
		public List<string> LoadedWebPageIds { get; } = [];

		public Task SweepAsync(
			IReadOnlySet<string> existingWebPageIds,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return SweepFailure is null
				? Task.CompletedTask
				: Task.FromException(SweepFailure);
		}

		public Task<WebMonitorSnapshot?> LoadAsync(
			string webPageId,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			LoadedWebPageIds.Add(webPageId);
			return LoadFailures.TryGetValue(webPageId, out var failure)
				? Task.FromException<WebMonitorSnapshot?>(failure)
				: Task.FromResult(Snapshots.GetValueOrDefault(webPageId));
		}
	}

	private sealed class FakeClipboardService : IClipboardService
	{
		public IReadOnlyList<string> FilePaths { get; set; } = [];
		public Task<IReadOnlyList<string>> GetFilePathsAsync() => Task.FromResult(FilePaths);
		public Task<string> NextRead { get; set; } = Task.FromResult(string.Empty);
		public bool NextWriteResult { get; set; } = true;
		public string? WrittenText { get; private set; }
		public bool SupportsChangeSequence { get; set; } = true;
		public uint ChangeSequence { get; set; }
		public Task<string> GetTextAsync() => NextRead;
		public Task<bool> TrySetTextAsync(string text)
		{
			WrittenText = text;
			return Task.FromResult(NextWriteResult);
		}
	}

	private static TaskCompletionSource<string> CompletedSelection(string text)
	{
		TaskCompletionSource<string> source = new(TaskCreationOptions.RunContinuationsAsynchronously);
		source.SetResult(text);
		return source;
	}

	private sealed class InMemoryProjectStore(ProjectsDocument document) : IProjectStore
	{
		public Func<Task>? BeforeUpdateAsync { get; set; }
		private readonly Lock _resumeUrlSignalLock = new();
		private readonly List<(int MinimumCount, TaskCompletionSource Completion)> _resumeUrlWaiters = [];
		private ProjectsDocument _document = document;
		public int ResumeUrlUpdateCount { get; private set; }
		public Task<ProjectsDocument> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(_document);
		public Task SaveAsync(ProjectsDocument document, CancellationToken cancellationToken)
		{
			_document = document;
			return Task.CompletedTask;
		}
		public async Task<ProjectsDocument> UpdateAsync(Func<ProjectsDocument, ProjectsDocument> update, CancellationToken cancellationToken)
		{
			if (BeforeUpdateAsync is { } beforeUpdate)
			{
				await beforeUpdate();
			}
			var before = _document;
			_document = update(_document);
			var beforePages = before.Projects
				.SelectMany(project => project.WebPages)
				.ToDictionary(page => page.Id, StringComparer.Ordinal);
			ResumeUrlUpdateCount += _document.Projects
				.SelectMany(project => project.WebPages)
				.Count(page =>
					beforePages.TryGetValue(page.Id, out var previous)
					&& (page.LastActiveAt != previous.LastActiveAt
						|| !string.Equals(
							page.ResumeUrl,
							previous.ResumeUrl,
							StringComparison.Ordinal)));
			CompleteResumeUrlWaiters();
			return _document;
		}

		public Task WaitForResumeUrlUpdateCountAsync(int minimumCount)
		{
			lock (_resumeUrlSignalLock)
			{
				if (ResumeUrlUpdateCount >= minimumCount)
				{
					return Task.CompletedTask;
				}

				TaskCompletionSource completion =
					new(TaskCreationOptions.RunContinuationsAsynchronously);
				_resumeUrlWaiters.Add((minimumCount, completion));
				return completion.Task;
			}
		}

		private void CompleteResumeUrlWaiters()
		{
			List<TaskCompletionSource> completed = [];
			lock (_resumeUrlSignalLock)
			{
				for (var index = _resumeUrlWaiters.Count - 1; index >= 0; index--)
				{
					var (MinimumCount, Completion) = _resumeUrlWaiters[index];
					if (ResumeUrlUpdateCount >= MinimumCount)
					{
						completed.Add(Completion);
						_resumeUrlWaiters.RemoveAt(index);
					}
				}
			}

			foreach (var completion in completed)
			{
				completion.TrySetResult();
			}
		}
	}

	private sealed class InMemoryRootTabsStore(RootTabsRecord record) : IRootTabsStore
	{
		private RootTabsRecord _record = record;

		public Task<RootTabsRecord> LoadAsync(CancellationToken cancellationToken) =>
			Task.FromResult(_record);

		public Task SaveAsync(RootTabsRecord document, CancellationToken cancellationToken)
		{
			_record = document.Normalize();
			return Task.CompletedTask;
		}

		public Task<RootTabsRecord> UpdateAsync(
			Func<RootTabsRecord, RootTabsRecord> update,
			CancellationToken cancellationToken)
		{
			_record = update(_record).Normalize();
			return Task.FromResult(_record);
		}
	}

	private sealed class EmptyNotesStore : IProjectNotesStore
	{
		public Task<string> LoadAsync(string projectRootPath, CancellationToken cancellationToken) => Task.FromResult(string.Empty);
		public Task SaveAsync(string projectRootPath, string text, CancellationToken cancellationToken) => Task.CompletedTask;
		public Task AppendAsync(string projectRootPath, string text, CancellationToken cancellationToken) => Task.CompletedTask;
	}

	private sealed class BlockingNotesStore : IProjectNotesStore
	{
		// A notes append reaches the store as the appended document's flush, so the in-flight
		// point this fixture holds open is the save, not the store's own append.
		public TaskCompletionSource AppendStarted { get; } =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource? AppendBlocker { get; init; }

		public Task<string> LoadAsync(
			string projectRootPath,
			CancellationToken cancellationToken) =>
			Task.FromResult(string.Empty);

		public async Task SaveAsync(
			string projectRootPath,
			string text,
			CancellationToken cancellationToken)
		{
			AppendStarted.TrySetResult();
			if (AppendBlocker is not null)
			{
				await AppendBlocker.Task.WaitAsync(cancellationToken);
			}
		}

		public Task AppendAsync(
			string projectRootPath,
			string text,
			CancellationToken cancellationToken) =>
			Task.CompletedTask;
	}

	private sealed class FakeProcessTreeSnapshotReader(
		params ProcessTreeSnapshot[] snapshots) : IProcessTreeSnapshotReader
	{
		private readonly Queue<ProcessTreeSnapshot> _snapshots = new(snapshots);

		internal List<int> RootProcessIds { get; } = [];

		public ProcessTreeSnapshot Read(int rootProcessId)
		{
			RootProcessIds.Add(rootProcessId);
			return _snapshots.Dequeue();
		}
	}
}
