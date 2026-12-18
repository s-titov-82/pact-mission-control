using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pact.Core.Agents;

namespace Pact.Infrastructure.SubscriptionUsage;
/// <summary>
/// Reads subscription usage from what each agent leaves on this machine: Codex from its session
/// files, Claude from its statusline input or by running its usage command.
/// </summary>
public sealed partial class LocalSubscriptionUsageReader : ISubscriptionUsageReader
{
	private const int CodexCandidateFileCount = 10;
	private const int CodexTailBytes = 1024 * 1024;
	private static readonly Regex ClaudeCurrentSessionRegex = MyRegex();
	private static readonly Regex ClaudeCurrentWeekRegex = MyRegex1();
	private static readonly Regex ClaudeFableWeekRegex = CreateClaudeFableWeekRegex();
	private static readonly CodexLimitPropertyNames CodexSessionFileLimitNames =
		new("used_percent", "resets_at", "window_minutes");
	private static readonly CodexLimitPropertyNames CodexApiLimitNames =
		new("usedPercent", "resetsAt", "windowDurationMins");
	private readonly Lock _codexApiGate = new();
	private readonly Dictionary<string, CodexApiCacheEntry> _codexApiCache = new(StringComparer.Ordinal);
	private readonly string _codexSessionsDirectory;
	private readonly string _claudeStatuslineInputPath;
	private readonly IClaudeUsageCommandRunner _claudeUsageCommandRunner;
	private readonly ICodexUsageApiClient _codexUsageApiClient;
	private readonly TimeProvider _timeProvider;
	private bool UseInheritedHomes { get; init; }

	/// <summary>
	/// How old Codex session-file figures may be before Codex itself is asked for live limits.
	/// </summary>
	public static readonly TimeSpan CodexSessionFreshness = TimeSpan.FromMinutes(10);

	/// <summary>
	/// Shortest interval between two live Codex usage requests, which each cost a process
	/// launch and a network round trip.
	/// </summary>
	public static readonly TimeSpan CodexApiRefreshInterval = TimeSpan.FromMinutes(10);

	/// <summary>
	/// Creates a reader over the given agent data locations, running Claude's usage command and
	/// Codex's app server through PowerShell.
	/// </summary>
	public LocalSubscriptionUsageReader(
		string codexSessionsDirectory,
		string claudeStatuslineInputPath)
		: this(codexSessionsDirectory, claudeStatuslineInputPath, new PowerShellClaudeUsageCommandRunner())
	{
	}

	/// <summary>
	/// Creates a reader with an injectable usage-command runner, for tests that must not launch
	/// a process.
	/// </summary>
	public LocalSubscriptionUsageReader(
		string codexSessionsDirectory,
		string claudeStatuslineInputPath,
		IClaudeUsageCommandRunner claudeUsageCommandRunner)
		: this(
			codexSessionsDirectory,
			claudeStatuslineInputPath,
			claudeUsageCommandRunner,
			new PowerShellCodexUsageApiClient(),
			TimeProvider.System)
	{
	}

	/// <summary>
	/// Creates a reader with injectable agent clients and clock, for tests that must not launch
	/// a process or wait for real time to pass.
	/// </summary>
	public LocalSubscriptionUsageReader(
		string codexSessionsDirectory,
		string claudeStatuslineInputPath,
		IClaudeUsageCommandRunner claudeUsageCommandRunner,
		ICodexUsageApiClient codexUsageApiClient,
		TimeProvider timeProvider)
	{
		ArgumentNullException.ThrowIfNull(codexUsageApiClient);
		ArgumentNullException.ThrowIfNull(timeProvider);

		_codexSessionsDirectory = codexSessionsDirectory;
		_claudeStatuslineInputPath = claudeStatuslineInputPath;
		_claudeUsageCommandRunner = claudeUsageCommandRunner;
		_codexUsageApiClient = codexUsageApiClient;
		_timeProvider = timeProvider;
	}

	private sealed class CodexApiCacheEntry(AgentProfileRecord profile)
	{
		public AgentProfileRecord Profile { get; } = profile;

		public SubscriptionUsageSnapshot? Snapshot { get; set; }

		public DateTimeOffset? AttemptedAt { get; set; }

		public string? FailureMessage { get; set; }
	}

	private readonly record struct CodexLimitPropertyNames(
		string UsedPercent,
		string ResetsAt,
		string WindowMinutes);

	/// <summary>
	/// Creates a reader pointed at the current user's agent data under their profile directory.
	/// </summary>
	public static LocalSubscriptionUsageReader ForCurrentUser()
	{
		var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		return new LocalSubscriptionUsageReader(
			Path.Combine(userProfile, ".codex", "sessions"),
			Path.Combine(userProfile, ".claude", "statusline-input.json"))
		{ UseInheritedHomes = true };
	}

	/// <inheritdoc />
	public async Task<SubscriptionUsageSnapshot> ReadAsync(
		AgentProfileRecord profile,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(profile);

		try
		{
			var directory = profile.NativeConfigDirectory;
			if (string.IsNullOrWhiteSpace(directory) && UseInheritedHomes && profile.Kind is AgentKind.Codex or AgentKind.Claude)
			{
				directory = Environment.GetEnvironmentVariable(profile.Kind == AgentKind.Codex ? "CODEX_HOME" : "CLAUDE_CONFIG_DIR");
			}

			if (!string.IsNullOrWhiteSpace(directory) && !Path.IsPathFullyQualified(directory))
			{
				return CreateUnavailable(profile, "The native configuration directory must be absolute.");
			}

			profile = profile with { NativeConfigDirectory = string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory) };
			return profile.Kind switch
			{
				AgentKind.Codex => await ReadCodexAsync(profile, cancellationToken).ConfigureAwait(false),
				AgentKind.Claude => await ReadClaudeAsync(profile, cancellationToken).ConfigureAwait(false),
				AgentKind.Agy => await ReadAgyAsync(profile, cancellationToken).ConfigureAwait(false),
				_ => CreateUnavailable(profile, "Unsupported profile")
			};
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return new SubscriptionUsageSnapshot(
				profile.Id,
				profile.DisplayName,
				profile.Kind,
				SubscriptionUsageState.Failed,
				FiveHour: null,
				Weekly: null,
				ex.Message,
				RawResponseText: null,
				ErrorDetailsText: ex.Message,
				DateTimeOffset.UtcNow);
		}
	}

	private async Task<SubscriptionUsageSnapshot> ReadClaudeAsync(
		AgentProfileRecord profile,
		CancellationToken cancellationToken)
	{
		var commandName = GetCommandName(profile.CommandTemplate);
		if (!string.IsNullOrWhiteSpace(commandName))
		{
			return await ReadClaudeUsageCommandAsync(profile, commandName, cancellationToken)
				.ConfigureAwait(false);
		}

		var statuslineInputPath = ResolveClaudeStatuslineInputPath(profile);
		if (statuslineInputPath is null)
		{
			return CreateUnavailable(profile, "No Claude usage data");
		}

		await using var stream = OpenClaudeStatuslineInput(statuslineInputPath);
		using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
		var rawJson = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(rawJson);
		}
		catch (JsonException ex)
		{
			return CreateFailed(
				profile,
				"Claude statusline JSON could not be parsed",
				rawJson,
				ex.Message,
				File.GetLastWriteTimeUtc(statuslineInputPath));
		}

		using (document)
		{
			if (!document.RootElement.TryGetProperty("rate_limits", out var rateLimits))
			{
				return CreateUnavailable(
					profile,
					"No Claude rate limits",
					rawJson,
					"No Claude rate limits");
			}

			return CreateReady(
				profile,
				ReadLimit(rateLimits, "five_hour", "used_percentage"),
				ReadLimit(rateLimits, "seven_day", "used_percentage"),
				File.GetLastWriteTimeUtc(statuslineInputPath),
				rawJson);
		}
	}

	internal static FileStream OpenClaudeStatuslineInput(string path) => new FileStream(
			path,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete,
			bufferSize: 4096,
			FileOptions.Asynchronous | FileOptions.SequentialScan);

	private async Task<SubscriptionUsageSnapshot> ReadClaudeUsageCommandAsync(
		AgentProfileRecord profile,
		string commandName,
		CancellationToken cancellationToken)
	{
		var result = await _claudeUsageCommandRunner.RunAsync(commandName, profile.NativeConfigDirectory, cancellationToken)
			.ConfigureAwait(false);
		var rawResponse = BuildClaudeRawResponse(result.StandardOutput, result.StandardError);
		if (!result.Succeeded)
		{
			return CreateFailed(
				profile,
				"Claude usage command failed",
				rawResponse,
				result.FailureMessage ?? "Claude usage command failed.",
				result.UpdatedAt);
		}

		var parsed = TryParseClaudeUsageOutput(
			profile,
			rawResponse ?? string.Empty,
			result.UpdatedAt,
			rawResponse);
		return parsed ?? CreateFailed(
			profile,
			"Claude usage response was not recognized",
			rawResponse,
			"Unable to parse Claude usage response.",
			result.UpdatedAt);
	}

	private static SubscriptionUsageSnapshot? TryParseClaudeUsageOutput(
		AgentProfileRecord profile,
		string output,
		DateTimeOffset updatedAt,
		string? rawResponse)
	{
		var session = ClaudeCurrentSessionRegex.Match(output);
		var week = ClaudeCurrentWeekRegex.Match(output);
		var fableWeek = ClaudeFableWeekRegex.Match(output);
		if (!session.Success && !week.Success && !fableWeek.Success)
		{
			return null;
		}

		return CreateReady(
			profile,
			ReadClaudeUsageLimit(session, updatedAt),
			ReadClaudeUsageLimit(week, updatedAt),
			updatedAt,
			rawResponse,
			ReadClaudeUsageLimit(fableWeek, updatedAt));
	}

	private static string? BuildClaudeRawResponse(string standardOutput, string standardError)
	{
		var output = standardOutput.Trim();
		var error = standardError.Trim();
		if (output.Length == 0 && error.Length == 0)
		{
			return null;
		}

		if (error.Length == 0)
		{
			return output;
		}

		var errorSection = $"[stderr]{Environment.NewLine}{error}";
		return output.Length == 0
			? errorSection
			: $"{output}{Environment.NewLine}{Environment.NewLine}{errorSection}";
	}

	private static SubscriptionLimitSnapshot? ReadClaudeUsageLimit(Match match, DateTimeOffset now)
	{
		if (!match.Success
			|| !int.TryParse(match.Groups["used"].Value, CultureInfo.InvariantCulture, out var usedPercent))
		{
			return null;
		}

		var resetsAt = ParseClaudeUsageResetAt(match.Groups["reset"].Value, now);
		return new SubscriptionLimitSnapshot(Math.Clamp(usedPercent, 0, 100), resetsAt);
	}

	private static DateTimeOffset? ParseClaudeUsageResetAt(string value, DateTimeOffset now)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return null;
		}

		var resetText = value.Trim();
		var timezoneStart = resetText.IndexOf(" (", StringComparison.Ordinal);
		if (timezoneStart >= 0)
		{
			resetText = resetText[..timezoneStart].TrimEnd();
		}

		var localNow = now.ToLocalTime();
		var resetTextWithYear = $"{resetText}, {localNow.Year}";
		string[] formats =
		[
			"MMM d, h:mmtt, yyyy",
			"MMM d, htt, yyyy",
			"MMM d, h:mm tt, yyyy",
			"MMM d, h tt, yyyy",
			"MMM d, H:mm, yyyy",
			"MMM d, H, yyyy"
		];

		if (!DateTime.TryParseExact(
				resetTextWithYear,
				formats,
				CultureInfo.InvariantCulture,
				DateTimeStyles.AllowWhiteSpaces,
				out var parsedLocal))
		{
			return null;
		}

		DateTimeOffset candidate = new(DateTime.SpecifyKind(parsedLocal, DateTimeKind.Local));
		if (candidate < localNow.AddDays(-1))
		{
			candidate = candidate.AddYears(1);
		}

		return candidate.ToUniversalTime();
	}

	private string? ResolveClaudeStatuslineInputPath(AgentProfileRecord profile)
	{
		if (profile.NativeConfigDirectory is { } directory)
		{
			var path = Path.Combine(directory, "statusline-input.json");
			return File.Exists(path) ? path : null;
		}

		var defaultCommandName = GetCommandName(profile.CommandTemplate);
		var rootDirectory = Directory.GetParent(Path.GetDirectoryName(_claudeStatuslineInputPath) ?? string.Empty)
			?.FullName;

		if (!string.IsNullOrWhiteSpace(rootDirectory)
			&& !string.Equals(defaultCommandName, "claude", StringComparison.OrdinalIgnoreCase))
		{
			foreach (var candidate in GetProfileClaudeStatuslineCandidates(rootDirectory, profile, defaultCommandName))
			{
				if (File.Exists(candidate))
				{
					return candidate;
				}
			}

			return null;
		}

		return File.Exists(_claudeStatuslineInputPath)
			? _claudeStatuslineInputPath
			: null;
	}

	private static IEnumerable<string> GetProfileClaudeStatuslineCandidates(
		string rootDirectory,
		AgentProfileRecord profile,
		string commandName)
	{
		string[] profileDirectoryNames =
		[
			$".{profile.Id}",
			$".{commandName}"
		];

		return profileDirectoryNames
			.Where(name => !string.IsNullOrWhiteSpace(name))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Select(name => Path.Combine(rootDirectory, name, "statusline-input.json"));
	}

	private static string GetCommandName(string commandTemplate)
	{
		var trimmed = commandTemplate.Trim();
		if (trimmed.Length > 1 && trimmed[0] == '&' && char.IsWhiteSpace(trimmed[1]))
		{
			trimmed = trimmed[1..].TrimStart();
		}

		if (string.IsNullOrWhiteSpace(trimmed))
		{
			return string.Empty;
		}

		if (trimmed[0] is '"' or '\'')
		{
			var end = trimmed.IndexOf(trimmed[0], 1);
			return end < 0 ? string.Empty : trimmed[1..end];
		}

		var separatorIndex = trimmed.IndexOfAny([' ', '\t']);
		return separatorIndex < 0
			? trimmed
			: trimmed[..separatorIndex];
	}

	/// <summary>
	/// Reads Codex usage from its session files, and falls back to asking Codex itself once
	/// those figures age past <see cref="CodexSessionFreshness"/> - which they do whenever no
	/// Codex session has run recently.
	/// </summary>
	/// <remarks>
	/// A live read is attempted at most once per <see cref="CodexApiRefreshInterval"/>, and its
	/// answer is retained so the faster refresh loop keeps showing it. When the live read fails
	/// the last known figures stay on screen, carrying the failure as a warning rather than
	/// blanking the row.
	/// </remarks>
	private async Task<SubscriptionUsageSnapshot> ReadCodexAsync(
		AgentProfileRecord profile,
		CancellationToken cancellationToken)
	{
		var fromSessions = await ReadCodexSessionFilesAsync(profile, cancellationToken)
			.ConfigureAwait(false);
		var now = _timeProvider.GetUtcNow();
		SubscriptionUsageSnapshot? cached;
		DateTimeOffset? attemptedAt;
		string? failureMessage;
		CodexApiCacheEntry entry;
		lock (_codexApiGate)
		{
			entry = GetCodexApiCacheEntryUnsafe(profile);
			cached = WithProfileName(entry.Snapshot, profile.DisplayName);
			attemptedAt = entry.AttemptedAt;
			failureMessage = entry.FailureMessage;
		}

		var best = PickFresher(fromSessions, cached);
		if (IsFresh(best, now))
		{
			return best!;
		}

		if (attemptedAt is null || now - attemptedAt.Value >= CodexApiRefreshInterval)
		{
			var live = await ReadCodexUsageApiAsync(profile, now, cancellationToken)
				.ConfigureAwait(false);
			lock (_codexApiGate)
			{
				entry.AttemptedAt = now;
				entry.FailureMessage = live.Snapshot is null ? live.FailureMessage : null;
				if (live.Snapshot is not null)
				{
					entry.Snapshot = live.Snapshot;
				}

				cached = WithProfileName(entry.Snapshot, profile.DisplayName);
			}

			if (live.Snapshot is not null)
			{
				return live.Snapshot;
			}

			failureMessage = live.FailureMessage;
			best = PickFresher(fromSessions, cached);
		}

		return WithLiveReadWarning(best ?? fromSessions, failureMessage);
	}

	private CodexApiCacheEntry GetCodexApiCacheEntryUnsafe(AgentProfileRecord profile)
	{
		if (!_codexApiCache.TryGetValue(profile.Id, out var entry)
			|| entry.Profile.CommandTemplate != profile.CommandTemplate
			|| !string.Equals(entry.Profile.NativeConfigDirectory, profile.NativeConfigDirectory, StringComparison.OrdinalIgnoreCase))
		{
			entry = new CodexApiCacheEntry(profile);
			_codexApiCache[profile.Id] = entry;
		}

		return entry;
	}

	private static SubscriptionUsageSnapshot? WithProfileName(SubscriptionUsageSnapshot? snapshot, string name) =>
		snapshot is null || snapshot.ProfileName == name ? snapshot : snapshot with { ProfileName = name };

	private static bool IsFresh(SubscriptionUsageSnapshot? snapshot, DateTimeOffset now) =>
		snapshot is { State: SubscriptionUsageState.Ready }
		&& now - snapshot.UpdatedAt <= CodexSessionFreshness;

	private static SubscriptionUsageSnapshot? PickFresher(
		SubscriptionUsageSnapshot? first,
		SubscriptionUsageSnapshot? second)
	{
		if (first is not { State: SubscriptionUsageState.Ready })
		{
			return second is { State: SubscriptionUsageState.Ready } ? second : null;
		}

		if (second is not { State: SubscriptionUsageState.Ready })
		{
			return first;
		}

		return second.UpdatedAt > first.UpdatedAt ? second : first;
	}

	// The figures are still worth showing when the live read fails; the warning is what tells
	// the user they are no longer current.
	private static SubscriptionUsageSnapshot WithLiveReadWarning(
		SubscriptionUsageSnapshot snapshot,
		string? failureMessage)
	{
		if (string.IsNullOrWhiteSpace(failureMessage)
			|| snapshot.State != SubscriptionUsageState.Ready)
		{
			return snapshot;
		}

		var localUpdatedAt = snapshot.UpdatedAt.ToLocalTime();
		return snapshot with
		{
			ErrorDetailsText =
				$"Live Codex usage is unavailable: {failureMessage} "
				+ $"Showing figures from {localUpdatedAt:dd.MM HH:mm}."
		};
	}

	private async Task<(SubscriptionUsageSnapshot? Snapshot, string? FailureMessage)> ReadCodexUsageApiAsync(
		AgentProfileRecord profile,
		DateTimeOffset now,
		CancellationToken cancellationToken)
	{
		var commandName = GetCommandName(profile.CommandTemplate);
		if (string.IsNullOrWhiteSpace(commandName))
		{
			return (null, "The profile has no Codex command to ask.");
		}

		var result = await _codexUsageApiClient
			.ReadRateLimitsAsync(commandName, profile.NativeConfigDirectory, cancellationToken)
			.ConfigureAwait(false);
		if (!result.Succeeded)
		{
			return (null, result.FailureMessage ?? "Codex usage request failed.");
		}

		var parsed = TryParseCodexUsageApiResponse(profile, result.ResponseJson, now);
		return parsed is null
			? (null, "Codex returned no recognizable rate limits.")
			: (parsed, null);
	}

	private static SubscriptionUsageSnapshot? TryParseCodexUsageApiResponse(
		AgentProfileRecord profile,
		string responseJson,
		DateTimeOffset now)
	{
		if (string.IsNullOrWhiteSpace(responseJson))
		{
			return null;
		}

		JsonElement rateLimits;
		try
		{
			using var document = JsonDocument.Parse(responseJson);
			if (document.RootElement.ValueKind != JsonValueKind.Object
				|| !document.RootElement.TryGetProperty("result", out var result)
				|| result.ValueKind != JsonValueKind.Object
				|| !result.TryGetProperty("rateLimits", out var limits)
				|| limits.ValueKind != JsonValueKind.Object)
			{
				return null;
			}

			rateLimits = limits.Clone();
		}
		catch (JsonException)
		{
			return null;
		}

		SubscriptionLimitSnapshot? fiveHour = null;
		SubscriptionLimitSnapshot? weekly = null;
		ReadCodexLimit(rateLimits, "primary", CodexApiLimitNames, isLegacyFiveHour: true, ref fiveHour, ref weekly);
		ReadCodexLimit(rateLimits, "secondary", CodexApiLimitNames, isLegacyFiveHour: false, ref fiveHour, ref weekly);
		return fiveHour is null && weekly is null
			? null
			: CreateReady(profile, fiveHour, weekly, now, responseJson);
	}

	private async Task<SubscriptionUsageSnapshot> ReadCodexSessionFilesAsync(
		AgentProfileRecord profile,
		CancellationToken cancellationToken)
	{
		// A wrapper can choose another account. Its live response identifies that account when no home was supplied.
		if (profile.NativeConfigDirectory is null &&
			!string.Equals(Path.GetFileNameWithoutExtension(GetCommandName(profile.CommandTemplate)), "codex", StringComparison.OrdinalIgnoreCase))
		{
			return CreateUnavailable(profile, "No Codex session data for this command");
		}

		var directory = profile.NativeConfigDirectory is { } home ? Path.Combine(home, "sessions") : _codexSessionsDirectory;
		if (!Directory.Exists(directory))
		{
			return CreateUnavailable(profile, "No Codex session data");
		}

		// Resumed sessions append to their original dated file, so recency comes from write
		// times. DirectoryInfo enumeration fills them from the directory listing itself instead
		// of opening every session file.
		var files = new DirectoryInfo(directory)
			.EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
			.OrderByDescending(file => file.LastWriteTimeUtc)
			.Take(CodexCandidateFileCount)
			.Select(file => file.FullName);

		foreach (var file in files)
		{
			var snapshot = await TryReadCodexFileAsync(
					profile,
					file,
					cancellationToken)
				.ConfigureAwait(false);
			if (snapshot is not null)
			{
				return snapshot;
			}
		}

		return CreateUnavailable(profile, "No Codex rate limits");
	}

	private static async Task<SubscriptionUsageSnapshot?> TryReadCodexFileAsync(
		AgentProfileRecord profile,
		string path,
		CancellationToken cancellationToken)
	{
		SubscriptionLimitSnapshot? fiveHour = null;
		SubscriptionLimitSnapshot? weekly = null;

		await using var stream = File.Open(
			path,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete);
		var buffer = new byte[Math.Min(CodexTailBytes, checked((int)Math.Min(stream.Length, int.MaxValue)))];
		stream.Seek(-buffer.Length, SeekOrigin.End);
		await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);

		foreach (var line in Encoding.UTF8.GetString(buffer).Split(
			['\r', '\n'],
			StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(line))
			{
				continue;
			}

			try
			{
				using var document = JsonDocument.Parse(line);
				if (document.RootElement.ValueKind != JsonValueKind.Object
					|| !document.RootElement.TryGetProperty("payload", out var payload)
					|| payload.ValueKind != JsonValueKind.Object
					|| !payload.TryGetProperty("type", out var type)
					|| !string.Equals(type.GetString(), "token_count", StringComparison.Ordinal)
					|| !payload.TryGetProperty("rate_limits", out var rateLimits))
				{
					continue;
				}

				ReadCodexLimit(
					rateLimits,
					"primary",
					CodexSessionFileLimitNames,
					isLegacyFiveHour: true,
					ref fiveHour,
					ref weekly);
				ReadCodexLimit(
					rateLimits,
					"secondary",
					CodexSessionFileLimitNames,
					isLegacyFiveHour: false,
					ref fiveHour,
					ref weekly);
			}
			catch (JsonException)
			{
				continue;
			}
		}

		return fiveHour is null && weekly is null
			? null
			: CreateReady(profile, fiveHour, weekly, File.GetLastWriteTimeUtc(path));
	}

	private static void ReadCodexLimit(
		JsonElement rateLimits,
		string propertyName,
		CodexLimitPropertyNames names,
		bool isLegacyFiveHour,
		ref SubscriptionLimitSnapshot? fiveHour,
		ref SubscriptionLimitSnapshot? weekly)
	{
		var snapshot = ReadLimit(rateLimits, propertyName, names.UsedPercent, names.ResetsAt);
		if (snapshot is null
			|| !rateLimits.TryGetProperty(propertyName, out var limit)
			|| limit.ValueKind != JsonValueKind.Object)
		{
			return;
		}

		int? windowMinutes = limit.TryGetProperty(names.WindowMinutes, out var window)
			&& window.ValueKind == JsonValueKind.Number
			&& window.TryGetInt32(out var parsedWindow)
				? parsedWindow
				: null;
		if (windowMinutes >= 24 * 60)
		{
			weekly = snapshot;
		}
		else if (windowMinutes is > 0)
		{
			fiveHour = snapshot;
		}
		else if (isLegacyFiveHour)
		{
			fiveHour = snapshot;
		}
		else
		{
			weekly = snapshot;
		}
	}

	private static SubscriptionLimitSnapshot? ReadLimit(
		JsonElement parent,
		string propertyName,
		string usedPercentPropertyName,
		string resetsAtPropertyName = "resets_at")
	{
		if (parent.ValueKind != JsonValueKind.Object
			|| !parent.TryGetProperty(propertyName, out var limit)
			|| limit.ValueKind != JsonValueKind.Object
			|| !limit.TryGetProperty(usedPercentPropertyName, out var usedPercentElement)
			|| !TryReadPercent(usedPercentElement, out var usedPercent))
		{
			return null;
		}

		DateTimeOffset? resetsAt = null;
		if (limit.TryGetProperty(resetsAtPropertyName, out var resetsAtElement)
			&& resetsAtElement.ValueKind == JsonValueKind.Number
			&& resetsAtElement.TryGetInt64(out var unixSeconds))
		{
			resetsAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
		}

		return new SubscriptionLimitSnapshot(usedPercent, resetsAt);
	}

	private static bool TryReadPercent(JsonElement element, out int percent)
	{
		switch (element.ValueKind)
		{
			case JsonValueKind.Number when element.TryGetInt32(out var intValue):
				percent = Math.Clamp(intValue, 0, 100);
				return true;
			case JsonValueKind.Number when element.TryGetDouble(out var doubleValue):
				percent = Math.Clamp((int)Math.Round(doubleValue), 0, 100);
				return true;
			default:
				percent = 0;
				return false;
		}
	}

	private static SubscriptionUsageSnapshot CreateReady(
		AgentProfileRecord profile,
		SubscriptionLimitSnapshot? fiveHour,
		SubscriptionLimitSnapshot? weekly,
		DateTimeOffset sourceUpdatedAt,
		string? rawResponseText = null,
		SubscriptionLimitSnapshot? fableWeekly = null)
	{
		var localUpdatedAt = sourceUpdatedAt.ToLocalTime();
		return new SubscriptionUsageSnapshot(
			profile.Id,
			profile.DisplayName,
			profile.Kind,
			SubscriptionUsageState.Ready,
			fiveHour,
			weekly,
			$"Updated {localUpdatedAt:dd.MM HH:mm}",
			rawResponseText,
			ErrorDetailsText: null,
			sourceUpdatedAt,
			fableWeekly);
	}

	private static SubscriptionUsageSnapshot CreateUnavailable(
		AgentProfileRecord profile,
		string statusText,
		string? rawResponseText = null,
		string? errorDetailsText = null) => new SubscriptionUsageSnapshot(
			profile.Id,
			profile.DisplayName,
			profile.Kind,
			SubscriptionUsageState.Unavailable,
			FiveHour: null,
			Weekly: null,
			statusText,
			rawResponseText,
			errorDetailsText ?? statusText,
			DateTimeOffset.UtcNow);

	private static SubscriptionUsageSnapshot CreateFailed(
		AgentProfileRecord profile,
		string statusText,
		string? rawResponseText,
		string errorDetailsText,
		DateTimeOffset updatedAt) => new SubscriptionUsageSnapshot(
			profile.Id,
			profile.DisplayName,
			profile.Kind,
			SubscriptionUsageState.Failed,
			FiveHour: null,
			Weekly: null,
			statusText,
			rawResponseText,
			errorDetailsText,
			updatedAt);
	[GeneratedRegex(@"^\s*Current session:\s+(?<used>\d+)% used(?:\s+·\s+resets\s+(?<reset>.+))?\s*$", RegexOptions.Multiline | RegexOptions.Compiled | RegexOptions.CultureInvariant)]
	private static partial Regex MyRegex();
	[GeneratedRegex(@"^\s*Current week \(all models\):\s+(?<used>\d+)% used(?:\s+·\s+resets\s+(?<reset>.+))?\s*$", RegexOptions.Multiline | RegexOptions.Compiled | RegexOptions.CultureInvariant)]
	private static partial Regex MyRegex1();

	[GeneratedRegex(@"^\s*Current week \(Fable\):\s+(?<used>\d+)% used(?:\s+·\s+resets\s+(?<reset>.+))?\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
	private static partial Regex CreateClaudeFableWeekRegex();
}
