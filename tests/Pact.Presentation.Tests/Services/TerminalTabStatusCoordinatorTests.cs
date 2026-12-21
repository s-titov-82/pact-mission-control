using Pact.Core.Agents;
using Pact.Core.Sessions;
using Pact.Presentation.Services;
using Pact.Presentation.ViewModels;

namespace Pact.Presentation.Tests.Services;

public sealed class TerminalTabStatusCoordinatorTests
{
	private static readonly DateTimeOffset T0 = new(2026, 7, 18, 10, 0, 0, TimeSpan.Zero);

	[Test]
	public void Background_wait_keeps_delivery_busy_until_the_last_task_finishes()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession(kind: AgentKind.Agy);
		coordinator.RegisterSession(session);
		const string prompt = "────────────────────\n>\n────────────────────\n";
		const string panel = "● [16:11:34] dotnet build running\n────────────────────\n";
		coordinator.OnScreenSnapshot("session-1", prompt + panel, T0);
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		session.IsWaitingForBackground.ShouldBeTrue();
		coordinator.TryGetScreenState("session-1", out var waiting).ShouldBeTrue();
		waiting.IsBusy.ShouldBeTrue();
		coordinator.OnScreenSnapshot("session-1", prompt + panel + "esc to cancel", T0.AddSeconds(1));
		session.IsWaitingForBackground.ShouldBeFalse();
		session.StatusDescription.ShouldBeEmpty();
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		coordinator.OnScreenSnapshot("session-1", prompt + panel, T0.AddSeconds(2));
		session.IsWaitingForBackground.ShouldBeTrue();
		coordinator.TryGetScreenState("session-1", out var again).ShouldBeTrue();
		again.ActivityEpoch.ShouldBe(waiting.ActivityEpoch);
		session.BusySince.ShouldBe(T0);
		coordinator.OnScreenSnapshot("session-1", prompt, T0.AddSeconds(3));
		session.IsWaitingForBackground.ShouldBeFalse();
		session.Indicator.ShouldBe(TerminalTabIndicator.Unread);
	}

	[Test]
	public void Claude_wait_survives_scrollback_then_yields_to_foreground_work_and_completion()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession(kind: AgentKind.Claude);
		coordinator.RegisterSession(session);
		coordinator.OnScreenSnapshot("session-1", "✻ Cooked for 3s · 2 shells still running", T0);
		coordinator.OnScreenSnapshot("session-1", "Jump to bottom (ctrl+End)", T0.AddSeconds(1));
		session.IsWaitingForBackground.ShouldBeTrue();
		session.StatusDescription.ShouldBe("2 shells still running");
		coordinator.OnScreenSnapshot("session-1", TerminalScreenSnapshot.FromRows([
			new("✻ Running… (esc to interrupt)", false, []), new("────────────────────", false, []),
			new("❯ ", false, []), new("────────────────────", false, [])
		], 80, true), T0.AddSeconds(2));
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		session.IsWaitingForBackground.ShouldBeFalse();
		coordinator.OnScreenSnapshot("session-1", "✻ Worked for 5s", T0.AddSeconds(3));
		session.Indicator.ShouldBe(TerminalTabIndicator.Unread);
	}

	[Test]
	public void Claude_background_wait_ends_when_a_question_or_new_submission_arrives()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession(kind: AgentKind.Claude);
		coordinator.RegisterSession(session);
		const string work = "✻ Cooked for 3s · 2 shells still running";
		coordinator.OnScreenSnapshot("session-1", work, T0);
		session.IsWaitingForBackground.ShouldBeTrue();
		coordinator.OnScreenSnapshot("session-1", TerminalScreenSnapshot.FromRows([
			new(work, false, []), new("Allow this command?", false, []), new("❯ 1. Yes", false, []),
			new("  2. No", false, []), new("Press enter to confirm · esc to cancel", false, [])
		], 80, true), T0.AddSeconds(1));
		session.StatusDescription.ShouldBe("Awaiting selection");
		session.IsWaitingForBackground.ShouldBeFalse();
		session.Indicator.ShouldBe(TerminalTabIndicator.InputRequested);
		coordinator.OnScreenSnapshot("session-1", work, T0.AddSeconds(2));
		session.IsWaitingForBackground.ShouldBeTrue();
		coordinator.OnUserInput("session-1", "\r", T0.AddSeconds(3));
		session.IsWaitingForBackground.ShouldBeFalse();
		session.StatusDescription.ShouldBeEmpty();
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
	}

	[Test]
	public void Styled_composer_evidence_reaches_engine_without_finishing_activity()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession(kind: AgentKind.Codex);
		coordinator.RegisterSession(session);
		coordinator.OnUserInput("session-1", "run\r", T0);
		coordinator.OnScreenSnapshot("session-1", TerminalScreenSnapshot.FromRows([
			new("› hint", false, [new(2, 4)]), new("GPT-6.1-Sol medium · main · Context 30% used", false, [])], 80, true), T0.AddSeconds(1));
		var diagnostics = coordinator.GetDiagnosticsSnapshot()["session-1"];
		diagnostics.PromptIsEmpty.ShouldBe(true);
		diagnostics.ActivityEpoch.ShouldBe(1);
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		coordinator.OnScreenSnapshot("session-1", TerminalScreenSnapshot.FromRows([
			new("› hint", false, []), new("GPT-6.1-Sol medium · main · Context 30% used", false, [])], 80, true), T0.AddSeconds(2));
		coordinator.GetDiagnosticsSnapshot()["session-1"].PromptIsEmpty.ShouldBe(false);
		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);
	}

	[Test]
	public void Diagnostics_snapshot_is_a_stable_copy_of_all_registered_engines()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		coordinator.RegisterSession(CreateSession("busy"));
		coordinator.RegisterSession(CreateSession("idle"));
		coordinator.OnUserInput("busy", "run\r", T0);

		var snapshot = coordinator.GetDiagnosticsSnapshot();
		coordinator.RemoveSession("busy");

		snapshot.Keys.ShouldBe(["busy", "idle"], ignoreOrder: true);
		snapshot["busy"].ActivityInProgress.ShouldBeTrue();
		coordinator.GetDiagnosticsSnapshot().Keys.ShouldBe(["idle"]);
	}

	[Test]
	public void Restored_unread_is_seeded_per_registered_session_and_acknowledged_normally()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var first = CreateSession("first");
		var second = CreateSession("second");
		coordinator.RegisterSession(first);
		coordinator.RegisterSession(second);

		coordinator.RestoreUnreadCompletion("first", T0).ShouldBeTrue();
		coordinator.RestoreUnreadCompletion("missing", T0).ShouldBeFalse();

		first.Indicator.ShouldBe(TerminalTabIndicator.Unread);
		second.Indicator.ShouldBe(TerminalTabIndicator.None);
		coordinator.SetWindowFacts(true, true, T0.AddSeconds(1));
		coordinator.SetSelectedSession("first", T0.AddSeconds(2));
		first.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public void Registration_projects_initial_lifecycle_and_cached_global_facts()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		coordinator.SetSelectedSession("session-1", T0);
		coordinator.SetWindowFacts(true, true, T0);
		var session = CreateSession(status: SessionStatus.Stopped);

		coordinator.RegisterSession(session);

		session.Indicator.ShouldBe(TerminalTabIndicator.Paused);
		coordinator.OnLifecycleChanged("session-1", SessionStatus.Running, T0.AddSeconds(1));
		coordinator.OnUserInput("session-1", "\r", T0.AddSeconds(2));
		coordinator.OnScreenSnapshot("session-1", "Worked for 1s", T0.AddSeconds(3));
		session.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public void Selection_updates_previous_and_next_engine()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		coordinator.SetWindowFacts(true, true, T0);
		var first = CreateSession("first");
		var second = CreateSession("second");
		coordinator.RegisterSession(first);
		coordinator.RegisterSession(second);
		coordinator.OnUserInput("first", "\r", T0);
		coordinator.OnScreenSnapshot("first", "Worked for 1s", T0.AddSeconds(1));
		coordinator.OnUserInput("second", "\r", T0);
		coordinator.OnScreenSnapshot("second", "Worked for 1s", T0.AddSeconds(1));
		first.Indicator.ShouldBe(TerminalTabIndicator.Unread);
		second.Indicator.ShouldBe(TerminalTabIndicator.Unread);

		coordinator.SetSelectedSession("first", T0.AddSeconds(2));

		first.Indicator.ShouldBe(TerminalTabIndicator.None);
		second.Indicator.ShouldBe(TerminalTabIndicator.Unread);

		coordinator.SetSelectedSession("second", T0.AddSeconds(3));

		second.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public void Metadata_only_evidence_dispatches_diagnostics_without_changing_indicator()
	{
		List<Action> dispatched = [];
		TerminalTabStatusCoordinator coordinator = new(dispatched.Add);
		var session = CreateSession();
		coordinator.RegisterSession(session);
		dispatched.Count.ShouldBe(2);
		foreach (var action in dispatched)
		{
			action();
		}

		dispatched.Clear();

		coordinator.OnUserInput("session-1", "abc", T0);
		dispatched.ShouldBeEmpty();
		coordinator.OnViewportChanged("session-1", 120, 40, T0.AddSeconds(1));

		dispatched.ShouldHaveSingleItem()();
		session.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public void Unknown_and_removed_sessions_ignore_late_events()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession();
		coordinator.RegisterSession(session);
		coordinator.RemoveSession("session-1");

		coordinator.OnUserInput("missing", "\r", T0);
		coordinator.OnUserInput("session-1", "\r", T0);
		coordinator.OnScreenSnapshot("session-1", "Worked for 1s", T0.AddSeconds(1));

		session.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public void Snapshot_routes_to_registered_engine_with_kind_profile()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession(kind: AgentKind.Claude);
		coordinator.RegisterSession(session);
		coordinator.OnUserInput("session-1", "run\r", T0);

		coordinator.OnScreenSnapshot(
			"session-1",
			"Worked for 2m\n? for shortcuts",
			T0.AddSeconds(5));

		session.Indicator.ShouldBe(TerminalTabIndicator.Unread);
		session.StatusDescription.ShouldBe("Worked for 2m");
	}

	[Test]
	public void Unstable_snapshot_does_not_complete_activity_through_coordinator()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession(kind: AgentKind.Pwsh);
		coordinator.RegisterSession(session);
		coordinator.OnUserInput("session-1", "dir\r", T0);

		coordinator.OnScreenSnapshot("session-1", @"PS D:\Work> ", T0.AddSeconds(1), stable: false);

		session.Indicator.ShouldBe(TerminalTabIndicator.Busy);

		coordinator.OnScreenSnapshot("session-1", @"PS D:\Work> ", T0.AddSeconds(2));

		session.Indicator.ShouldBe(TerminalTabIndicator.Unread);
	}

	[Test]
	public void Snapshot_for_unknown_session_is_ignored()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());

		coordinator.OnScreenSnapshot("missing", "text", T0);
	}

	[Test]
	public void Try_get_screen_state_returns_the_registered_session_state()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession("session-a", kind: AgentKind.Claude);
		coordinator.RegisterSession(session);

		coordinator.OnScreenSnapshot(
			"session-a",
			ClaudeScreenWithAssistantText("done here"),
			T0);

		coordinator.TryGetScreenState("session-a", out var state).ShouldBeTrue();
		state.Screen.ShouldContain("done here");
		state.LastMessage.ShouldBe("done here");
		state.LastMessageIsCurrent.ShouldBeTrue();
		state.VerdictState.ShouldBe(TerminalScreenVerdictState.Done);
	}

	[Test]
	public void Try_get_screen_state_projects_pending_input_and_activity_cycle()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession("session-a", kind: AgentKind.Claude);
		coordinator.RegisterSession(session);
		coordinator.OnUserInput("session-a", "\r", T0);

		coordinator.OnScreenSnapshot(
			"session-a",
			"Some options selectors\nEnter to select\n"
			+ "──────────────────────────────\n"
			+ "> pending answer\n"
			+ "──────────────────────────────",
			T0.AddSeconds(1));

		coordinator.TryGetScreenState("session-a", out var state).ShouldBeTrue();
		state.InputRequested.ShouldBeTrue();
		state.StatusLine.ShouldBe("Enter to select");
		state.PromptIsEmpty.ShouldBeNull();
		state.ActivityEpoch.ShouldBeGreaterThan(0);
		state.IsBusy.ShouldBeFalse();
	}

	[Test]
	public void Try_get_screen_state_returns_false_after_session_removal()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession("session-a");
		coordinator.RegisterSession(session);
		coordinator.OnScreenSnapshot("session-a", "screen", T0);

		coordinator.RemoveSession("session-a");

		coordinator.TryGetScreenState("session-a", out _).ShouldBeFalse();
	}

	[Test]
	public void Diagnostics_are_relayed_as_complete_snapshots_for_the_registered_session()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var session = CreateSession("session-a", kind: AgentKind.Claude);
		List<TerminalClassifierDiagnostics> changes = [];
		coordinator.DiagnosticsChanged += (_, args) => changes.Add(args.Diagnostics);
		coordinator.RegisterSession(session);

		coordinator.OnViewportChanged("session-a", 215, 37, T0);

		changes.Count.ShouldBe(2);
		changes[^1].SessionId.ShouldBe("session-a");
		changes[^1].Columns.ShouldBe(215);
		changes[^1].Rows.ShouldBe(37);
		coordinator.TryGetDiagnostics("session-a", out var current).ShouldBeTrue();
		current.ShouldBe(changes[^1]);
	}

	[Test]
	public void Queued_old_engine_change_cannot_update_replacement_registration()
	{
		List<Action> dispatched = [];
		TerminalTabStatusCoordinator coordinator = new(dispatched.Add);
		var oldSession = CreateSession();
		coordinator.RegisterSession(oldSession);
		dispatched.Count.ShouldBe(2);
		foreach (var action in dispatched)
		{
			action();
		}

		dispatched.Clear();
		coordinator.OnUserInput("session-1", "\r", T0);
		var staleUpdates = dispatched.ToArray();
		staleUpdates.Length.ShouldBe(2);
		dispatched.Clear();
		coordinator.RemoveSession("session-1");
		var replacement = CreateSession();
		coordinator.RegisterSession(replacement);

		foreach (var staleUpdate in staleUpdates)
		{
			staleUpdate();
		}

		oldSession.Indicator.ShouldBe(TerminalTabIndicator.None);
		replacement.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	[Test]
	public void Indicator_change_updates_only_matching_session_and_busy_timestamp()
	{
		TerminalTabStatusCoordinator coordinator = new(action => action());
		var first = CreateSession("first");
		var second = CreateSession("second");
		coordinator.RegisterSession(first);
		coordinator.RegisterSession(second);

		coordinator.OnUserInput("first", "\r", T0);

		first.Indicator.ShouldBe(TerminalTabIndicator.Busy);
		first.BusySince.ShouldBe(T0);
		second.Indicator.ShouldBe(TerminalTabIndicator.None);
	}

	private static SessionViewModel CreateSession(
		string id = "session-1",
		SessionStatus status = SessionStatus.Running,
		AgentKind kind = AgentKind.Codex) => new SessionViewModel(new SessionRecord(
			id,
			kind,
			id,
			@"D:\Work",
			"codex",
			null,
			status,
			T0,
			T0));

	private static string ClaudeScreenWithAssistantText(string message) =>
		$"● {message}\n✻ Worked for 3s\n╭──╮\n│ > │\n╰──╯";
}
