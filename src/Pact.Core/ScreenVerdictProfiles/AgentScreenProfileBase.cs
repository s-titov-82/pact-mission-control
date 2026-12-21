using System.Text.RegularExpressions;
using Pact.Core.Sessions;

namespace Pact.Core.ScreenVerdictProfiles
{
	/// <summary>
	/// Shared screen-classification algorithm. Subclasses supply only the agent-specific
	/// markers; the anchoring and precedence rules that decide busy versus done live here so
	/// every agent is judged the same way.
	/// </summary>
	public abstract partial class AgentScreenProfileBase : IAgentScreenProfile
	{
		/// <summary>
		/// Characters that mark this agent's idle composer/prompt line. Override
		/// when an agent uses a different glyph (Codex shows no '>' at all).
		/// </summary>
		protected virtual char[] PromptCharacters { get; } = ['>', '›', '❯'];

		/// <summary>
		/// Finds the prompt glyph that anchors the current composer, or -1 when none is visible.
		/// </summary>
		protected virtual int FindPrompt(string window)
		{
			ArgumentNullException.ThrowIfNull(window);
			return window.LastIndexOfAny(PromptCharacters);
		}

		/// <summary>
		/// Markers proving the view is scrolled back. Their presence forces
		/// <see cref="TerminalScreenVerdictState.Unknown"/>, because scrollback shows history rather
		/// than the agent's current state.
		/// </summary>
		protected virtual string[] ScrollMarkers => [];

		/// <summary>
		/// Markers for the session-picker or resume screen, where the agent waits on the user
		/// and is therefore treated as done rather than working.
		/// </summary>
		protected abstract string[] ResumeSessionMarkers { get; }

		/// <summary>
		/// The text the agent shows when it asks the user to trust the folder.
		/// </summary>
		protected abstract string TrustRequestMarker { get; }

		/// <summary>Recognizes a right-pointing selection cursor in the prefix of a known menu option.</summary>
		internal static bool IsMenuCursor(ReadOnlySpan<char> prefix)
		{
			// Terminals may preserve the Unicode text/emoji presentation selector.
			if (prefix.Length == 2 && prefix[1] is '\uFE0E' or '\uFE0F')
			{
				prefix = prefix[..1];
			}
			return prefix is "->" or "=>" || prefix.Length == 1
				&& ">›»❯❱→⇒➔➜➝➞➢➤➡⟶▸▹▶▷►▻".Contains(prefix[0], StringComparison.Ordinal);
		}

		/// <summary>Describes a folder-trust menu on a screen without a current composer.</summary>
		private protected virtual string? DescribeTrustRequest(string screen) =>
			!string.IsNullOrWhiteSpace(TrustRequestMarker) && screen.Contains(TrustRequestMarker, StringComparison.Ordinal)
				? TrustPromptDescription
				: null;

		/// <summary>Matches text shown while the agent is actively working.</summary>
		protected abstract Regex WorkingRegex { get; }

		/// <summary>Matches the completion summary shown after the agent finishes a turn.</summary>
		protected abstract Regex WorkedForRegex { get; }

		/// <summary>Identifies completion markers for background maintenance that should finish quietly.</summary>
		private protected virtual bool IsBackgroundCompletion(string description) => false;

		/// <summary>Recognizes a screen on which the agent waits for a human answer.</summary>
		protected abstract Regex InputRequestedRegex { get; }

		/// <summary>
		/// Finds the most recent human-answer request in <paramref name="scope"/>, returning its
		/// start index and description, or -1 when there is none.
		/// </summary>
		protected virtual (int Index, string Description) FindInputRequest(string scope) =>
			LastMatchIndex(scope, InputRequestedRegex);

		/// <summary>Recognizes an answer control anchored to the current end of the screen.</summary>
		private protected virtual string? DescribeCurrentInputRequest(string screen) => null;

		/// <summary>Recognizes a completion header separated from the current prompt by a long final answer.</summary>
		private protected virtual string? DescribeCompletedReply(string screen, int promptAt) => null;

		/// <summary>
		/// Inspects the prompt tail without exposing its text. Profiles without a readable
		/// composer return null.
		/// </summary>
		protected virtual TerminalPromptEvidence? InspectPrompt(string window, int promptAt) => null;

		/// <summary>Matches the notice shown when the user interrupted a turn, which also ends it.</summary>
		protected abstract Regex InterruptedRegex { get; }

		/// <summary>
		/// Matches the agent's most recent message, capturing it in a group named
		/// <c>message</c>. Profiles without a reliable pattern return no message.
		/// </summary>
		protected virtual Regex? LastMessageRegex => null;

		/// <summary>
		/// Description for a startup folder-trust dialog that Pact can answer with Enter.
		/// Callers key off this constant instead of per-agent wording.
		/// </summary>
		public const string TrustPromptDescription = "Folder trust request";

		/// <summary>A folder-trust menu with the affirmative option selected, handled during reviewer startup.</summary>
		public const string ReviewerTrustPromptDescription = "Reviewer folder trust request";

		/// <summary>A reviewer folder-trust menu that requires moving down to the affirmative option.</summary>
		public const string ReviewerTrustSelectNextDescription = "Reviewer folder trust request (trust option below)";

		/// <inheritdoc />
		public bool ReadsComposer => true;

		/// <inheritdoc />
		public virtual TerminalScreenVerdict Classify(TerminalScreenSnapshot screen)
		{
			ArgumentNullException.ThrowIfNull(screen);
			var markers = ComposerPromptCharacters;
			if (markers.Length == 0 || screen.Columns == 0)
			{
				return Classify(screen.Text);
			}
			var (prompt, end) = AgentComposerInspector.FindFrame(screen, markers, ComposerIsBordered);
			var workText = screen.Text;
			if (prompt >= 0)
			{
				// Exclude editable content from work regexes, including quoted markers.
				workText = TerminalScreenSnapshot.FromRows(screen.Rows[..prompt], screen.Columns, screen.Stable).Text + "\n" + screen.Rows[prompt].Text.TrimStart()[0];
			}
			var verdict = Classify(workText, currentComposer: prompt >= 0);
			if (prompt < 0 && AgentComposerInspector.HasCurrentSelection(screen, markers))
			{
				return verdict with
				{
					State = TerminalScreenVerdictState.InputRequested,
					IsWaitingForBackground = false,
					Description = verdict.State == TerminalScreenVerdictState.InputRequested ? verdict.Description : "Awaiting selection",
					PromptIsEmpty = null,
					PromptEvidence = null
				};
			}
			if (prompt >= 0 && verdict.State != TerminalScreenVerdictState.InputRequested)
			{
				var status = prompt - 1;
				if (status >= 0 && AgentComposerInspector.IsRule(screen.Rows[status].Text))
				{
					status--;
				}
				if (status >= 0)
				{
					var statusText = screen.Rows[status].Text.Trim();
					var spinner = statusText.Length > 0 && "•*✢✳✶✻✽".Contains(statusText[0], StringComparison.Ordinal);
					var hint = TerminalHints.Interrupt().IsMatch(statusText)
						|| screen.Rows.Skip(end + 1).Any(row => TerminalHints.Interrupt().IsMatch(row.Text));
					if (spinner && hint)
					{
						verdict = verdict with { State = TerminalScreenVerdictState.Busy, Description = statusText, IsWaitingForBackground = false };
					}
				}
			}
			var evidence = verdict.State == TerminalScreenVerdictState.InputRequested
				? null : AgentComposerInspector.Inspect(screen, markers, ComposerIsBordered, ComposerChromeLabels);
			return verdict with { PromptIsEmpty = evidence?.IsEmpty, PromptEvidence = evidence };
		}

		/// <inheritdoc />
		public TerminalCellPosition? FindDraftEnd(TerminalScreenSnapshot screen)
		{
			ArgumentNullException.ThrowIfNull(screen);
			return ComposerPromptCharacters.Length == 0 || screen.Columns == 0
				? null
				: AgentComposerInspector.FindDraftEnd(screen, ComposerPromptCharacters, ComposerIsBordered, ComposerChromeLabels);
		}

		/// <summary>Glyphs that can start the provider's current composer row; empty disables styled composer inspection.</summary>
		protected virtual string ComposerPromptCharacters => string.Empty;
		/// <summary>Whether matching horizontal rules enclose the composer.</summary>
		protected virtual bool ComposerIsBordered => false;
		/// <summary>Provider-owned labels excluded from editable input by exact match.</summary>
		protected virtual IReadOnlyList<string> ComposerChromeLabels => [];

		/// <inheritdoc />
		public TerminalScreenVerdict Classify(string screen) => Classify(screen, currentComposer: false);

		private TerminalScreenVerdict Classify(string screen, bool currentComposer)
		{
			ArgumentNullException.ThrowIfNull(screen);

			if (TerminalHints.Scrollback().IsMatch(screen)
				|| ScrollMarkers.Any(marker => screen.Contains(marker, StringComparison.OrdinalIgnoreCase)))
			{
				return new(TerminalScreenVerdictState.Unknown, "Scrolled");
			}

			if (!currentComposer && DescribeTrustRequest(screen) is { } trustRequest)
			{
				return new(TerminalScreenVerdictState.InputRequested, trustRequest);
			}

			if (!currentComposer && ResumeSessionMarkers.Length > 0 && ResumeSessionMarkers.Any(marker => screen.Contains(marker, StringComparison.OrdinalIgnoreCase)))
			{
				return new(TerminalScreenVerdictState.InputRequested, "Resuming selector");
			}

			if (DescribeCurrentInputRequest(screen) is { } currentInputRequest)
			{
				return new(TerminalScreenVerdictState.InputRequested, currentInputRequest);
			}

			var window = screen.Length <= 3000 ? screen : screen[^3000..];
			var promptAt = FindPrompt(window);

			// When the idle composer is visible, only the text right above it
			// counts: the transcript can quote stale busy/done markers from
			// earlier turns, and the marker closest to the prompt wins. When no
			// composer is visible at all (Codex hides it while working), there
			// is no anchor to narrow against, so the whole captured window is
			// searched instead - this is also what a bare marker string with no
			// surrounding chrome (as used by plumbing-level tests) needs.
			var scope = promptAt >= 0
				? window[Math.Max(0, promptAt - 1000)..(promptAt + 1)]
				: window;

			var promptEvidence = promptAt >= 0 ? InspectPrompt(window, promptAt) : null;
			var promptIsEmpty = promptEvidence?.IsEmpty;

			if (string.IsNullOrWhiteSpace(scope))
			{
				return new(
					TerminalScreenVerdictState.Unknown,
					string.Empty,
					string.Empty,
					promptIsEmpty,
					promptEvidence);
			}

			var lastMessage = ExtractLastMessage(scope);
			var work = WorkingRegex.Match(scope);
			var (inputRequestAt, inputRequestDescr) = FindInputRequest(scope);
			var (workedForAt, workedForDescr) = LastMatchIndex(scope, WorkedForRegex);
			var (interruptedAt, interruptedDescr) = LastMatchIndex(scope, InterruptedRegex);
			var (doneAt, doneDescr) = workedForAt > interruptedAt ? (workedForAt, workedForDescr) : (interruptedAt, interruptedDescr);

			if (!work.Success && doneAt < 0 && inputRequestAt < 0)
			{
				var completion = promptAt >= 0
					? DescribeCompletedReply(screen, screen.Length - window.Length + promptAt)
					: null;
				return new(
					completion is null ? TerminalScreenVerdictState.Unknown : TerminalScreenVerdictState.Done,
					completion ?? string.Empty,
					lastMessage,
					promptIsEmpty,
					promptEvidence);
			}

			return work.Success && work.Index > doneAt && work.Index > inputRequestAt
				? new(TerminalScreenVerdictState.Busy, work.Groups["descr"].Value, lastMessage, promptIsEmpty, promptEvidence)
				{
					IsWaitingForBackground = work.Groups["background"].Success
				}
				: inputRequestAt > doneAt
				? new(TerminalScreenVerdictState.InputRequested, inputRequestDescr, lastMessage, promptIsEmpty, promptEvidence)
				: new(
					TerminalScreenVerdictState.Done,
					doneDescr,
					lastMessage,
					promptIsEmpty,
					promptEvidence)
				{
					IsBackgroundCompletion = IsBackgroundCompletion(doneDescr)
				};
		}

		private string ExtractLastMessage(string scope)
		{
			if (LastMessageRegex is not { } regex)
			{
				return string.Empty;
			}

			var match = regex.Match(scope);
			return match.Success ? match.Groups["message"].Value.Trim() : string.Empty;
		}

		/// <summary>
		/// Returns the start index and <c>descr</c> group of the first match of
		/// <paramref name="regex"/>, which for a right-to-left pattern is the last one in the text.
		/// </summary>
		protected static (int pos, string descr) LastMatchIndex(string text, Regex regex)
		{
			ArgumentNullException.ThrowIfNull(text);
			ArgumentNullException.ThrowIfNull(regex);
			var match = regex.Match(text);
			return match.Success ? (match.Index, match.Groups["descr"].Value) : (-1, string.Empty);
		}
	}
}
