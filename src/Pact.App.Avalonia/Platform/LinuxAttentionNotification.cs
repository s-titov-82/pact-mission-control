using Avalonia.Threading;
using Tmds.DBus.Protocol;

namespace Pact.App.Avalonia.Platform;

/// <summary>Routes a freedesktop notification to its live target on the UI thread.</summary>
internal sealed class LinuxAttentionNotification : IAttentionReminder
{
	private const string Service = "org.freedesktop.Notifications";
	private const string PathName = "/org/freedesktop/Notifications";
	private readonly Action<Exception> _report;
	private IDisposable? _actions;
	private IDisposable? _closed;
	private uint _id;
	private List<(uint Id, Action Handle)>? _pending;

	internal LinuxAttentionNotification(string title, string body, AppearancePreferences preferences,
		Action open, Action<Exception> report)
	{
		_report = report;
		_ = ShowAsync(title, body, preferences, open);
	}

	/// <inheritdoc />
	public bool IsOpen { get; private set; } = true;

	private async Task ShowAsync(string title, string body, AppearancePreferences preferences, Action open)
	{
		try
		{
			_actions = await WatchAsync("ActionInvoked", open);
			if (IsOpen)
			{
				_closed = await WatchAsync("NotificationClosed", () =>
				{
					_id = 0;
					Dispose();
				});
			}
			if (IsOpen)
			{
				_pending = [];
				_id = await DBusConnection.Session.CallMethodAsync(Notify(title, body, preferences),
					static (message, _) => message.GetBodyReader().ReadUInt32());
				foreach (var signal in _pending)
				{
					if (IsOpen && signal.Id == _id)
					{
						signal.Handle();
					}
				}
			}
		}
		catch (Exception ex)
		{
			if (IsOpen)
			{
				Dispose();
				_report(ex);
			}
		}
		finally
		{
			// A tab can be viewed while the bus is still allocating its notification ID.
			_pending = null;
			if (!IsOpen)
			{
				Dispose();
			}
		}
	}

	private async Task<IDisposable> WatchAsync(string member, Action handle)
	{
		var rule = new MatchRule
		{
			Type = MessageType.Signal,
			Sender = Service,
			Interface = Service,
			Path = PathName,
			Member = member
		};
		return await DBusConnection.Session.AddMatchAsync(rule,
			static (message, _) => message.GetBodyReader().ReadUInt32(),
			signal =>
			{
				if (signal.HasValue)
				{
					var id = signal.Value;
					Dispatcher.UIThread.Post(() =>
					{
						if (IsOpen && id != 0 && _pending is { Count: < 128 } && _id == 0)
						{
							_pending.Add((id, handle));
						}
						else if (IsOpen && _id == id && id != 0)
						{
							handle();
						}
					});
				}
			}, emitOnCapturedContext: false);
	}

	internal static int TimeoutMilliseconds(AppearancePreferences preferences) => preferences.NotificationMode switch
	{
		NotificationBannerMode.UntilDismissed => 0,
		NotificationBannerMode.CustomTimeout => Math.Clamp(preferences.NotificationSeconds, 1, 3600) * 1000,
		_ => -1
	};

	internal static Dictionary<string, VariantValue> SoundHints(NotificationSoundMode mode) => mode switch
	{
		NotificationSoundMode.Silent => new() { ["suppress-sound"] = true },
		NotificationSoundMode.Icq or NotificationSoundMode.Station => new()
		{
			["sound-file"] = Path.Combine(AppContext.BaseDirectory, "Assets", "NotificationSounds",
				mode == NotificationSoundMode.Icq ? "Icq.wav" : "Station.wav")
		},
		_ => new() { ["sound-name"] = "message-new-instant" }
	};

	private static MessageBuffer Notify(string title, string body, AppearancePreferences preferences)
	{
		using var writer = DBusConnection.Session.GetMessageWriter();
		writer.WriteMethodCallHeader(destination: Service, path: PathName, @interface: Service,
			member: "Notify", signature: "susssasa{sv}i");
		writer.WriteString("Pact");
		writer.WriteUInt32(0);
		writer.WriteString("utilities-terminal");
		writer.WriteString(title);
		writer.WriteString(body);
		writer.WriteArray(new[] { "default", "Open Pact" });
		writer.WriteDictionary(SoundHints(preferences.NotificationSoundMode));
		writer.WriteInt32(TimeoutMilliseconds(preferences));
		return writer.CreateMessage();
	}

	/// <inheritdoc />
	public void Dispose()
	{
		IsOpen = false;
		_actions?.Dispose();
		_actions = null;
		_closed?.Dispose();
		_closed = null;
		if (_id != 0)
		{
			_ = CloseAsync(_id);
			_id = 0;
		}
	}

	private async Task CloseAsync(uint id)
	{
		try
		{
			MessageBuffer request;
			using (var writer = DBusConnection.Session.GetMessageWriter())
			{
				writer.WriteMethodCallHeader(destination: Service, path: PathName, @interface: Service,
					member: "CloseNotification", signature: "u");
				writer.WriteUInt32(id);
				request = writer.CreateMessage();
			}
			await DBusConnection.Session.CallMethodAsync(request);
		}
		catch (DBusErrorReplyException ex) when (ex.ErrorName is
			"org.freedesktop.DBus.Error.InvalidArgs" or "org.freedesktop.Notifications.Error.InvalidId")
		{
			// The daemon already expired the notification.
		}
		catch (Exception ex)
		{
			_report(ex);
		}
	}
}
