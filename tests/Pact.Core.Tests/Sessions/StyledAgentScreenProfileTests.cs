using System.Collections.Immutable;
using Pact.Core.Agents;
using Pact.Core.ScreenVerdictProfiles;
using Pact.Core.Sessions;

namespace Pact.Core.Tests.Sessions;

public sealed class StyledAgentScreenProfileTests
{
	[TestCase(AgentKind.Claude, "suggestion", true, true)]
	[TestCase(AgentKind.Codex, "suggestion", true, true)]
	[TestCase(AgentKind.Claude, "draft", false, false)]
	[TestCase(AgentKind.Codex, "draft", false, false)]
	[TestCase(AgentKind.Claude, "", false, true)]
	[TestCase(AgentKind.Codex, "", false, true)]
	[TestCase(AgentKind.Claude, "draft", null, null)]
	[TestCase(AgentKind.Codex, "draft", null, null)]
	public void Composer_uses_dim_evidence_independently_of_work(AgentKind kind, string input, bool? dim, bool? expected)
	{
		ArgumentNullException.ThrowIfNull(input);
		var verdict = AgentScreenProfileSelector.ForKind(kind).Classify(Screen(kind, input, dim));
		verdict.PromptIsEmpty.ShouldBe(expected);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Done);
	}

	[TestCase(AgentKind.Claude)]
	[TestCase(AgentKind.Codex)]
	public void Busy_with_dim_composer_remains_busy(AgentKind kind)
	{
		var verdict = AgentScreenProfileSelector.ForKind(kind).Classify(Screen(kind, "suggestion", true, busy: true));
		verdict.State.ShouldBe(TerminalScreenVerdictState.Busy);
		verdict.PromptIsEmpty.ShouldBe(true);
	}

	[TestCase(AgentKind.Claude)]
	[TestCase(AgentKind.Codex)]
	public void Draft_work_markers_do_not_override_current_idle_chrome(AgentKind kind)
	{
		var verdict = AgentScreenProfileSelector.ForKind(kind).Classify(Screen(kind, "Working (1s · esc to interrupt)", false));
		verdict.State.ShouldBe(TerminalScreenVerdictState.Done);
		verdict.PromptIsEmpty.ShouldBe(false);
	}

	[Test]
	public void Wrapped_claude_draft_is_not_a_dim_suggestion()
	{
		var snapshot = TerminalScreenSnapshot.FromRows([
			new("Worked for 1s", false, []), new(Rule, false, []),
			new("❯ hint", false, [new(2, 4)]), new("actual draft", true, []), new(Rule, false, [])], 80, true);
		ClaudeScreenProfile.Instance.Classify(snapshot).PromptIsEmpty.ShouldBe(false);
	}

	[TestCase("", true)]
	[TestCase(" actual draft", false)]
	public void Claude_ascii_prompt_composer_is_recognized(string input, bool expected)
	{
		var rule = new string('─', 120);
		var snapshot = TerminalScreenSnapshot.FromRows([
			new("✻ Worked for 5m 0s · done 8:23", false, []), new("", false, []), new(rule, false, []),
			new(">" + input, false, []), new(rule, false, []),
			new("  Opus 5.5 (1M context) medium · Context 81% left · 5h 96% (→12:50) · weekly 95% (→18.10 06:00)", false, [])], 120, true);
		var verdict = ClaudeScreenProfile.Instance.Classify(snapshot);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Done);
		verdict.PromptIsEmpty.ShouldBe(expected);
	}

	[Test]
	public void Claude_labeled_border_still_frames_the_composer()
	{
		var snapshot = TerminalScreenSnapshot.FromRows([
			new("✻ Worked for 5m 0s", false, []), new(new string('─', 90) + " claude-personal ──", false, []),
			new("❯ hint", false, [new(2, 4)]), new(new string('─', 110), false, []),
			new("  ? for shortcuts", false, [])], 120, true);
		ClaudeScreenProfile.Instance.Classify(snapshot).PromptIsEmpty.ShouldBe(true);
	}

	[Test]
	public void Cropped_claude_border_does_not_claim_empty_composer()
	{
		var snapshot = TerminalScreenSnapshot.FromRows([new("❯ hint", false, [new(2, 4)])], 80, true);
		ClaudeScreenProfile.Instance.Classify(snapshot).PromptIsEmpty.ShouldBeNull();
	}

	private const string Rule = "────────────────────────────────────────────────";
	[TestCase(true)]
	[TestCase(false)]
	public void Codex_draft_with_separator_is_not_footer_evidence(bool hasFooter)
	{
		var rows = ImmutableArray.CreateBuilder<TerminalScreenRow>();
		rows.Add(new("Worked for 1s", false, []));
		rows.Add(new("› ", false, []));
		rows.Add(new("draft · text", false, []));
		if (hasFooter)
		{
			rows.Add(new("GPT-6.1-Sol medium · main · Context 30% used", false, []));
		}
		var verdict = CodexScreenProfile.Instance.Classify(TerminalScreenSnapshot.FromRows(rows.ToImmutable(), 80, true));
		verdict.PromptIsEmpty.ShouldBe(hasFooter ? false : null);
	}

	[TestCase(true, true)]
	[TestCase(false, false)]
	public void Codex_composer_after_short_exchange_reads_current_prompt(bool dim, bool expected)
	{
		const string placeholder = "Ask Codex to do anything";
		var screen = TerminalScreenSnapshot.FromRows([
			new("› previous request", false, []), new("", false, []),
			new("• Done.", false, []), new("", false, []),
			new("Worked for 12m 40s • 13:06", false, []), new("", false, []),
			new($"› {placeholder}", false, dim ? [new(2, placeholder.Length)] : []), new("", false, []),
			new("GPT-6.1-Sol medium · D:/repo · main · Context 30% used · weekly 84% left", false, []),
			new("? for shortcuts", false, [])], 120, true);
		var verdict = CodexScreenProfile.Instance.Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Done);
		verdict.PromptIsEmpty.ShouldBe(expected);
	}

	[TestCase("", TerminalScreenVerdictState.Done)]
	[TestCase("› Next task", TerminalScreenVerdictState.Unknown)]
	[TestCase("• Working (2s • esc to interrupt)", TerminalScreenVerdictState.Busy)]
	[TestCase("• Continue?", TerminalScreenVerdictState.InputRequested)]
	public void Codex_long_final_answer_respects_the_current_turn(string newerLine, TerminalScreenVerdictState expected)
	{
		const string placeholder = "Ask Codex to do anything";
		var rows = ImmutableArray.CreateBuilder<TerminalScreenRow>();
		rows.Add(new("▸ Worked for 26m 53s • 16:02", false, null));
		rows.Add(new("", false, null));
		rows.Add(new("• The Windows build is ready.", false, null));
		for (var i = 0; i < 20; i++)
		{
			rows.Add(new("  • " + new string('x', 175), false, []));
		}
		rows.Add(new("  Copied 1487 chars to host clipboard", false, []));
		rows.Add(new(newerLine, false, []));
		rows.Add(new("› " + placeholder, false, [new(2, placeholder.Length)]));
		rows.Add(new("GPT-6.2-Astra high · D:/repo · Context 60% used · Main [default]", false, []));
		rows.Add(new("← for agents · ? for shortcuts", false, []));

		var verdict = CodexScreenProfile.Instance.Classify(TerminalScreenSnapshot.FromRows(rows.ToImmutable(), 200, true));

		verdict.State.ShouldBe(expected);
	}

	[TestCase(AgentKind.Claude, true)]
	[TestCase(AgentKind.Codex, true)]
	[TestCase(AgentKind.Claude, false)]
	[TestCase(AgentKind.Codex, false)]
	public void Historical_trust_or_resume_menu_does_not_override_current_composer(AgentKind kind, bool trust)
	{
		var historical = kind == AgentKind.Claude
			? trust ? "❯ 1. Yes, I trust this folder" : "Ctrl-A to show all projects"
			: trust ? "Do you trust the contents of this directory?" : "Resume a previous session";
		var current = Screen(kind, "", false);
		var screen = TerminalScreenSnapshot.FromRows([new(historical, false, []), .. current.Rows], 80, true);
		var verdict = AgentScreenProfileSelector.ForKind(kind).Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Done);
		verdict.PromptIsEmpty.ShouldBe(true);
	}

	[TestCase("• risk is low")]
	[TestCase("use default | fallback")]
	[TestCase("| priority | high |")]
	[TestCase("effort default|none")]
	public void Codex_draft_text_cannot_supply_a_missing_footer(string draft)
	{
		ArgumentNullException.ThrowIfNull(draft);
		TerminalScreenRow first = new("› ", false, []);
		TerminalScreenRow next = new(draft, false, []);
		var cropped = TerminalScreenSnapshot.FromRows([first, next], 80, true);
		var full = TerminalScreenSnapshot.FromRows([first, next, new("GPT-6.1-Sol medium · main", false, [])], 80, true);
		var profile = CodexScreenProfile.Instance;
		profile.Classify(cropped).PromptIsEmpty.ShouldBeNull();
		profile.FindDraftEnd(cropped).ShouldBeNull();
		profile.Classify(full).PromptIsEmpty.ShouldBe(false);
		profile.FindDraftEnd(full).ShouldBe(new TerminalCellPosition(draft.Length + 1, 2));
	}

	[TestCase(AgentKind.Codex, "›")]
	[TestCase(AgentKind.Agy, ">")]
	[TestCase(AgentKind.Claude, "❯")]
	public void A_numbered_draft_is_not_a_permission_menu(AgentKind kind, string glyph)
	{
		foreach (var draft in new[] { "1) fix build", "1.5s timeout", "1)foo" })
		{
			var screen = TerminalScreenSnapshot.FromRows([
				new("2. old text", false, []), new("Worked for 3s", false, []), new(Rule, false, []),
				new($"{glyph} {draft}", false, []), new(Rule, false, []),
				new(kind == AgentKind.Codex ? "GPT-6 high · main" : "esc to cancel", false, [])
			], 80, true);
			var verdict = AgentScreenProfileSelector.ForKind(kind).Classify(screen);
			verdict.State.ShouldNotBe(TerminalScreenVerdictState.InputRequested);
			verdict.PromptIsEmpty.ShouldBe(false);
		}
	}

	[Test]
	public void Claude_selection_overrides_background_wait_and_code_is_not_a_selection_hint()
	{
		var profile = ClaudeScreenProfile.Instance;
		var screen = TerminalScreenSnapshot.FromRows([
			new("✻ Cooked for 3s · 2 shells still running", false, []), new("Allow this command?", false, []),
			new("❯ 1. Yes", false, []), new("  2. No", false, []), new("Press enter to confirm · esc to cancel", false, [])
		], 80, true);
		var question = profile.Classify(screen);
		question.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		question.Description.ShouldBe("Awaiting selection");
		profile.Classify("✻ Worked for 1s\nreturn select(items);\n❯ ").State.ShouldBe(TerminalScreenVerdictState.Done);
	}

	[Test]
	public void Claude_trust_ignores_status_text_after_the_controls()
	{
		var verdict = ClaudeScreenProfile.Instance.Classify(
			"Quick safety check:\n  No, exit\n❯ Yes, I trust this folder\nEnter confirm • Esc cancel · more");
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.Description.ShouldBe(AgentScreenProfileBase.ReviewerTrustPromptDescription);
	}

	[Test]
	public void Codex_recognizes_footer_variations_without_counting_them_as_draft_text()
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("Worked  for 120s • 3:25 PM", false, []), new("› ", false, []),
			new("GPT-6.2-Sol   medium • ~/project | main", false, [])
		], 80, true);
		var verdict = CodexScreenProfile.Instance.Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Done);
		verdict.PromptIsEmpty.ShouldBe(true);
	}

	[TestCase(AgentKind.Codex)]
	[TestCase(AgentKind.Claude)]
	public void Scrollback_hint_tolerates_key_and_spacing_changes(AgentKind kind)
	{
		var verdict = AgentScreenProfileSelector.ForKind(kind).Classify("Working (3s)\nJump to the bottom (Ctrl - End)");
		verdict.State.ShouldBe(TerminalScreenVerdictState.Unknown);
		verdict.Description.ShouldBe("Scrolled");
	}

	[Test]
	public void Codex_start_screen_with_an_empty_composer_is_done()
	{
		var verdict = CodexScreenProfile.Instance.Classify(CodexStartScreen());

		verdict.State.ShouldBe(TerminalScreenVerdictState.Done);
		verdict.PromptIsEmpty.ShouldBe(true);
	}

	[TestCase("> No, exit", "  Yes, I trust this folder", AgentScreenProfileBase.ReviewerTrustSelectNextDescription)]
	[TestCase("  No, exit", "> Yes, I trust this folder", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase("❯ No, exit", "  Yes, I trust this folder", AgentScreenProfileBase.ReviewerTrustSelectNextDescription)]
	[TestCase("  No, exit", "❯ Yes, I trust this folder", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase("▸ No, exit", "  Yes, I trust this folder", AgentScreenProfileBase.ReviewerTrustSelectNextDescription)]
	[TestCase("  No, exit", "→ Yes, I trust this folder", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase("  No, exit", "▶️ Yes, I trust this folder", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase("  No, exit", "✓ Yes, I trust this folder", "Folder trust selection")]
	[TestCase("✓ No, exit", "› Yes, I trust this folder", "Folder trust selection")]
	[TestCase("  No, exit", "  Yes, I trust this folder", "Folder trust selection")]
	[TestCase("> No, exit", "> Yes, I trust this folder", "Folder trust selection")]
	public void Claude_home_folder_trust_menu_reports_the_selected_option(string exit, string trust, string description)
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new(Rule, false, []), new(" Accessing workspace:", false, []), new(@" D:\Profiles\example", false, []),
			new(" Quick safety check: Is this a project you created or one you trust?", false, []),
			new(" This is your home folder, so Yes lasts for this session only.", false, []),
			new(" Security guide", false, []), new(exit, false, []), new(trust, false, []),
			new(" Enter to confirm · Esc to cancel", false, [])], 120, true);

		var verdict = ClaudeScreenProfile.Instance.Classify(screen);

		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.Description.ShouldBe(description);
	}

	[TestCase("❯")]
	[TestCase("›")]
	[TestCase("➤")]
	public void Claude_numbered_trust_confirmation_is_reviewer_only(string cursor)
	{
		var verdict = ClaudeScreenProfile.Instance.Classify($"{cursor} 1. Yes, I trust this folder\n  2. No, exit\n\n Enter to confirm · Esc to cancel");
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.Description.ShouldBe(AgentScreenProfileBase.ReviewerTrustPromptDescription);
	}

	[TestCase(true, "Quit", "enter continue and create sandbox · esc quit", AgentScreenProfileBase.TrustPromptDescription)]
	[TestCase(true, "Quit", "enter continue · esc quit", AgentScreenProfileBase.TrustPromptDescription)]
	[TestCase(false, "Quit", "enter continue · esc quit", "Folder access selection")]
	[TestCase(true, "Quit", "enter continue · esc quit\n · ^c quit · more", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase(true, "Keep current directory", "enter continue · esc cancel", "Folder access selection")]
	[TestCase(true, "Back to Agent Command Center", "enter continue · esc back", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase(true, "Back to Agent Command Center", "enter continue · esc back · ^c quit", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase(true, "Back to Agent Command Center", "Enter to continue • Esc to go back | Ctrl+C quit", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase(true, "Back to Agent Command Center", "Enter continue · Esc back\n · F1 Help", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase(true, "Back to Agent Command Center", "enter continue · esc cancel · ^c quit", "Folder access selection")]
	[TestCase(false, "Back to Agent Command Center", "enter continue · esc back · ^c quit", "Folder access selection")]
	[TestCase(true, "Back to Agent Command Center", "enter continue · esc back · ^c quit · more", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase(true, "Back to Agent Command Center", "enter continue · esc back\ncustom status\nsecond line", AgentScreenProfileBase.ReviewerTrustPromptDescription)]
	[TestCase(false, "Back to Agent Command Center", "enter continue · esc back", "Folder access selection")]
	[TestCase(true, "Quit", "enter continue · esc quit", AgentScreenProfileBase.TrustPromptDescription, "▶")]
	[TestCase(false, "Quit", "enter continue · esc quit", "Folder access selection", "➜")]
	[TestCase(true, "Quit", "enter continue · esc quit", "Folder access selection", "✓")]
	public void Current_Codex_folder_access_menu_distinguishes_startup_trust_from_other_choices(
		bool trustSelected, string cancelLabel, string footer, string expectedDescription, string cursor = "›")
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("  Folder access", false, []),
			new("  Note: You’re in a subdirectory of a Git project. Trusting will apply to the repository root:", false, []),
			new("  D:\\work\\project", false, []),
			new("", false, []),
			new("  Trust this folder? Codex can read, edit, and run files", false, []),
			new("  here, subject to your permission settings.", false, []),
			new("", false, []),
			new($"  {(trustSelected ? cursor : " ")} 1. Trust and continue", false, []),
			new($"  {(trustSelected ? " " : cursor)} 2. {cancelLabel}", false, []),
			new("", false, []),
			new($"  {footer}", false, [])], 80, true);

		var verdict = CodexScreenProfile.Instance.Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.Description.ShouldBe(expectedDescription);
	}

	[Test]
	public void Codex_trust_option_without_a_live_folder_trust_prompt_requires_manual_input()
	{
		var verdict = CodexScreenProfile.Instance.Classify("""
			Choose an action
			› 1. Trust and continue
			  2. Quit

			  enter continue · esc quit
			""");

		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.Description.ShouldBe("Folder access selection");
	}

	[Test]
	public void Claude_trust_retains_the_selected_option_when_keyboard_hints_change()
	{
		var verdict = ClaudeScreenProfile.Instance.Classify(
			"Quick safety check: Is this your project?\n No, exit\n› Yes, I trust this folder\nEnter confirm • Esc cancel · F1 help");
		verdict.Description.ShouldBe(AgentScreenProfileBase.ReviewerTrustPromptDescription);
	}

	[Test]
	public void Codex_approval_supports_changed_spacing_and_new_shortcuts()
	{
		var verdict = CodexScreenProfile.Instance.Classify(
			"Field 2 of 12\nAllow this MCP tool?\n 1. Allow\n 2. Deny\nEnter submit • Escape cancel | F1 Help");
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.Description.ShouldBe("Allow this MCP tool?");
	}

	[Test]
	public void Codex_work_below_the_start_banner_is_still_busy()
	{
		var verdict = CodexScreenProfile.Instance.Classify(CodexStartScreen(
			new("› fix the build", false, []),
			new("", false, []),
			new("• Working (3s • esc to interrupt)", false, [])));

		verdict.State.ShouldBe(TerminalScreenVerdictState.Busy);
	}

	[TestCase("? 1 question", "shift+← to answer", "")]
	[TestCase("? 2 questions · alt+↑ to answer", "", "")]
	[TestCase("? 1 question", "Shift + Enter to answer", "• Working (4s • esc to interrupt)")]
	public void Codex_collapsed_questions_request_input_even_while_working(string count, string hint, string status)
	{
		var screen = CodexStartScreen(
			new("• Working (3s • esc to interrupt)", false, []),
			new("• Queued follow-up inputs", false, []),
			new("  " + count, false, []),
			new("    " + hint, false, []),
			new(status, false, []));

		var verdict = CodexScreenProfile.Instance.Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.Description.ShouldContain("question");
	}

	[Test]
	public void Codex_collapsed_question_keeps_its_queue_header_with_long_follow_up_inputs()
	{
		var screen = CodexStartScreen([
			new("• Queued follow-up inputs", false, []),
			.. Enumerable.Range(1, 55).Select(index => new TerminalScreenRow($"  ↳ Follow-up {index}: {new string('x', 55)}", false, [])),
			new("  ? 1 question · Shift + Enter to answer", false, [])]);

		CodexScreenProfile.Instance.Classify(screen).State.ShouldBe(TerminalScreenVerdictState.InputRequested);
	}

	[Test]
	public void Codex_transcript_question_and_editable_queue_do_not_request_an_answer()
	{
		var screen = CodexStartScreen(
			new("? Где показать сигнал?", false, []),
			new("  • На вкладке", false, []),
			new("  • На панели", false, []),
			new("? 1 question · Shift + Enter to answer", false, []),
			new("This text is part of a completed message.", false, []),
			new("• Queued follow-up inputs", false, []),
			new("  ↳ next task", false, []),
			new("    shift+← edit last queued message", false, []));

		CodexScreenProfile.Instance.Classify(screen).State.ShouldBe(TerminalScreenVerdictState.Done);
	}

	internal static TerminalScreenSnapshot CodexStartScreen(params TerminalScreenRow[] transcript) =>
		TerminalScreenSnapshot.FromRows([
			new("╭─────────────────────────────────────────────────╮", false, []),
			new("│ ✨ Update available! 0.162.1 -> 0.163.0         │", false, []),
			new("│ Run npm install -g @openai/codex to update.     │", false, []),
			new("╰─────────────────────────────────────────────────╯", false, []),
			new("", false, []),
			new("  >_ OpenAI Codex (v0.162.1)", false, []),
			new("     D:\\Personal\\Pact", false, []),
			new("", false, []),
			.. transcript,
			new("", false, []),
			new("› Ask Codex to do anything", false, [new(2, 24)]),
			new("", false, []),
			new("  gpt-5.5 high · ~\\Pact · Context 100% left", false, [])], 80, true);

	private static TerminalScreenSnapshot Screen(AgentKind kind, string input, bool? dim, bool busy = false)
	{
		var marker = kind == AgentKind.Claude ? '❯' : '›';
		var rows = ImmutableArray.CreateBuilder<TerminalScreenRow>();
		rows.Add(new(busy ? "✻ Working… (1s · esc to interrupt)" : "Worked for 1s", false, []));
		if (kind == AgentKind.Claude)
		{
			rows.Add(new(Rule, false, []));
		}
		rows.Add(new($"{marker} {input}", false,
			dim is null ? null : dim == true && input.Length > 0 ? [new(2, input.Length)] : []));
		if (kind == AgentKind.Claude)
		{
			rows.Add(new(Rule, false, []));
		}
		rows.Add(new("  GPT-6.1-Sol medium · main · Context 30% used", false, []));
		return TerminalScreenSnapshot.FromRows(rows.ToImmutable(), 80, true);
	}
}
