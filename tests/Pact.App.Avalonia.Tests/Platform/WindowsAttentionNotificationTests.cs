using Pact.App.Avalonia.Platform;
using Pact.Core.Agents;
using Pact.Core.Projects;
using Pact.Core.Reviews;
using Pact.Core.RootTabs;
using Pact.Core.Sessions;
using Pact.Presentation.Services;
using Pact.Presentation.Services.Reviews;
using Pact.Presentation.ViewModels;
using CommunityToolkit.WinUI.Notifications;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Pact.App.Avalonia.Tests.Platform;

public sealed class WindowsAttentionNotificationTests
{
	[Test]
	public void Review_journal_and_last_turn_are_quiet_until_the_author_finishes_reading_the_result()
	{
		var now = DateTimeOffset.UtcNow;
		WorkspaceViewModel workspace = new(new ProjectRecord("project", "Project", @"C:\repo", now, now, null));
		SessionViewModel author = new(new SessionRecord("author", AgentKind.Pwsh, "Author",
			workspace.RootPath, "pwsh", null, SessionStatus.Running, now, now));
		workspace.Sessions.Add(author);
		using AttentionFeedViewModel feed = new([workspace], new(RootTabsRecord.CreateDefault()), new());
		TerminalTabStatusCoordinator statuses = new(action => action());
		statuses.RegisterSession(author);
		statuses.OnLifecycleChanged(author.Record.Id, SessionStatus.Running, now);
		List<AttentionItem> shown = [];
		using AttentionNotificationList notifications = new((item, _) =>
		{
			shown.Add(item);
			return new Reminder();
		}, ex => Assert.Fail(ex.Message));
		AppearancePreferences preferences = new(AppearanceMode.System) { ShowNotifications = true };
		author.ApplyReviews([new ReviewSummary("review", workspace.Id, author.Record.Id, "reviewer",
			ReviewState.Running, 1, ReviewRole.Author, "log", 1)]);
		statuses.OnUserInput(author.Record.Id, "\r", now.AddSeconds(1), PromptSender.Review);
		author.ApplyReviews([]);
		feed.AddReviewResult(new(workspace.Id, ".pact/reviews/log.md", "Review", ReviewState.MaxIterationsReached));
		statuses.OnScreenSnapshot(author.Record.Id, @"PS C:\repo> ", now.AddSeconds(2));

		author.Indicator.ShouldBe(TerminalTabIndicator.Unread);
		feed.Items.ShouldHaveSingleItem().IsReviewResult.ShouldBeTrue();
		notifications.Update(feed.Items, preferences);
		shown.ShouldBeEmpty();

		statuses.OnUserInput(author.Record.Id, "\r", now.AddSeconds(3));
		statuses.OnScreenSnapshot(author.Record.Id, @"PS C:\repo> ", now.AddSeconds(4));
		notifications.Update(feed.Items, preferences);
		shown.ShouldHaveSingleItem().Target.ShouldBeSameAs(author);
	}

	[Test]
	public void Feed_updates_only_notify_new_events_and_withdraw_resolved_events()
	{
		List<Reminder> shown = [];
		using var notifications = new AttentionNotificationList((_, _) =>
		{
			Reminder reminder = new();
			shown.Add(reminder);
			return reminder;
		}, ex => Assert.Fail(ex.Message));
		AppearancePreferences disabled = new(AppearanceMode.System);
		var enabled = disabled with { ShowNotifications = true };
		AttentionItem question = new(new object(), null, false, "ROOT", "Agent",
			TerminalTabIndicator.InputRequested, "Waiting");
		var second = question with { Target = new object(), Indicator = TerminalTabIndicator.Unread };
		notifications.Update([question], disabled);
		shown.ShouldBeEmpty();
		notifications.Update([question], enabled);
		notifications.Update([question with { Title = "Renamed" }, second], enabled);
		var failure = question with { Indicator = TerminalTabIndicator.Failed };
		notifications.Update([failure, second], enabled);
		shown.Count.ShouldBe(2);
		shown[0].Closed.ShouldBeFalse();

		shown[0].IsOpen = false;
		notifications.Update([failure, second], enabled);
		shown.Count.ShouldBe(2);
		notifications.Update([question, second], enabled);
		shown.Count.ShouldBe(3);
		shown[0].Closed.ShouldBeTrue();

		notifications.Update([second], enabled);
		shown[2].Closed.ShouldBeTrue();
		shown[1].Closed.ShouldBeFalse();
		notifications.Update([second], disabled);
		shown[1].Closed.ShouldBeTrue();
	}

	[Test]
	public void Viewing_a_terminal_withdraws_only_its_reminder_and_does_not_replay_it_on_leave()
	{
		Dictionary<object, List<Reminder>> shown = [];
		using var notifications = new AttentionNotificationList((item, _) =>
		{
			if (!shown.TryGetValue(item.Target, out var reminders))
			{
				shown[item.Target] = reminders = [];
			}
			Reminder reminder = new();
			reminders.Add(reminder);
			return reminder;
		}, ex => Assert.Fail(ex.Message));
		var now = DateTimeOffset.UtcNow;
		SessionViewModel session = new(new SessionRecord(
			"first", AgentKind.Codex, "Agent", @"C:\repo", "codex", null, SessionStatus.Stopped, now, now));
		var preferences = new AppearancePreferences(AppearanceMode.System) { ShowNotifications = true };
		AttentionItem unread = new(session, null, false, "ROOT", "Agent", TerminalTabIndicator.Unread, "Unread");
		var other = unread with { Target = new object() };

		notifications.Update([unread, other], preferences);
		notifications.Update([unread, other], preferences, viewedSession: session);

		shown[session].Single().Closed.ShouldBeTrue();
		shown[other.Target].Single().Closed.ShouldBeFalse();
		notifications.Update([unread, other], preferences);
		shown[session].Count.ShouldBe(1);

		var question = unread with { Indicator = TerminalTabIndicator.InputRequested };
		notifications.Update([question, other], preferences, viewedSession: session);
		notifications.Update([question, other], preferences);
		shown[session].Count.ShouldBe(1);

		notifications.Update([other], preferences);
		notifications.Update([unread, other], preferences);
		shown[session].Count.ShouldBe(2);
		shown[session][1].Closed.ShouldBeFalse();
	}

	[Test, Explicit("Uses the Windows notification service and this test host's app identity.")]
	[Category("NativeIntegration")]
	public void Windows_replaces_a_sessions_reminder_and_discards_only_orphans_in_the_current_profile()
	{
		var group = Guid.NewGuid().ToString("N")[..16];
		var otherGroup = Guid.NewGuid().ToString("N")[..16];
		var history = ToastNotificationManagerCompat.History;
		var notifier = ToastNotificationManagerCompat.CreateToastNotifier();
		var now = DateTimeOffset.UtcNow;
		var record = new SessionRecord("first", AgentKind.Codex, "Agent", @"C:\repo", "codex", null,
			SessionStatus.Running, now, now);
		AttentionItem first = new(new SessionViewModel(record), null, false, "ROOT", "Agent",
			TerminalTabIndicator.Unread, "Unread");
		var firstTag = WindowsAttentionNotification.GetTargetTag(first);
		var secondTag = WindowsAttentionNotification.GetTargetTag(first with
		{
			Target = new SessionViewModel(record with { Id = "second" })
		});
		var legacyId = Guid.NewGuid();
		var legacyTag = legacyId.ToString("N")[..16];
		var currentId = Guid.NewGuid();
		using EventWaitHandle current = new(false, EventResetMode.AutoReset, WindowsNotificationActivation.EventName(currentId));

		try
		{
			Show(Guid.NewGuid(), firstTag, group);
			Assert.That(() => LaunchArguments(firstTag, group).Length, Is.EqualTo(1).After(3000, 50));
			var replacement = first with { Title = "Renamed", Indicator = TerminalTabIndicator.InputRequested };
			var replacementId = Guid.NewGuid();
			Show(replacementId, WindowsAttentionNotification.GetTargetTag(replacement), group);
			Show(currentId, secondTag, group);
			Show(legacyId, legacyTag, group);
			Show(Guid.NewGuid(), firstTag, otherGroup);
			Assert.That(() => history.GetHistory().Count(toast => toast.Group == group), Is.EqualTo(3).After(3000, 50));
			LaunchArguments(firstTag, group).ShouldBe([replacementId.ToString("N")]);

			WindowsAttentionNotification.RemoveOrphans(group);

			Assert.That(() => history.GetHistory().Where(toast => toast.Group == group).Select(toast => toast.Tag).ToArray(),
				Is.EqualTo(new[] { secondTag }).After(3000, 50));
			LaunchArguments(secondTag, group).ShouldBe([currentId.ToString("N")]);
			LaunchArguments(firstTag, otherGroup).Length.ShouldBe(1);

			current.Dispose();
			WindowsAttentionNotification.RemoveOrphans(group);
			Assert.That(() => LaunchArguments(secondTag, group), Is.Empty.After(3000, 50));
		}
		finally
		{
			history.RemoveGroup(group);
			history.RemoveGroup(otherGroup);
		}

		void Show(Guid id, string tag, string toastGroup)
		{
			var document = new XmlDocument();
			document.LoadXml(WindowsAttentionNotification.BuildContent(id, "Pact notification test", "Unread",
				new AppearancePreferences(AppearanceMode.System) { NotificationSoundMode = NotificationSoundMode.Silent }).ToString());
			notifier.Show(new ToastNotification(document)
			{
				Tag = tag,
				Group = toastGroup,
				SuppressPopup = true,
				ExpirationTime = DateTimeOffset.Now.AddMinutes(1)
			});
		}

		string[] LaunchArguments(string tag, string toastGroup)
		{
			return history.GetHistory().Where(toast => toast.Tag == tag && toast.Group == toastGroup)
				.Select(toast => toast.Content.DocumentElement.GetAttribute("launch")).ToArray();
		}
	}

	[TestCase(NotificationBannerMode.WindowsDefault, NotificationSoundMode.Silent)]
	[TestCase(NotificationBannerMode.UntilDismissed, NotificationSoundMode.Windows)]
	[TestCase(NotificationBannerMode.CustomTimeout, NotificationSoundMode.Icq)]
	[TestCase(NotificationBannerMode.WindowsDefault, NotificationSoundMode.Station)]
	public void Reminder_button_and_body_open_the_same_event(NotificationBannerMode mode, NotificationSoundMode sound)
	{
		var id = Guid.NewGuid();
		var xml = WindowsAttentionNotification.BuildContent(id, "App & tools", "Waiting",
			new AppearancePreferences(AppearanceMode.System) { NotificationMode = mode, NotificationSoundMode = sound });
		((string?)xml.Attribute("scenario")).ShouldBe(mode == NotificationBannerMode.WindowsDefault ? null : "reminder");
		((string?)xml.Attribute("launch")).ShouldBe(id.ToString("N"));
		var actions = xml.Descendants("action").ToArray();
		((string?)actions[0].Attribute("arguments")).ShouldBe(id.ToString("N"));
		actions.Length.ShouldBe(mode == NotificationBannerMode.UntilDismissed ? 2 : 1);
		if (mode == NotificationBannerMode.UntilDismissed)
		{
			((string?)actions[1].Attribute("activationType")).ShouldBe("system");
			((string?)actions[1].Attribute("arguments")).ShouldBe("dismiss");
		}
		xml.Descendants("text").First().Value.ShouldBe("App & tools");
		var audio = xml.Element("audio")!;
		if (sound == NotificationSoundMode.Windows)
		{
			((string?)audio.Attribute("src")).ShouldBe("ms-winsoundevent:Notification.Default");
		}
		else
		{
			((string?)audio.Attribute("silent")).ShouldBe("true");
		}
	}

	[Test]
	public void Custom_modes_ship_distinct_wave_files()
	{
		WindowsAttentionNotification.CustomSoundPath(NotificationSoundMode.Windows).ShouldBeNull();
		WindowsAttentionNotification.CustomSoundPath(NotificationSoundMode.Silent).ShouldBeNull();
		var icq = File.ReadAllBytes(WindowsAttentionNotification.CustomSoundPath(NotificationSoundMode.Icq)!);
		var station = File.ReadAllBytes(WindowsAttentionNotification.CustomSoundPath(NotificationSoundMode.Station)!);
		System.Text.Encoding.ASCII.GetString(icq, 8, 4).ShouldBe("WAVE");
		System.Text.Encoding.ASCII.GetString(station, 8, 4).ShouldBe("WAVE");
		station.SequenceEqual(icq).ShouldBeFalse();
	}

	[Test]
	public async Task A_second_notification_leaves_the_current_sound_playing()
	{
		TaskCompletionSource finishStation = new(TaskCreationOptions.RunContinuationsAsynchronously);
		List<string> started = [];
		NotificationSoundPlayer player = new(path =>
		{
			started.Add(path);
			return path == "Station.wav" ? finishStation.Task : Task.CompletedTask;
		});

		var station = player.PlayAsync("Station.wav");
		try
		{
			player.PlayAsync("Icq.wav").IsCompletedSuccessfully.ShouldBeTrue();
			started.ShouldBe(["Station.wav"]);
			station.IsCompleted.ShouldBeFalse();
		}
		finally
		{
			finishStation.SetResult();
			await station;
		}

		await player.PlayAsync("Icq.wav");
		started.ShouldBe(["Station.wav", "Icq.wav"]);
	}

	[Test]
	public void Click_wakes_only_the_owner_of_the_matching_live_event()
	{
		var id = Guid.NewGuid();
		using EventWaitHandle signal = new(false, EventResetMode.AutoReset, WindowsNotificationActivation.EventName(id));
		WindowsNotificationActivation.Signal(Guid.NewGuid().ToString("N"));
		signal.WaitOne(0).ShouldBeFalse();
		WindowsNotificationActivation.Signal(id.ToString("N"));
		signal.WaitOne(0).ShouldBeTrue();
	}

	private sealed class Reminder : IAttentionReminder
	{
		public bool Closed { get; private set; }
		public bool IsOpen { get; set; } = true;
		public void Dispose() => Closed = true;
	}
}
