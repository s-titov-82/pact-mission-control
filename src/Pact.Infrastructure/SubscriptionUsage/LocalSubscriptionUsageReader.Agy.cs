using System.Text.Json;
using Pact.Core.Agents;
using Pact.Infrastructure.Platform;
using Pact.Infrastructure.Skills;

namespace Pact.Infrastructure.SubscriptionUsage;

public sealed partial class LocalSubscriptionUsageReader
{
	private static async Task<SubscriptionUsageSnapshot> ReadAgyAsync(AgentProfileRecord profile, CancellationToken token)
	{
		if (!SkillActivationService.MatchesNativeExecutable(profile) || profile.NativeConfigDirectory is not null)
		{
			return CreateUnavailable(profile, "Usage requires the default agy profile.");
		}
		var executable = SkillActivationService.NativeExecutable(profile);
		if (!Path.IsPathFullyQualified(executable) || !Path.GetFileName(executable).Equals("agy.exe", StringComparison.OrdinalIgnoreCase))
		{
			executable = "agy.exe";
		}
		var output = await AgyCli.ReadAsync("usage --json", token, executable).ConfigureAwait(false);
		return ParseAgyUsage(profile, output);
	}

	internal static SubscriptionUsageSnapshot ParseAgyUsage(AgentProfileRecord profile, string? output)
	{
		var unavailable = CreateUnavailable(profile, "No Antigravity quota data. Check agy usage --json.");
		if (string.IsNullOrWhiteSpace(output))
		{
			return unavailable;
		}
		List<SubscriptionUsageGroup> groups = [];
		try
		{
			using var json = JsonDocument.Parse(output);
			var root = json.RootElement;
			var command = root.GetProperty("command");
			if (root.GetProperty("status").GetString() != "SUCCESS" || command.GetProperty("name").GetString() != "usage")
			{
				return unavailable;
			}
			foreach (var group in command.GetProperty("data").GetProperty("groups").EnumerateArray())
			{
				if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("name", out var label)
					|| label.ValueKind != JsonValueKind.String || label.GetString()?.Trim() is not { Length: > 0 and <= 100 } name
					|| name.Any(char.IsControl) || !group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
				{
					continue;
				}
				SubscriptionLimitSnapshot? fiveHour = null, weekly = null;
				foreach (var bucket in buckets.EnumerateArray())
				{
					if (bucket.ValueKind != JsonValueKind.Object || !bucket.TryGetProperty("window", out var window)
						|| window.ValueKind != JsonValueKind.String
						|| bucket.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True
						|| !bucket.TryGetProperty("remaining_fraction", out var fraction) || fraction.ValueKind != JsonValueKind.Number
						|| !fraction.TryGetDouble(out var remaining) || remaining is < 0 or > 1)
					{
						continue;
					}
					DateTimeOffset? reset = bucket.TryGetProperty("reset_time", out var value) && value.ValueKind == JsonValueKind.String
						&& value.TryGetDateTimeOffset(out var timestamp) && timestamp > DateTimeOffset.UnixEpoch ? timestamp : null;
					var limit = new SubscriptionLimitSnapshot(100 - (int)Math.Round(remaining * 100), reset);
					switch (window.GetString())
					{
						case "5h":
							fiveHour = limit;
							break;
						case "weekly":
							weekly = limit;
							break;
					}
				}
				if (fiveHour is not null || weekly is not null)
				{
					groups.Add(new(name, fiveHour, weekly));
				}
			}
		}
		catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
		{
			return unavailable;
		}
		return groups.Count == 0 ? unavailable : new SubscriptionUsageSnapshot(profile.Id, profile.DisplayName,
			profile.Kind, SubscriptionUsageState.Ready, groups[0].FiveHour, groups[0].Weekly,
			"Antigravity usage", null, null, DateTimeOffset.UtcNow)
		{ Groups = groups };
	}
}
