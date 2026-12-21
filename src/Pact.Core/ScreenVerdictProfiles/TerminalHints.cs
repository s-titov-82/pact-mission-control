using System.Text.RegularExpressions;

namespace Pact.Core.ScreenVerdictProfiles;

/// <summary>Keyboard legends shared by the terminal clients. Never normalize the transcript or draft.</summary>
internal static partial class TerminalHints
{
	internal const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline;
	internal const RegexOptions MenuOptions = Options | RegexOptions.NonBacktracking;
	internal const string Enter = @"\b(?:enter|return):?[ \t]+(?:to[ \t]+)?";
	internal const string Escape = @"\besc(?:ape)?:?[ \t]+(?:to[ \t]+)?";
	internal const string Separator = @"\s*[·•|]\s*";
	// Allow additional shortcuts, but never consume a new option or unrelated line after a trust dialog.
	internal const string ExtraKeys = "(?:" + Separator
		+ @"(?:\^[a-z]|(?:ctrl|alt|shift)[+-]\w{1,10}|F\d{1,2}|tab|\?)[ \t]+[\p{L}][\p{L} -]{0,32}){0,4}";
	internal const string TrustFolder = @"Yes,?[ \t]+I[ \t]+trust[ \t]+this[ \t]+folder";
	internal const string Exit = @"No,?[ \t]+exit";

	[GeneratedRegex(@"\bJump[ \t]+to[ \t]+(?:the[ \t]+)?bottom[ \t]*\((?:ctrl|control)[ \t]*[+-][ \t]*end\)", Options)]
	internal static partial Regex Scrollback();

	[GeneratedRegex(Escape + @"(?:interrupt|stop)\b", Options)]
	internal static partial Regex Interrupt();

	[GeneratedRegex(Escape + @"cancel\b", Options)]
	internal static partial Regex Cancel();

	[GeneratedRegex(Enter + @"(?:confirm|select|submit)\b|" + Escape + @"(?:cancel|(?:go[ \t]+)?back)\b", Options)]
	internal static partial Regex Selection();
}
