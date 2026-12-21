using Pact.Core.Agents;
using Pact.Core.ScreenVerdictProfiles;
using Pact.Core.Sessions;

namespace Pact.Core.Tests.Sessions;

public sealed class AgentComposerInspectorTests
{
	[Test]
	public void Unknown_styling_in_empty_row_is_not_empty_evidence()
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("› ", false, null), new("GPT-6.1-Sol medium · main · Context 30% used", false, [])], 80, true);
		AgentComposerInspector.Inspect(screen, "›", false, []).ShouldNotBeNull().IsEmpty.ShouldBeNull();
	}

	[TestCase('❯')]
	[TestCase('›')]
	public void Current_numbered_permission_frame_is_a_question_not_a_composer(char marker)
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("Allow this command?", false, []), new($"{marker} 1. Yes", false, []),
			new("  2. No", false, []), new("Press enter to confirm · esc to cancel", false, [])], 80, true);
		var profile = marker == '❯' ? (IAgentScreenProfile)ClaudeScreenProfile.Instance : CodexScreenProfile.Instance;
		var verdict = profile.Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.PromptIsEmpty.ShouldBeNull();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void Codex_permission_menu_above_model_footer_has_no_draft(bool wrapped)
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("Worked for 3s", false, []), new("Allow this command?", false, []),
			new("› 1. Yes", false, []),
			.. (wrapped ? new[] { new TerminalScreenRow("and remember", true, []) } : []),
			new("  2. No", false, []), new("Press enter to confirm · esc to cancel", false, []),
			new("GPT-6.1-Sol medium · main", false, [])], 80, true);
		var profile = CodexScreenProfile.Instance;
		var verdict = profile.Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.PromptIsEmpty.ShouldBeNull();
		profile.FindDraftEnd(screen).ShouldBeNull();
	}

	[TestCase(AgentKind.Claude, "❯", true)]
	[TestCase(AgentKind.Agy, ">", false)]
	[TestCase(AgentKind.Codex, "›", true)]
	public void Menu_choices_can_have_wrapping_and_descriptions(AgentKind kind, string cursor, bool first)
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("Allow this command?", false, []),
			new($"{(first ? cursor : " ")} 1. Yes, allow running dotnet build", false, []),
			new("and remember", true, []), new("     for this session", false, []), new("", false, []),
			new($"{(first ? " " : cursor)} 2. No", false, []),
			new("Press enter to confirm · esc to cancel", false, [])], 40, true);
		var verdict = AgentScreenProfileSelector.ForKind(kind).Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.InputRequested);
		verdict.PromptIsEmpty.ShouldBeNull();
	}

	[TestCase("Other text")]
	[TestCase("────────────────────")]
	public void Codex_numbered_draft_cannot_borrow_a_choice_from_history(string boundary)
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("2. old choice", false, []), new(boundary, false, []), new("› 1) fix build", false, []),
			new("esc to cancel", false, []), new("GPT-6.1-Sol medium · main", false, [])], 80, true);
		CodexScreenProfile.Instance.Classify(screen).PromptIsEmpty.ShouldBe(false);
	}

	[Test]
	public void Old_menu_before_new_composer_does_not_request_input()
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("❯ 1. Yes", false, []), new("  2. No", false, []), new("Enter to select", false, []),
			new("Worked for 1s", false, []), new(Rule, false, []), new("❯ hint", false, [new(2, 4)]), new(Rule, false, [])], 80, true);
		var verdict = ClaudeScreenProfile.Instance.Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Done);
		verdict.PromptIsEmpty.ShouldBe(true);
	}

	[Test]
	public void Lower_interrupt_hint_requires_current_spinner_chrome()
	{
		var screen = TerminalScreenSnapshot.FromRows([
			new("✳ Рассуждаю", false, []), new(Rule, false, []), new("❯ hint", false, [new(2, 4)]),
			new(Rule, false, []), new("esc to interrupt", false, [])], 80, true);
		var verdict = ClaudeScreenProfile.Instance.Classify(screen);
		verdict.State.ShouldBe(TerminalScreenVerdictState.Busy);
		verdict.PromptIsEmpty.ShouldBe(true);
	}

	private const string Rule = "────────────────────────────────────────────────";
}
