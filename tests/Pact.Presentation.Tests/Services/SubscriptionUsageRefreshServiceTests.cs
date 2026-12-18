using System.Collections.ObjectModel;
using Pact.Core.Agents;
using Pact.Presentation.Services;

namespace Pact.Presentation.Tests.Services;

public sealed class SubscriptionUsageRefreshServiceTests
{
	[Test]
	public async Task Agy_discards_usage_when_profiles_are_replaced_during_the_read()
	{
		AgentProfileRecord profile = new("agy", AgentKind.Agy, "Agy", "agy", null, "pwsh");
		ObservableCollection<SubscriptionUsageRow> rows = new();
		DeferredReader reader = new();
		var refresh = new SubscriptionUsageRefreshService(reader).RefreshAsync([profile], rows, default);
		await reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
		rows.Clear();
		var replacement = new SubscriptionUsageRow(profile with { CommandTemplate = "agy-work" });
		rows.Add(replacement);
		rows.Add(new SubscriptionUsageRow(profile with { Id = "other" }));
		reader.Result.SetResult(Pact.Infrastructure.SubscriptionUsage.LocalSubscriptionUsageReader.ParseAgyUsage(profile, """
			{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
			  {"name":"Gemini","buckets":[{"window":"5h","remaining_fraction":0.95}]}]}}}
			"""));
		await refresh;
		rows.Count.ShouldBe(2);
		replacement.FiveHour.ShouldBeNull();
		replacement.ProfileName.ShouldBe("Agy");
	}

	[Test]
	public async Task Agy_keeps_model_families_separate_and_retains_limits_on_a_failed_refresh()
	{
		AgentProfileRecord profile = new("agy", AgentKind.Agy, "Agy", "agy", null, "pwsh");
		ObservableCollection<SubscriptionUsageRow> rows = new(SubscriptionUsageRows.CreatePendingRows([profile]));
		rows.Count.ShouldBe(1);
		var snapshot = Pact.Infrastructure.SubscriptionUsage.LocalSubscriptionUsageReader.ParseAgyUsage(profile, """
			{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
			  {"name":"Missing buckets"}, null,
			  {"name":"Gemini","buckets":[{"window":"5h","remaining_fraction":0.95,"reset_time":"2099-01-02T03:04:05Z"}]},
			  {"name":"Claude and GPT","buckets":[{},{"remaining_fraction":1},{"window":"weekly","remaining_fraction":0.04},
			  {"window":"5h","remaining_fraction":0,"disabled":true}]}
			]}}}
			""");
		DeferredReader reader = new();
		reader.Result.SetResult(snapshot);
		await new SubscriptionUsageRefreshService(reader).RefreshAsync([profile], rows, default);
		rows.Count.ShouldBe(2);
		rows[0].ProfileName.ShouldContain("Gemini");
		rows[0].FiveHour!.RemainingPercent.ShouldBe(95);
		rows[0].FiveHour!.ResetsAt.ShouldBe(new DateTimeOffset(2099, 1, 2, 3, 4, 5, TimeSpan.Zero));
		rows[1].FiveHour.ShouldBeNull();
		rows[1].Weekly!.RemainingPercent.ShouldBe(4);
		rows[1].IsNearLimit.ShouldBeTrue();
		await new SubscriptionUsageRefreshService(new CapturingReader()).RefreshAsync([profile], rows, default);
		rows[1].ProfileName.ShouldContain("Claude and GPT");
		rows[1].Weekly!.RemainingPercent.ShouldBe(4);
		rows[1].State.ShouldBe(SubscriptionUsageState.Unavailable);
		var changed = profile with { CommandTemplate = "agy-work" };
		await new SubscriptionUsageRefreshService(new CapturingReader()).RefreshAsync([changed], rows, default);
		rows.Single().ProfileName.ShouldBe("Agy");
		rows.Single().FiveHour.ShouldBeNull();
	}

	[Test]
	public async Task Changed_home_clears_the_previous_accounts_numbers_when_the_new_account_is_unavailable()
	{
		AgentProfileRecord original = new("work", AgentKind.Codex, "Work", "codex", null, "pwsh");
		var oldRow = new SubscriptionUsageRow(original).Apply(new SubscriptionUsageSnapshot(original.Id,
			original.DisplayName, original.Kind, SubscriptionUsageState.Ready, new SubscriptionLimitSnapshot(95, null),
			null, "Ready", null, null, DateTimeOffset.UtcNow));
		ObservableCollection<SubscriptionUsageRow> rows = [oldRow];
		var updated = original with { NativeConfigDirectory = Path.Combine(Path.GetTempPath(), "another-account") };
		await new SubscriptionUsageRefreshService(new CapturingReader()).RefreshAsync([updated], rows, CancellationToken.None);
		var row = rows.Single();
		row.ProfileId.ShouldBe(original.Id);
		row.State.ShouldBe(SubscriptionUsageState.Unavailable);
		row.FiveHour.ShouldBeNull();
		row.IsNearLimit.ShouldBeFalse();
	}

	[Test]
	public async Task Renaming_updates_the_bound_row_without_blank_usage_while_the_reader_is_pending()
	{
		AgentProfileRecord profile = new("codex", AgentKind.Codex, "Work", "codex", null, "pwsh");
		SubscriptionLimitSnapshot limit = new(68, null);
		SubscriptionUsageSnapshot snapshot = new(profile.Id, profile.DisplayName, profile.Kind,
			SubscriptionUsageState.Ready, limit, null, "Ready", null, null, DateTimeOffset.UtcNow);
		var row = new SubscriptionUsageRow(profile).Apply(snapshot);
		ObservableCollection<SubscriptionUsageRow> rows = [row];
		DeferredReader reader = new();
		var renamed = profile with { DisplayName = "Renamed" };
		var refresh = new SubscriptionUsageRefreshService(reader).RefreshAsync([renamed], rows, CancellationToken.None);
		try
		{
			(await reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(renamed);
			rows.ShouldHaveSingleItem().ShouldBeSameAs(row);
			row.ProfileName.ShouldBe("Renamed");
			row.State.ShouldBe(SubscriptionUsageState.Ready);
			row.FiveHour.ShouldBe(limit);
		}
		finally
		{
			reader.Result.TrySetResult(snapshot with { ProfileName = "Renamed" });
			await refresh;
		}
	}

	[Test]
	public async Task RefreshAsync_reads_usage_outside_the_callers_synchronization_context()
	{
		CapturingReader reader = new();
		SubscriptionUsageRefreshService service = new(reader);
		AgentProfileRecord profile = new("codex", AgentKind.Codex, "Codex", "codex", null, "pwsh");
		ObservableCollection<SubscriptionUsageRow> rows = [];
		var previous = SynchronizationContext.Current;
		SynchronizationContext callerContext = new();
		SynchronizationContext.SetSynchronizationContext(callerContext);
		try
		{
			await service.RefreshAsync([profile], rows, CancellationToken.None);
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext(previous);
		}

		reader.ReadCount.ShouldBe(1);
		reader.ContextDuringRead.ShouldNotBeSameAs(callerContext);
		rows.Single().ProfileId.ShouldBe("codex");
	}

	private sealed class DeferredReader : ISubscriptionUsageReader
	{
		public TaskCompletionSource<AgentProfileRecord> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource<SubscriptionUsageSnapshot> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public Task<SubscriptionUsageSnapshot> ReadAsync(AgentProfileRecord profile, CancellationToken cancellationToken)
		{
			Started.SetResult(profile);
			return Result.Task;
		}
	}

	private sealed class CapturingReader : ISubscriptionUsageReader
	{
		public int ReadCount { get; private set; }

		public SynchronizationContext? ContextDuringRead { get; private set; }

		public Task<SubscriptionUsageSnapshot> ReadAsync(
			AgentProfileRecord profile,
			CancellationToken cancellationToken)
		{
			ReadCount++;
			ContextDuringRead = SynchronizationContext.Current;
			return Task.FromResult(new SubscriptionUsageSnapshot(
				profile.Id,
				profile.DisplayName,
				profile.Kind,
				SubscriptionUsageState.Unavailable,
				null,
				null,
				"No data",
				null,
				null,
				DateTimeOffset.UnixEpoch));
		}
	}
}
