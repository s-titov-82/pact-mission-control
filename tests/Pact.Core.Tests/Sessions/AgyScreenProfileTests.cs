using Pact.Core.Agents;
using Pact.Core.ScreenVerdictProfiles;
using Pact.Core.Sessions;

namespace Pact.Core.Tests.Sessions;

public sealed class AgyScreenProfileTests
{
	private const string Rule = "────────────────────────────────";
	private static readonly IAgentScreenProfile Profile = AgentScreenProfileSelector.ForKind(AgentKind.Agy);

	[Test]
	public void Background_commands_keep_an_idle_composer_busy_until_the_last_task_finishes()
	{
		const string build = "● [16:11:34] dotnet build src/MemoryNote.Android --no-restore -m:2 running";
		var composer = $"{build}\n{Rule}\n>\n{Rule}\n";
		var verdict = Profile.Classify($"{composer}{build}\n{Rule}");
		verdict.State.ShouldBe(TerminalScreenVerdictState.Busy);
		verdict.Description.ShouldBe("Waiting for 1 background task");
		verdict.PromptIsEmpty.ShouldBe(true);
		Profile.Classify($"{composer}{build}\n• [16:11:35] make test Running\n{Rule}")
			.Description.ShouldBe("Waiting for 2 background tasks");
		Profile.Classify($"{composer}{build}\n● Agent(review)\n{Rule}")
			.Description.ShouldBe("Waiting for 1 subagent and 1 background task");
		Profile.Classify($"{composer}● [16:11:34] dotnet build completed\n{Rule}")
			.State.ShouldBe(TerminalScreenVerdictState.Done);
		Profile.Classify(composer).State.ShouldBe(TerminalScreenVerdictState.Done);
	}

	[TestCase("? for shortcuts", TerminalScreenVerdictState.Busy, "Waiting for 1 background task")]
	[TestCase("Escape: stop", TerminalScreenVerdictState.Busy, "Thinking...")]
	[TestCase("↑↓ Navigate • Tab Amend | Enter to confirm", TerminalScreenVerdictState.InputRequested, "Awaiting selection")]
	public void Wrapped_background_commands_do_not_hide_foreground_activity(string footer, TerminalScreenVerdictState state, string description)
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("⠹ Thinking...", false, []), new(Rule, false, []), new(">", false, []), new(Rule, false, []),
			new("● [16:11:34] echo esc to cancel run", false, []), new("ning", true, []),
			new(Rule, false, []), new(footer, false, [])
		], 36, true);
		var verdict = Profile.Classify(screen);
		verdict.State.ShouldBe(state);
		verdict.Description.ShouldBe(description);
	}

	[TestCase("esc to cancel")]
	[TestCase("Navigate · enter confirm")]
	public void Completed_commands_are_not_footer_hints(string text)
	{
		Profile.Classify($"{Rule}\n>\n{Rule}\n● [16:11:34] echo {text} completed\n{Rule}\n? for shortcuts")
			.State.ShouldBe(TerminalScreenVerdictState.Done);
	}

	[Test]
	public void Incomplete_subagent_panel_does_not_turn_task_names_into_keyboard_hints()
	{
		var verdict = Profile.Classify($"{Rule}\n>\n{Rule}\n● Agent(review: ↑/↓ Navigate · enter Confirm)\n● Agent(review: esc to cancel)");
		verdict.State.ShouldBe(TerminalScreenVerdictState.Busy);
		verdict.Description.ShouldBe("Waiting for 2 subagents");
	}

	[Test]
	public void Tab_waits_for_the_last_background_agent_even_when_the_composer_is_idle()
	{
		const string first = "  ● Agent(code-reviewer: Independent Reviewer A2) · Gemini 4 Hydrogen Calling MCP tool · 10m35s";
		const string second = "  ● Agent(code-reviewer: Independent Reviewer A1) · Gemini 4 Neon Calling MCP tool · 10m35s";
		var composer = $"{first}\n{Rule}\n>\n{Rule}\n";
		var panel = $"{composer}{first}\n{second}\n{Rule}\n? for shortcuts";
		var verdict = Profile.Classify(panel);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Busy);
		verdict.PromptIsEmpty.ShouldBe(true);
		var engine = new TerminalTabStatusEngine("agy", AgentKind.Agy, Profile, SessionStatus.Running, false, false, false);
		var now = DateTimeOffset.UtcNow;
		engine.OnScreenSnapshot(panel, now, stable: true);
		engine.CurrentDescription.ShouldBe("Waiting for 2 subagents");
		engine.OnScreenSnapshot($"{composer}{second}\n{Rule}\n? for shortcuts", now.AddSeconds(1), stable: true);
		engine.CurrentDescription.ShouldBe("Waiting for 1 subagent");
		engine.OnScreenSnapshot(composer + "? for shortcuts", now.AddSeconds(2), stable: true);
		engine.CurrentDescription.ShouldBeEmpty();
		Profile.Classify(composer + "? for shortcuts").State.ShouldBe(TerminalScreenVerdictState.Done);
	}

	[TestCase("? for shortcuts", TerminalScreenVerdictState.Busy, "Waiting for 1 subagent")]
	[TestCase("esc to cancel", TerminalScreenVerdictState.Busy, "Thinking...")]
	[TestCase("↑/↓ Navigate · enter Confirm", TerminalScreenVerdictState.InputRequested, "Awaiting selection")]
	public void Subagents_do_not_mask_foreground_work_or_questions(string footer, TerminalScreenVerdictState state, string description)
	{
		var snapshot = TerminalScreenSnapshot.FromRows([
			new("⠹ Thinking...", false, []), new(Rule, false, []), new("> draft", false, []), new(Rule, false, []),
			new("● Agent(review: esc to cancel", false, []), new("● Agent(quoted text))", true, []),
			new(Rule, false, []), new(footer, false, [])
		], 40, stable: true);
		var verdict = Profile.Classify(snapshot);
		verdict.State.ShouldBe(state);
		verdict.Description.ShouldBe(description);
	}

	[TestCase("⠿  Searching web... 2s", "└ Tip: Press esc to interrupt generation.", "Searching web... 2s")]
	[TestCase("⣯  Searching web...", "└ Tip: You can switch conversations with /resume.", "Searching web...")]
	[TestCase("⠋ Thinking... 1s", "", "Thinking... 1s")]
	[TestCase("● Explored 4 files, 10 searches", "└ Tip: Press esc to interrupt generation.", "")]
	public void Busy_description_uses_only_the_live_action(string activity, string tip, string expected)
	{
		var screen = $"⠿ Previous action\n● Exploring 1 search\n{activity}\n{tip}\n{Rule}\n> draft\n{Rule}\nesc to cancel";
		var snapshot = TerminalScreenSnapshot.FromRows(
			[.. screen.Split('\n').Select(line => new TerminalScreenRow(line, false, []))], 80, stable: true);
		var verdict = Profile.Classify(snapshot);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Busy);
		verdict.Description.ShouldBe(expected);
		verdict.PromptIsEmpty.ShouldBe(false);
		Profile.Classify(screen.Replace("esc to cancel", "? for shortcuts", StringComparison.Ordinal)).Description.ShouldBeEmpty();
	}

	[Test]
	public void Tab_tracks_action_changes_and_clears_the_action_at_completion()
	{
		var engine = new TerminalTabStatusEngine("agy", AgentKind.Agy, Profile, SessionStatus.Running, false, false, false);
		var now = DateTimeOffset.UtcNow;
		var composer = $"\n{Rule}\n>\n{Rule}\n";
		engine.OnScreenSnapshot("⠹ Searching web... 2s" + composer + "esc to cancel", now, stable: false);
		engine.CurrentDescription.ShouldBe("Searching web... 2s");
		engine.OnScreenSnapshot("⠋ Thinking..." + composer + "esc to cancel", now.AddSeconds(1), stable: false);
		engine.CurrentDescription.ShouldBe("Thinking...");
		engine.OnScreenSnapshot("Finished" + composer + "? for shortcuts", now.AddSeconds(2), stable: true);
		engine.CurrentDescription.ShouldBeEmpty();
	}

	[Test]
	public void Wrapped_tip_and_action_are_read_as_logical_lines_during_repaint()
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("⠹ Searching ", false, []), new("web... 3s", true, []),
			new("└ Tip: You can switch ", false, []), new("conversations with /resume.", true, []),
			new(Rule, false, []), new(">", false, []), new(Rule, false, []),
			new("esc to cancel", false, [])
		], 40, stable: false);
		Profile.Classify(screen).Description.ShouldBe("Searching web... 3s");
	}

	[TestCase(">", "? for shortcuts", TerminalScreenVerdictState.Done, true)]
	[TestCase("> esc to cancel", "? for shortcuts", TerminalScreenVerdictState.Done, false)]
	[TestCase(">", "esc to cancel", TerminalScreenVerdictState.Busy, true)]
	[TestCase("> next task", "esc to interrupt", TerminalScreenVerdictState.Busy, false)]
	public void Reads_current_composer_separately_from_status(string draft, string footer, TerminalScreenVerdictState state, bool empty)
	{
		var snapshot = TerminalScreenSnapshot.FromRows([
			new("Do you trust the contents of this project?", false, []),
			new(Rule, false, []), new(draft, false, []), new(Rule, false, []),
			new(footer, false, [])
		], 80, stable: true);

		var verdict = Profile.Classify(snapshot);

		Profile.ReadsComposer.ShouldBeTrue();
		verdict.State.ShouldBe(state);
		verdict.PromptIsEmpty.ShouldBe(empty);
	}

	[TestCase("Do you trust the contents of this project?\n> Yes, I trust this folder\n  No, exit")]
	[TestCase("> Allow\n  Deny\n↑/↓ Navigate · enter Confirm")]
	[TestCase("Allow calling this tool?\n› 1) Yes\n  2) No\n↑/↓ Navigate • Tab Amend\nEsc cancel")]
	public void Selection_needs_a_user_answer(string text)
	{
		var verdict = Profile.Classify(text);
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.Description.ShouldNotBe(AgentScreenProfileBase.TrustPromptDescription);
		verdict.Description.ShouldNotBe(AgentScreenProfileBase.ReviewerTrustPromptDescription);
		verdict.PromptIsEmpty.ShouldBeNull();
	}

	[TestCase("> Yes, I trust this folder\n  No, exit", "↑/↓ Navigate · enter Confirm", true)]
	[TestCase("> Yes, I trust this folder\n  No, exit", "↑/↓ Navigate · enter Confirm\r\n      Gemini Neon · high\r\n", true)]
	[TestCase("> Yes, I trust this folder\n  No, exit", "↑/↓ Navigate · enter Confirm\ncustom status\nsecond line", true)]
	[TestCase("  Yes, I trust this folder\n> No, exit", "↑/↓ Navigate · enter Confirm\n            Gemini Neon · high", false)]
	[TestCase("› Yes, I trust this folder\n  No, exit", "↑↓ Navigate • Enter to confirm | ^c quit", true)]
	[TestCase("  Yes, I trust this folder\n> No, exit", "↑/↓ Navigate · enter Confirm", false)]
	[TestCase("> Yes, I trust this folder\n  No, exit", "", false)]
	public void Only_a_complete_affirmative_trust_menu_can_be_confirmed_by_a_reviewer(string choices, string footer, bool confirm)
	{
		var verdict = Profile.Classify($"""
			D:\Work\Project
			Do you trust the contents of this project?

			Antigravity CLI requires permission to read, edit, and execute files here.
			{choices}
			{footer}
			""");
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		(verdict.Description == AgentScreenProfileBase.ReviewerTrustPromptDescription).ShouldBe(confirm);
	}

	[Test]
	public void Above_the_styled_rows_only_a_completely_blank_frame_confirms_submission()
	{
		static TerminalScreenSnapshot Startup(string text)
		{
			return TerminalScreenSnapshot.FromRows([
				new(Rule, false, null), new(text, false, null), new(Rule, false, null),
				new("? for shortcuts", false, null),
				.. Enumerable.Repeat(new TerminalScreenRow("", false, []), 15)
			], 80, stable: true);
		}

		Profile.Classify(Startup("> ")).PromptIsEmpty.ShouldBe(true);
		Profile.Classify(Startup("> draft or suggestion")).PromptIsEmpty.ShouldBeNull();
	}

	[Test]
	public void History_above_a_cropped_composer_cannot_be_a_live_footer()
	{
		const string history = "Navigate · enter Confirm\nesc to cancel\nline one\nline two\nline three\n\n";
		Profile.Classify(history).State.ShouldBe(TerminalScreenVerdictState.Unknown);
	}

	[Test]
	public void Cropped_frame_cannot_confirm_a_submit()
	{
		var snapshot = TerminalScreenSnapshot.FromRows([new(">", false, []), new(Rule, false, [])], 80, stable: true);
		var verdict = Profile.Classify(snapshot);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Unknown);
		verdict.PromptIsEmpty.ShouldBeNull();
	}
}
