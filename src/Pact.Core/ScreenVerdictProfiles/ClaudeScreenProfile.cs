using System.Text.RegularExpressions;

namespace Pact.Core.ScreenVerdictProfiles;

/// <summary>
/// Recognizes Claude's interrupt hint and idle composer markers in stable screens.
/// </summary>
public sealed partial class ClaudeScreenProfile : AgentScreenProfileBase
{
	private const string IdleCompaction = "Compacted while idle";

	/// <summary>
	/// Gets the stateless Claude screen classifier.
	/// </summary>
	public static readonly ClaudeScreenProfile Instance = new();

	private ClaudeScreenProfile()
	{
	}

	/// <inheritdoc />
	protected override string ComposerPromptCharacters => "❯>";
	/// <inheritdoc />
	protected override bool ComposerIsBordered => true;

	/// <inheritdoc />
	protected override string[] ResumeSessionMarkers => ["Ctrl-A to show all projects", "Ctrl+A to show all projects"];

	/// <inheritdoc />
	protected override string TrustRequestMarker => "Yes, I trust this folder";

	/// <inheritdoc />
	private protected override string? DescribeTrustRequest(string screen)
	{
		if (!screen.Contains("trust", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}
		var menu = FolderTrustMenuRx().Match(screen);
		if (!menu.Success)
		{
			// Older versions put the affirmative option first and number the choices.
			var numbered = NumberedFolderTrustMenuRx().Match(screen);
			if (!numbered.Success)
			{
				return UnknownTrustMenuRx().IsMatch(screen) ? "Folder trust selection" : null;
			}
			return IsMenuCursor(numbered.Groups["trust"].ValueSpan) && numbered.Groups["exit"].Length == 0
				? ReviewerTrustPromptDescription : "Folder trust selection";
		}
		var trust = menu.Groups["trust"].ValueSpan;
		var exit = menu.Groups["exit"].ValueSpan;
		if (screen.AsSpan(0, menu.Index).Contains("Quick safety check", StringComparison.OrdinalIgnoreCase))
		{
			if (exit.IsEmpty && IsMenuCursor(trust))
			{
				return ReviewerTrustPromptDescription;
			}
			if (trust.IsEmpty && IsMenuCursor(exit))
			{
				return ReviewerTrustSelectNextDescription;
			}
		}
		return "Folder trust selection";
	}

	private const string Choices = @"^[ \t]*(?<exit>\S*)[ \t]*" + TerminalHints.Exit + @"[ \t]*\r?\n"
		+ @"[ \t]*(?<trust>\S*)[ \t]*" + TerminalHints.TrustFolder;
	private const string NumberedChoices = @"^[ \t]*(?<trust>\S*)[ \t]*1[.)][ \t]+" + TerminalHints.TrustFolder + @"[ \t]*\r?\n"
		+ @"[ \t]*(?<exit>\S*)[ \t]*2[.)][ \t]+" + TerminalHints.Exit;

	[GeneratedRegex("(?:" + Choices + "|" + NumberedChoices + @")[ \t]*(?:\r?\n[^\r\n]*){0,4}\s*\z", TerminalHints.MenuOptions)]
	private static partial Regex UnknownTrustMenuRx();

	[GeneratedRegex(Choices + @"[ \t]*\r?\n\s*" + TerminalHints.Enter + "confirm" + TerminalHints.Separator
		+ TerminalHints.Escape + @"cancel\b", TerminalHints.MenuOptions)]
	private static partial Regex FolderTrustMenuRx();

	[GeneratedRegex(NumberedChoices + @"[ \t]*\r?$", TerminalHints.MenuOptions)]
	private static partial Regex NumberedFolderTrustMenuRx();

	/// <inheritdoc />
	protected override Regex InterruptedRegex => InterruptedRx();

	/// <inheritdoc />
	protected override Regex WorkingRegex => WorkingRx();

	/// <inheritdoc />
	protected override Regex WorkedForRegex => WorkedForRx();

	/// <inheritdoc />
	private protected override bool IsBackgroundCompletion(string description) => description == IdleCompaction;

	/// <inheritdoc />
	protected override Regex LastMessageRegex => LastMessageRx();

	/// <inheritdoc />
	protected override Regex InputRequestedRegex => InputRequestedRx();

	/// <inheritdoc />
	protected override int FindPrompt(string window)
	{
		ArgumentNullException.ThrowIfNull(window);
		for (var index = window.Length - 1; index >= 0; index--)
		{
			if (!PromptCharacters.Contains(window[index]))
			{
				continue;
			}

			var lineStart = index == 0 ? 0 : window.LastIndexOf('\n', index - 1) + 1;
			if (window.AsSpan(lineStart, index - lineStart).IsWhiteSpace())
			{
				return index;
			}
		}

		return -1;
	}

	// Match spinner text and the counts Claude can leave after a completed foreground turn.
	[GeneratedRegex(@"(?<descr>(?<=[*✢✽✻✳✶]\s*).*?(?=…|\.{3})|[A-Z][a-z\-é]{2,15}in[g'’][ \tA-Za-z()/]*?(?=…|\.{3})"
		+ @"|(?<background>Waiting[ \t]+for[ \t]+\d+[ \t]+(?:background[ \t]+(?:agents?|tasks?)|subagents?)"
		+ @"|\d+[ \t]+\w{4,15}[ \t]+still[ \t]+running))", RegexOptions.IgnoreCase | RegexOptions.RightToLeft)]
	private static partial Regex WorkingRx();

	// "Worked for 2m 30s", "Cooked for 12s", "Sautéed for 3s" - a
	// capitalized past-tense verb followed by a duration. Claude's own idle compaction
	// animates a spinner but completes with "Compacted while idle" instead of a summary.
	[GeneratedRegex(@"(?<descr>[A-Z][a-z\-é]{2,15}ed\sfor\s\d{1,2}[hms])|^[^\S\r\n]*●[^\S\r\n]+(?<descr>" + IdleCompaction + @"),", RegexOptions.Multiline | RegexOptions.RightToLeft)]
	private static partial Regex WorkedForRx();

	[GeneratedRegex(@"(?:[⎿✻]\s*(?<descr>Interrupted|529 Overloaded|API Error|Unable to connect to API)|●\s*(?<descr>API Error:\s*529 Overloaded))", RegexOptions.RightToLeft)]
	private static partial Regex InterruptedRx();

	[GeneratedRegex(@"^●\s+(?<message>.+?)(?=^.*?(?:[A-Z][a-z\-é]{2,15}ed\s+for\s+\d{1,2}[hms]))", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.RightToLeft)]
	private static partial Regex LastMessageRx();

	[GeneratedRegex(@"(?<descr>\b(?:enter:?[ \t]+(?:to[ \t]+)?|return[ \t]+to[ \t]+)select\b)|(?<descr>[√✓✔][ \t]+Submit)|(?<descr>(?<=─{20,}[\s\r\n]+)\[\s*?\]\s*?[\w\d\-]*?(?=[\s\r\n]))", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.RightToLeft)]
	private static partial Regex InputRequestedRx();
}
