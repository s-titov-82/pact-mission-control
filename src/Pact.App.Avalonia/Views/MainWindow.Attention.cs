using Avalonia;
using Avalonia.Controls;
using Pact.App.Avalonia.Platform;
using Pact.Presentation.Services;
using Pact.Presentation.Services.Reviews;
using Pact.Presentation.ViewModels;
using Pact.App.Avalonia.Controllers;
using Pact.Core.Sessions;
using System.ComponentModel;
#if WINDOWS
using System.Security.Cryptography;
using System.Text;
#endif

namespace Pact.App.Avalonia.Views;

internal sealed partial class MainWindow
{
	private bool _hasTaskbarCompletionAttention;
	private AttentionNotificationList? _notifications;
	private SessionViewModel? _notificationViewedSession;
#if WINDOWS
	private string? _notificationGroup;
	private bool _notificationHistoryChecked;
#endif

	private void WireNotifications(string profileRoot)
	{
		var feed = EngineProbeController.ViewModel.Attention;
#if WINDOWS
		var group = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileRoot.ToUpperInvariant())))[..16];
		_notificationGroup = group;
#endif
		_notifications = new AttentionNotificationList((item, preferences) =>
		{
			var reason = item.Indicator switch
			{
				TerminalTabIndicator.InputRequested => "Waiting for your answer",
				TerminalTabIndicator.Failed => "Needs attention",
				_ => "Unread update"
			};
			var title = $"{item.OwnerName} · {item.Title}";
			void Open()
			{
				RunUiEvent("open-notification", async () =>
				{
					if (!feed.Owns(item))
					{
						return;
					}
					if (WindowState == WindowState.Minimized)
					{
						WindowState = WindowState.Normal;
					}
					Activate();
					await OpenAttentionTargetAsync(item);
				});
			}
#if WINDOWS
			return new WindowsAttentionNotification(group, title, reason, preferences, Open, ReportNotificationFailure,
				tag: WindowsAttentionNotification.GetTargetTag(item));
#else
			return new LinuxAttentionNotification(title, reason, preferences, Open, ReportNotificationFailure);
#endif
		}, ReportNotificationFailure);
		void AppearanceChanged(object? sender, EventArgs args)
		{
			RefreshNotifications();
		}

		void FeedChanged(object? sender, PropertyChangedEventArgs args)
		{
			if (args.PropertyName == nameof(feed.Items))
			{
				RefreshNotifications();
			}
		}
		feed.PropertyChanged += FeedChanged;
		App.AppearanceChanged += AppearanceChanged;
		_eventDetachments.Add(() =>
		{
			feed.PropertyChanged -= FeedChanged;
			App.AppearanceChanged -= AppearanceChanged;
		});
	}

	private void ReportNotificationFailure(Exception ex) =>
		RunUiEvent("notification-failure", () => EngineProbeController.ReportUiFailureAsync("Desktop notifications", ex));

	private void RefreshNotifications(bool activated = false)
	{
		if (_eventProducersDetached || _notifications is not { } notifications)
		{
			return;
		}

		var viewedSession = EngineProbeController.PresentedSurface is PresentedSurface.Terminal { Loading: false } terminal
			&& IsTerminalWindowVisible(IsVisible, WindowState) && IsPactForeground()
			? terminal.Session
			: null;
		var openedSession = viewedSession is not null && !ReferenceEquals(_notificationViewedSession, viewedSession);
		_notificationViewedSession = viewedSession;
		notifications.Update(EngineProbeController.ViewModel.Attention.Items, App.CurrentAppearance, viewedSession);
#if WINDOWS
		if ((_notificationHistoryChecked && !openedSession && !activated)
			|| _notificationGroup is not { } group || TryGetPlatformHandle()?.HandleDescriptor != "HWND")
		{
			return;
		}
		// Windows can retain reminders after their route has closed. Drop those on startup
		// and when coming back to the app or opening a terminal, even if the feed is already clear.
		_notificationHistoryChecked = true;
		try
		{
			WindowsAttentionNotification.RemoveOrphans(group);
		}
		catch (Exception ex)
		{
			ReportNotificationFailure(ex);
		}
#endif
	}

	private async Task OpenAttentionTargetAsync(AttentionItem item)
	{
		if (item.Target is ReviewResult result)
		{
			var feed = EngineProbeController.ViewModel.Attention;
			if (item.Workspace is { } workspace && feed.Contains(item)
				&& (await EngineProbeController.OpenProjectDocumentAsync(result.ProjectId, result.RelativePath)
					|| !File.Exists(Path.Combine(workspace.RootPath, result.RelativePath))))
			{
				feed.DismissReviewResult(item);
			}
			return;
		}
		if (item.IsOrchestrator)
		{
			await EngineProbeController.SelectOrchestratorAsync();
		}
		else
		{
			await EngineProbeController.SelectItemAsync(item.Target);
		}
		if (EngineProbeController.ViewModel.Attention.Owns(item))
		{
			ProjectTree.RevealAttentionItem(item);
		}
	}

	private void WireAttentionEvents()
	{
		EngineProbeController.RefreshWindowFacts = PublishTerminalWindowFacts;
		void OnActivated(object? sender, EventArgs args)
		{
			PublishTerminalWindowFacts();
			UpdateTerminalPresentationVisibility();
			RefreshNotifications(activated: true);
			_hasTaskbarCompletionAttention = false;
			UpdateTaskbarAttention();
			// Coming back to the window is a good moment to re-read the change list.
			EngineProbeController.CurrentChanges?.RequestRefresh();
		}

		void OnDeactivated(object? sender, EventArgs args)
		{
			PublishTerminalWindowFacts();
			UpdateTerminalPresentationVisibility();
			UpdateTaskbarAttention();
		}

		void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
		{
			if (args.Property == IsVisibleProperty || args.Property == WindowStateProperty)
			{
				PublishTerminalWindowFacts();
				UpdateTerminalPresentationVisibility();
				RefreshNotifications();
			}
		}

		Activated += OnActivated;
		Deactivated += OnDeactivated;
		PropertyChanged += OnWindowPropertyChanged;
		_eventDetachments.Add(() => Activated -= OnActivated);
		_eventDetachments.Add(() => Deactivated -= OnDeactivated);
		_eventDetachments.Add(() => PropertyChanged -= OnWindowPropertyChanged);
		_eventDetachments.Add(() => EngineProbeController.RefreshWindowFacts = null);
	}

	// On XWayland moving focus into the embedded GTK terminal can deactivate
	// the Avalonia top level while the user is still reading the same session.
	private bool IsPactForeground() => WindowForegroundProbe.IsWindowForeground(this)
		|| TerminalPane.WebViewControl.HasNativeInputFocus
		|| BrowserPane.HasNativeInputFocus;

	private void PublishTerminalWindowFacts()
	{
		var visible = IsTerminalWindowVisible(IsVisible, WindowState);
		var active = IsPactForeground();
		EngineProbeController.SetTerminalWindowFacts(visible, active, DateTimeOffset.UtcNow);
		EngineProbeController.SetWebMonitorWindowFacts(visible, active);
	}

	internal static bool IsTerminalWindowVisible(bool isVisible, WindowState windowState) =>
		isVisible && windowState != WindowState.Minimized;

	private void OnUnreadCompletionsChanged()
	{
		// Unread is projected by the status engine; taskbar attention only mirrors it.
		_hasTaskbarCompletionAttention = TaskbarAttentionPolicy.ShouldSetCompletionAttention(
			EngineProbeController.ViewModel.HasUnreadCompletions,
			wasBusyLongEnough: true,
			IsPactForeground());
		UpdateTaskbarAttention();
	}

	private void UpdateTaskbarAttention()
	{
		var shouldFlash = TaskbarAttentionPolicy.ShouldFlashTaskbar(
			EngineProbeController.ViewModel.HasUnreadCompletions,
			_hasTaskbarCompletionAttention,
			IsPactForeground());
		if (shouldFlash)
		{
			_userAttention?.RequestAttention();
		}
		else
		{
			_userAttention?.ClearAttention();
		}
	}
}
