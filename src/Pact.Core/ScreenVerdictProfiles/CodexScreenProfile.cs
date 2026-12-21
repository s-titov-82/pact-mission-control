using System.Text.RegularExpressions;

namespace Pact.Core.ScreenVerdictProfiles;

/// <summary>
/// Recognizes Codex's interrupt hint and completion summaries in stable screens. The start
/// banner counts as a completion, so a fresh or cleared session reads as idle.
/// </summary>
public sealed partial class CodexScreenProfile : AgentScreenProfileBase
{
	/// <summary>
	/// Gets the stateless Codex screen classifier.
	/// </summary>
	public static readonly CodexScreenProfile Instance = new();

	private CodexScreenProfile()
	{
	}

	/// <inheritdoc />
	protected override string ComposerPromptCharacters => "›";

	/// <inheritdoc />
	protected override string[] ResumeSessionMarkers => ["Resume a previous session", "Resume a previous conversation"];

	/// <inheritdoc />
	protected override string TrustRequestMarker => "Do you trust the contents of this directory?";

	/// <inheritdoc />
	private protected override string? DescribeTrustRequest(string screen)
	{
		if (!screen.Contains("trust", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}
		var menu = FolderAccessMenuRx().Match(screen);
		if (!menu.Success)
		{
			return base.DescribeTrustRequest(screen) is not null || UnrecognizedTrustMenuRx().IsMatch(screen)
				? "Folder access selection" : null;
		}

		var header = screen.AsSpan(0, menu.Index);
		if (!IsMenuCursor(menu.Groups["trust"].ValueSpan) || menu.Groups["cancelSelected"].Length != 0
			|| !header.Contains("Trust this folder?", StringComparison.OrdinalIgnoreCase))
		{
			return "Folder access selection";
		}

		if (menu.Groups["quit"].Success && menu.Groups["quitKey"].Success)
		{
			// Only reviewers may accept unfamiliar status text after the startup controls.
			return KnownStartupSuffixRx().IsMatch(screen.AsSpan(menu.Index + menu.Length))
				? TrustPromptDescription : ReviewerTrustPromptDescription;
		}
		// Codex reuses this menu when opening a folder from the agent center.
		return menu.Groups["back"].Success && menu.Groups["backKey"].Success
			&& header.Contains("Folder access", StringComparison.OrdinalIgnoreCase)
			? ReviewerTrustPromptDescription : "Folder access selection";
	}

	private const string TrustChoice = @"^[ \t]*(?<trust>\S*)[ \t]*1[.)][ \t]+Trust[ \t]+and[ \t]+continue[ \t]*\r?\n";

	// A changed choice or footer still blocks delivery. It is never enough to authorize Enter.
	[GeneratedRegex(TrustChoice + @"[ \t]*\S*[ \t]*2[.)][^\r\n]*\r?\n\s*" + TerminalHints.Enter
		+ @"continue[^\r\n]*(?:\r?\n[ \t]*[·•|][^\r\n]*){0,2}\s*\z", TerminalHints.MenuOptions)]
	private static partial Regex UnrecognizedTrustMenuRx();

	[GeneratedRegex(TrustChoice
		+ @"[ \t]*(?<cancelSelected>\S*)[ \t]*2[.)][ \t]+(?:(?<quit>Quit)|(?<back>Back to Agent Command Center))[ \t]*\r?\n"
		+ @"\s*" + TerminalHints.Enter + @"continue(?: and create sandbox)?" + TerminalHints.Separator
		+ TerminalHints.Escape + @"(?:(?<quitKey>quit)|(?<backKey>(?:go[ \t]+)?back))\b", TerminalHints.MenuOptions)]
	private static partial Regex FolderAccessMenuRx();

	[GeneratedRegex(@"\A" + TerminalHints.ExtraKeys + @"\s*\z", TerminalHints.MenuOptions)]
	private static partial Regex KnownStartupSuffixRx();

	/// <inheritdoc />
	protected override Regex InterruptedRegex => InterruptedRx();

	/// <inheritdoc />
	protected override Regex WorkingRegex => WorkingRx();

	/// <inheritdoc />
	protected override Regex WorkedForRegex => WorkedForRx();

	/// <inheritdoc />
	protected override Regex LastMessageRegex => LastMessageRx();

	/// <inheritdoc />
	protected override Regex InputRequestedRegex => InputRequestedRx();

	[GeneratedRegex(@"(?<descr>Working)[ \t]*\([ \t]*\d+[hms]", RegexOptions.IgnoreCase | RegexOptions.RightToLeft)]
	private static partial Regex WorkingRx();

	[GeneratedRegex(@"(?<descr>Worked[ \t]+for[ \t]+\d+[hms])|\s─{25,}\s|(?<descr>Run /usage to use one)|>_\s+OpenAI\s+Codex\s+\(v", RegexOptions.RightToLeft | RegexOptions.IgnoreCase)]
	private static partial Regex WorkedForRx();

	/// <inheritdoc />
	private protected override string? DescribeCompletedReply(string screen, int promptAt)
	{
		if (screen[promptAt] != '›')
		{
			return null;
		}

		var lineStart = screen.LastIndexOf('\n', promptAt) + 1;
		if (!screen.AsSpan(lineStart, promptAt - lineStart).IsWhiteSpace())
		{
			return null;
		}

		// Codex can put its entire final answer below the timestamped header. Search
		// the visible transcript backwards, stopping at a newer user turn.
		var boundary = ReplyBoundaryRx().Match(screen, 0, lineStart);
		return boundary.Groups["descr"].Success ? boundary.Groups["descr"].Value : null;
	}

	[GeneratedRegex(@"^[ \t]*(?:›|(?:[^\w\s][ \t]+)?(?<descr>Worked[ \t]+for[ \t]+\d+[hms])(?:[ \t]+\d+[hms])*"
		+ @"[ \t]+[•·|][ \t]+\d{1,2}:\d{2}(?:[ \t]*[ap]m)?[ \t]*\r?\n\s*•[ \t]+)", TerminalHints.Options | RegexOptions.RightToLeft)]
	private static partial Regex ReplyBoundaryRx();

	[GeneratedRegex(@"■\sConversation\sinterrupted|■ request timed out|To continue this session, run", RegexOptions.RightToLeft)]
	private static partial Regex InterruptedRx();

	[GeneratedRegex(@"^•\s+(?<message>.+?)(?=^[\s─]*?(?:Worked\s+for\s+\d|─{25,}))", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.RightToLeft)]
	private static partial Regex LastMessageRx();

	/// <inheritdoc />
	protected override (int Index, string Description) FindInputRequest(string scope)
	{
		ArgumentNullException.ThrowIfNull(scope);
		var (index, description) = LastMatchIndex(scope, InputRequestedRx());

		// A structured question counts once any prompt glyph follows it. Checking the glyph
		// separately keeps the search anchored on the rare header: a right-to-left pattern that
		// ends in a glyph is retried from every '>' on screen, which is quadratic on code output.
		Match? question = null;
		for (var match = QuestionHeaderRx().Match(scope); match.Success; match = match.NextMatch())
		{
			var tail = scope.AsSpan(match.Index + match.Length);
			if (tail.IndexOfAny(PromptCharacters) >= 0 || SubmitAnswerRx().IsMatch(tail))
			{
				question = match;
			}
		}

		return question is not null && question.Index > index
			? (question.Index, question.Groups["descr"].Value.TrimEnd())
			: (index, description);
	}

	private const string Progress = @"[ \t]+\d+(?:[ \t]*/[ \t]*|[ \t]+of[ \t]+)\d+";

	[GeneratedRegex(TerminalHints.Enter + @"submit answer\b", TerminalHints.MenuOptions)]
	private static partial Regex SubmitAnswerRx();

	[GeneratedRegex(@"•\s+(?<descr>[^\r\n]*?).*?\?\s*?[>›❯]", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.RightToLeft)]
	private static partial Regex InputRequestedRx();

	[GeneratedRegex(@"Question" + Progress + @"[^\r\n]*[\r\n]\s*(?<descr>[^\r\n]*)", RegexOptions.IgnoreCase)]
	private static partial Regex QuestionHeaderRx();

	/// <inheritdoc />
	private protected override string? DescribeCurrentInputRequest(string screen)
	{
		// A long editable queue can place its header well above the transcript search window.
		const int maxQueueCharacters = 16_384;
		var queueScope = screen.Length <= maxQueueCharacters ? screen : screen[^maxQueueCharacters..];
		var field = ApprovalFieldRx().Match(queueScope);
		if (field.Success)
		{
			return field.Groups["descr"].Value.TrimEnd();
		}
		var queued = QueuedQuestionRx().Match(queueScope);
		return queued.Success ? queued.Groups["descr"].Value : null;
	}

	// Codex's MCP consent form has no bullet or Question header. Only a live
	// submit/cancel footer distinguishes the form from an earlier transcript.
	[GeneratedRegex(@"^[ \t]*Field" + Progress + @"[ \t]*\r?\n\s*(?<descr>[^\r\n]+)"
		+ @"(?:\r?\n[^\r\n]*){1,32}\r?\n[ \t]*" + TerminalHints.Enter + @"submit(?:\s+|" + TerminalHints.Separator + ")"
		+ TerminalHints.Escape + @"cancel(?:[ \t]*[·•|][^\r\n]+)?\s*\z", TerminalHints.Options | RegexOptions.NonBacktracking)]
	private static partial Regex ApprovalFieldRx();

	// Async questions can remain collapsed above the composer while Codex is working.
	// Match the live queue and its answer hint next to the composer. The working line can
	// appear after the queue while the answer is still pending.
	[GeneratedRegex(@"^[ \t]*(?:•[ \t]+)?Queued[ \t]+follow[- ]up[ \t]+inputs?[ \t]*:?[ \t]*\r?\n"
		+ @"(?:[ \t]*↳[^\r\n]*\r?\n)*"
		+ @"[ \t]*\?[ \t]+(?<descr>[1-9]\d* questions?)(?:[ \t]*[•·|][ \t]*|[ \t]*\r?\n[ \t]*|[ \t]+)"
		+ @"[^\r\n]{1,60}?[ \t]+to answer[ \t)]*(?:\s+•[ \t]+Working[ \t]+\([^\r\n]*\))?\s*(?:›\s*)?\z",
		RegexOptions.IgnoreCase | RegexOptions.Multiline)]
	private static partial Regex QueuedQuestionRx();

}
