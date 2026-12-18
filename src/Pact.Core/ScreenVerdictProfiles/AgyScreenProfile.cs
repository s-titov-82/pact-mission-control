using Pact.Core.Sessions;

namespace Pact.Core.ScreenVerdictProfiles;

/// <summary>Recognizes the bordered Antigravity prompt and its interactive menus.</summary>
internal sealed class AgyScreenProfile : IAgentScreenProfile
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
		if (prompt < 0 && screen.Text.Contains("Do you trust the contents of this project?", StringComparison.Ordinal))
		{
			// Only the reviewer startup gate may confirm a complete affirmative selection.
			var description = HasSelectedTrust(screen.Text)
				? AgentScreenProfileBase.ReviewerTrustPromptDescription : "Antigravity folder trust";
			return new(TerminalScreenVerdictState.InputRequested, description);
		}

		// Inspect only the current controls, never a draft or quoted conversation text.
		if (AgentComposerInspector.HasCurrentSelection(screen, ">"))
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
					if (subagents > 0)
					{
						footer = index + 1;
					}
					break;
				}
				var text = row.Text.AsSpan().TrimStart();
				if (text.Length > 1 && text[0] is '●' or '•' or '⏺' && text[1..].TrimStart().StartsWith("Agent(", StringComparison.Ordinal))
				{
					// Until the closing rule arrives, the whole tail belongs to the panel.
					footer = last + 1;
					subagents++;
				}
			}
		}
		for (var index = Math.Max(footer, last - 2); index <= last; index++)
		{
			var text = screen.Rows[index].Text;
			if (text.Contains("Navigate · enter Confirm", StringComparison.OrdinalIgnoreCase))
			{
				return new(TerminalScreenVerdictState.InputRequested, "Awaiting selection");
			}
			busy |= text.Contains("esc to interrupt", StringComparison.OrdinalIgnoreCase)
				|| text.Contains("esc to cancel", StringComparison.OrdinalIgnoreCase);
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
		if (!busy && subagents > 0)
		{
			return new(TerminalScreenVerdictState.Busy,
				subagents == 1 ? "Waiting for 1 subagent" : $"Waiting for {subagents} subagents",
				PromptIsEmpty: evidence?.IsEmpty, PromptEvidence: evidence);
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
		if (action.StartsWith("└ Tip:", StringComparison.Ordinal))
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

	private static bool HasSelectedTrust(string text)
	{
		const string dialog = "Do you trust the contents of this project? " +
			"Antigravity CLI requires permission to read, edit, and execute files here. " +
			"> Yes, I trust this folder No, exit ↑/↓ Navigate · enter Confirm";
		return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
			.EndsWith(dialog, StringComparison.Ordinal);
	}

	/// <inheritdoc />
	public TerminalCellPosition? FindDraftEnd(TerminalScreenSnapshot screen) =>
		AgentComposerInspector.FindDraftEnd(screen, ">", bordered: true, []);
}
