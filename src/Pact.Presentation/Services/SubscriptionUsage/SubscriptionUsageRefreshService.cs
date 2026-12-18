using System.Collections.ObjectModel;
using Pact.Core.Agents;

namespace Pact.Presentation.Services;
/// <summary>
/// Refreshes the usage rows shown in the subscription panel.
/// </summary>
public sealed class SubscriptionUsageRefreshService
{
	private readonly ISubscriptionUsageReader _reader;

	/// <summary>Creates a refresh service over <paramref name="reader"/>.</summary>
	public SubscriptionUsageRefreshService(ISubscriptionUsageReader reader)
	{
		_reader = reader;
	}

	/// <summary>
	/// Refreshes usage, retaining the existing row on a display-name change.
	/// </summary>
	/// <remarks>
	/// Creates rows for new profiles, clears prior account data when the profile configuration
	/// changes, and removes rows for profiles no longer present.
	/// </remarks>
	public async Task RefreshAsync(
		IEnumerable<AgentProfileRecord> profiles,
		ObservableCollection<SubscriptionUsageRow> rows,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(profiles);
		ArgumentNullException.ThrowIfNull(rows);
		var usageProfiles = profiles
			.Where(profile => profile.Kind is AgentKind.Codex or AgentKind.Claude or AgentKind.Agy)
			.ToArray();

		foreach (var profile in usageProfiles)
		{
			var row = rows.FirstOrDefault(item => item.ProfileId == profile.Id);
			if (row is null)
			{
				row = new SubscriptionUsageRow(profile);
				rows.Add(row);
			}
			else if (row.Profile with { DisplayName = profile.DisplayName } != profile)
			{
				var index = rows.IndexOf(row);
				foreach (var extra in rows.Where(item => item.ProfileId == profile.Id && item != row).ToArray())
				{
					rows.Remove(extra);
				}
				row = new SubscriptionUsageRow(profile);
				rows[index] = row;
			}
			else
			{
				foreach (var item in rows.Where(item => item.ProfileId == profile.Id))
				{
					item.UpdateDisplayName(profile.DisplayName);
				}
			}

			// Readers walk agent data on disk and start helper processes synchronously before
			// their first await; the rows stay bound to the caller's context.
			var before = rows.ToArray();
			var snapshot = await Task.Run(
				() => _reader.ReadAsync(profile, cancellationToken),
				cancellationToken);
			// A profile edit can replace the collection contents while the CLI runs.
			if (!rows.SequenceEqual(before) || row.Profile != profile)
			{
				return;
			}
			if (profile.Kind != AgentKind.Agy)
			{
				row.Apply(snapshot);
				continue;
			}

			// A single agy invocation returns independent limits for each model family.
			var existing = rows.Where(item => item.ProfileId == profile.Id).ToArray();
			if (snapshot.Groups.Count == 0)
			{
				foreach (var item in existing)
				{
					item.UpdateDisplayName(profile.DisplayName);
					item.Apply(snapshot);
				}
				continue;
			}
			for (var i = 0; i < snapshot.Groups.Count; i++)
			{
				var group = snapshot.Groups[i];
				var item = i < existing.Length ? existing[i] : new SubscriptionUsageRow(profile);
				if (i >= existing.Length)
				{
					rows.Insert(rows.IndexOf(row) + i, item);
				}
				item.UpdateDisplayName(profile.DisplayName);
				item.Apply(snapshot with { FiveHour = group.FiveHour, Weekly = group.Weekly, StatusText = $"{profile.DisplayName} · {group.Name}" },
					DateTimeOffset.UtcNow, group.Name);
			}
			foreach (var extra in existing.Skip(snapshot.Groups.Count))
			{
				rows.Remove(extra);
			}
		}

		var activeProfileIds = usageProfiles
			.Select(profile => profile.Id)
			.ToHashSet(StringComparer.Ordinal);

		for (var index = rows.Count - 1; index >= 0; index--)
		{
			if (!activeProfileIds.Contains(rows[index].ProfileId))
			{
				rows.RemoveAt(index);
			}
		}
	}
}
