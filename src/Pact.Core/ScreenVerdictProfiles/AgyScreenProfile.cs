using System.Text.RegularExpressions;
using Pact.Core.Sessions;

namespace Pact.Core.ScreenVerdictProfiles;

/// <summary>Recognizes the bordered Antigravity prompt and its interactive menus.</summary>
internal sealed partial class AgyScreenProfile : IAgentScreenProfile
{
	internal static readonly AgyScreenProfile Instance = new();

	private AgyScreenProfile()
	{
	}

	/// <inheritdoc />
	public bool ReadsComposer => true;

	/// <inheritdoc />
	public TerminalScreenVerdict Classify(string screen) => Classify(TerminalScreenSnapshot.FromText(screen));

	/// <inheritdoc />
	public TerminalScreenVerdict Classify(TerminalScreenSnapshot screen)
	{
		ArgumentNullException.ThrowIfNull(screen);
		var (prompt, end) = AgentComposerInspector.FindFrame(screen, ">", bordered: true);
		if (prompt < 0 && TrustQuestionRx().IsMatch(screen.Text))
		{
			// Only the reviewer startup gate may confirm a complete affirmative selection.
			var description = HasSelectedTrust(screen.Text)
				? AgentScreenProfileBase.ReviewerTrustPromptDescription : "Antigravity folder trust";
			return new(TerminalScreenVerdictState.InputRequested, description);
		}

		// Inspect only the current controls, never a draft or quoted conversation text.
		if (prompt < 0 && AgentComposerInspector.HasCurrentSelection(screen, ">›❯"))
		{
			return new(TerminalScreenVerdictState.InputRequested, "Awaiting selection");
		}

		var busy = false;
		var last = screen.Rows.Length - 1;
		while (last >= 0 && string.IsNullOrWhiteSpace(screen.Rows[last].Text))
		{
			last--;
		}
		var footer = end + 1;
		var subagents = 0;
		var tasks = 0;
		if (prompt >= 0)
		{
			// Agy keeps a separate panel below the composer while background agents
			// run. Their task names can themselves contain keyboard hints.
			for (var index = footer; index <= last; index++)
			{
				var row = screen.Rows[index];
				if (row.IsWrapped)
				{
					continue;
				}
				if (AgentComposerInspector.IsRule(row.Text))
				{
					if (footer > last)
					{
						footer = index + 1;
					}
					break;
				}
				var text = row.Text.AsSpan().TrimStart();
				if (text.Length < 2 || text[0] is not ('●' or '•' or '⏺'))
				{
					continue;
				}
				var item = text[1..].TrimStart();
				if (item.StartsWith("Agent(", StringComparison.OrdinalIgnoreCase))
				{
					// Until the closing rule arrives, the whole tail belongs to the panel.
					footer = last + 1;
					subagents++;
				}
				else if (!item.IsEmpty && item[0] == '[')
				{
					var command = row.Text;
					while (index < last && screen.Rows[index + 1].IsWrapped)
					{
						command += screen.Rows[++index].Text;
					}
					if (BackgroundCommandRx().IsMatch(command))
					{
						footer = last + 1;
						if (command.AsSpan().TrimEnd().EndsWith(" running", StringComparison.OrdinalIgnoreCase))
						{
							tasks++;
						}
					}
				}
			}
		}
		for (var index = Math.Max(footer, last - 2); index <= last; index++)
		{
			var text = screen.Rows[index].Text;
			if (NavigationRx().IsMatch(text))
			{
				return new(TerminalScreenVerdictState.InputRequested, "Awaiting selection");
			}
			busy |= TerminalHints.Interrupt().IsMatch(text) || TerminalHints.Cancel().IsMatch(text);
		}
		if (!busy && prompt < 0)
		{
			return new(TerminalScreenVerdictState.Unknown);
		}

		var evidence = AgentComposerInspector.Inspect(screen, ">", bordered: true, []);
		// Agy draws its initial prompt near the top, outside the rows with Dim metadata.
		// A completely blank frame needs no styling to distinguish input from suggestions.
		if (evidence is { ContentIsReliable: false, NonWhitespaceCharacterCount: 0 })
		{
			evidence = evidence with { ContentIsReliable = true };
		}
		if (!busy && subagents + tasks > 0)
		{
			var agentsText = subagents == 1 ? "1 subagent" : $"{subagents} subagents";
			var tasksText = tasks == 1 ? "1 background task" : $"{tasks} background tasks";
			var waiting = tasks == 0 ? agentsText : subagents == 0 ? tasksText : $"{agentsText} and {tasksText}";
			return new(TerminalScreenVerdictState.Busy, $"Waiting for {waiting}",
				PromptIsEmpty: evidence?.IsEmpty, PromptEvidence: evidence)
			{
				IsWaitingForBackground = true
			};
		}
		return new(busy ? TerminalScreenVerdictState.Busy : TerminalScreenVerdictState.Done,
			busy && prompt >= 0 ? ReadAction(screen, prompt) : string.Empty,
			PromptIsEmpty: evidence?.IsEmpty, PromptEvidence: evidence);
	}

	private static string ReadAction(TerminalScreenSnapshot screen, int prompt)
	{
		// FindFrame already verified the upper rule. Only the adjacent activity
		// and optional tip belong to the live turn, even when history has spinners.
		var row = prompt - 1;
		while (row >= 0 && string.IsNullOrWhiteSpace(screen.Rows[row].Text))
		{
			row--;
		}
		row--;
		var action = PreviousLine();
		if (action.StartsWith("└ Tip:", StringComparison.OrdinalIgnoreCase))
		{
			action = PreviousLine();
		}
		// Drop the animated braille glyph so animation alone never updates the tab.
		return action.Length > 2 && action[0] is >= '\u2800' and <= '\u28ff' && char.IsWhiteSpace(action[1])
			? action[2..].TrimStart() : string.Empty;

		string PreviousLine()
		{
			while (row >= 0 && !screen.Rows[row].IsWrapped && string.IsNullOrWhiteSpace(screen.Rows[row].Text))
			{
				row--;
			}
			if (row < 0)
			{
				return string.Empty;
			}
			var last = row;
			while (row > 0 && screen.Rows[row].IsWrapped)
			{
				row--;
			}
			var line = screen.Rows[row].Text;
			for (var index = row + 1; index <= last; index++)
			{
				line += screen.Rows[index].Text;
			}
			row--;
			return line.Trim();
		}
	}

	[GeneratedRegex(@"^\s*[●•⏺]\s*\[(?:[01]?\d|2[0-3]):[0-5]\d:[0-5]\d\]\s+\S", TerminalHints.Options)]
	private static partial Regex BackgroundCommandRx();

	[GeneratedRegex(@"\bnavigate\b[^\r\n]{0,80}?(?:" + TerminalHints.Enter + @"(?:confirm|select)\b|tab[ \t]+(?:to[ \t]+)?amend\b)", TerminalHints.Options)]
	private static partial Regex NavigationRx();

	private const string TrustQuestion = @"Do\s+you\s+trust\s+the\s+contents\s+of\s+this\s+project\?";

	[GeneratedRegex(TrustQuestion, TerminalHints.Options)]
	private static partial Regex TrustQuestionRx();

	[GeneratedRegex(TrustQuestion + @"\s+Antigravity\s+CLI\s+(?:requires|needs)\s+permission\s+to\s+read,\s+edit,?\s+and\s+(?:execute|run)\s+files\s+here\.?"
		+ @"\s+(?<cursor>\S+)[ \t]+" + TerminalHints.TrustFolder + @"\s+" + TerminalHints.Exit + @"\s+↑/?↓\s+Navigate"
		+ TerminalHints.Separator + TerminalHints.Enter + @"confirm\b", TerminalHints.MenuOptions)]
	private static partial Regex TrustMenuRx();

	private static bool HasSelectedTrust(string text) =>
		AgentScreenProfileBase.IsMenuCursor(TrustMenuRx().Match(text).Groups["cursor"].ValueSpan);

	/// <inheritdoc />
	public TerminalCellPosition? FindDraftEnd(TerminalScreenSnapshot screen) =>
		AgentComposerInspector.FindDraftEnd(screen, ">", bordered: true, []);
}
