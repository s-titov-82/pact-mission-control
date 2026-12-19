using Pact.App.Avalonia.Platform;

namespace Pact.App.Avalonia.Tests.Platform;

public sealed class LinuxAttentionNotificationTests
{
	[TestCase(NotificationBannerMode.WindowsDefault, -1)]
	[TestCase(NotificationBannerMode.UntilDismissed, 0)]
	[TestCase(NotificationBannerMode.CustomTimeout, 17000)]
	public void MapsDurationToFreedesktopTimeout(NotificationBannerMode mode, int expected)
	{
		AppearancePreferences preferences = new(AppearanceMode.System) { NotificationMode = mode, NotificationSeconds = 17 };
		LinuxAttentionNotification.TimeoutMilliseconds(preferences).ShouldBe(expected);
	}

	[TestCase(NotificationSoundMode.Silent, "suppress-sound")]
	[TestCase(NotificationSoundMode.Windows, "sound-name")]
	[TestCase(NotificationSoundMode.Icq, "sound-file")]
	[TestCase(NotificationSoundMode.Station, "sound-file")]
	public void SendsOneSoundPreference(NotificationSoundMode mode, string hint)
	{
		LinuxAttentionNotification.SoundHints(mode).Keys.ShouldHaveSingleItem().ShouldBe(hint);
	}
}
