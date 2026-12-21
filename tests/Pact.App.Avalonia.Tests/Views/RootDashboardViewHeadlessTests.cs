using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Pact.App.Avalonia.Views;
using Pact.Core.Agents;
using Pact.Core.Git;
using Pact.Core.Projects;
using Pact.Core.Sessions;
using Pact.Core.Web;
using Pact.Core.Web.Monitoring;
using Pact.Presentation.Services;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Tests.Views;

public sealed class RootDashboardViewHeadlessTests
{
	[AvaloniaTest]
	public void Dashboard_exchanges_spinner_and_background_wait_icon_on_the_live_card()
	{
		var now = DateTimeOffset.UtcNow;
		WorkspaceViewModel project = new(new ProjectRecord("one", "Project", "C:/one", now, now, null), _ => true);
		SessionViewModel session = new(new SessionRecord("agent", AgentKind.Agy, "Agy", "C:/one",
			"agy", null, SessionStatus.Running, now, now));
		project.Sessions.Add(session);
		TerminalTabStatusCoordinator statuses = new(action => action());
		statuses.RegisterSession(session);
		using RootDashboardViewModel dashboard = new([project], new UnusedReader(), _ => true, a => a(), TimeProvider.System);
		RootDashboardView view = new() { DataContext = dashboard };
		Window window = new() { Content = view, Width = 600, Height = 500 };
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		try
		{
			window.Show();
			Dispatcher.UIThread.RunJobs();
			window.UpdateLayout();
			var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("dashboard-agent"));
			var wait = button.GetVisualDescendants().OfType<PathIcon>().Single(icon => icon.Name == "SessionBackgroundWaitIndicator");
			var spinner = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("dashboard-indicator"));
			const string prompt = "────────────────────\n>\n────────────────────\n";
			statuses.OnScreenSnapshot("agent", prompt + "● Agent(review)", now);
			Dispatcher.UIThread.RunJobs();
			wait.IsVisible.ShouldBeTrue();
			spinner.IsVisible.ShouldBeFalse();
			statuses.OnScreenSnapshot("agent", prompt + "esc to cancel", now.AddSeconds(1));
			Dispatcher.UIThread.RunJobs();
			wait.IsVisible.ShouldBeFalse();
			spinner.IsVisible.ShouldBeTrue();
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public void Double_click_arms_removal_without_confirming_it()
	{
		var theme = new FluentTheme();
		Application.Current!.Styles.Add(theme);
		InlineDeleteButton button = new() { Content = "Delete", Width = 160, Height = 48 };
		ToolTip.SetTip(button, "Remove project and saved tabs from Pact");
		Window window = new() { Content = button, Width = 300, Height = 200 };
		try
		{
			window.Show();
			window.UpdateLayout();
			var clicked = 0;
			button.Click += (_, _) => clicked++;
			var point = button.TranslatePoint(new Point(30, 20), window)!.Value;
			window.MouseDown(point, MouseButton.Left);
			window.MouseUp(point, MouseButton.Left);
			window.MouseDown(point, MouseButton.Left);
			window.MouseUp(point, MouseButton.Left);

			clicked.ShouldBe(0);
			button.Content.ShouldBe("Confirm delete");
			ToolTip.GetTip(button).ShouldBe("Confirm delete");
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public async Task Paused_and_recent_linear_lists_are_below_cards_and_route_their_play_buttons()
	{
		WorkspaceViewModel paused = new(new ProjectRecord("paused", "Paused project", "C:/paused",
			DateTimeOffset.MinValue, DateTimeOffset.MinValue, null));
		using RootDashboardViewModel dashboard = new([], new UnusedReader(), _ => false, a => a(), TimeProvider.System,
			[paused], _ => Task.FromResult<IReadOnlyList<string>>(["C:/paused", "C:/recent folder"]));
		await dashboard.ActivateAsync(CancellationToken.None);
		RootDashboardView view = new() { DataContext = dashboard };
		Window window = new() { Content = view, Width = 900, Height = 600 };
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		try
		{
			window.Show();
			Dispatcher.UIThread.RunJobs();
			window.UpdateLayout();
			WorkspaceViewModel? resumed = null;
			string? recent = null;
			view.ResumeProjectRequested += (_, project) => resumed = project;
			view.RecentDirectoryRequested += (_, root) => recent = root;
			var buttons = view.GetVisualDescendants().OfType<Button>().ToArray();
			buttons.Single(button => button.Classes.Contains("dashboard-resume-project"))
				.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			resumed.ShouldBeSameAs(paused);
			recent.ShouldBeNull();
			buttons.Single(button => button.Classes.Contains("dashboard-open-recent"))
				.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			recent.ShouldBe("C:/recent folder");
			WorkspaceViewModel? removed = null;
			string? forgotten = null;
			view.RemoveArchivedRequested += (_, project) => removed = project;
			view.ForgetRecentRequested += (_, path) => forgotten = path;
			var archiveDelete = buttons.OfType<InlineDeleteButton>().Single(button => button.DataContext == paused);
			var recentDelete = buttons.OfType<InlineDeleteButton>().Single(button => button.DataContext is string);
			void Activate(Button button)
			{
				button.Focus();
				window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
				window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
			}
			Activate(archiveDelete);
			archiveDelete.Content.ShouldBe("Confirm delete");
			removed.ShouldBeNull();
			Activate(recentDelete);
			archiveDelete.Content.ShouldBeOfType<PathIcon>();
			forgotten.ShouldBeNull();
			window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
			window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
			recentDelete.Content.ShouldBeOfType<PathIcon>();
			Activate(recentDelete);
			Activate(recentDelete);
			forgotten.ShouldBe("C:/recent folder");
			Activate(archiveDelete);
			Activate(archiveDelete);
			removed.ShouldBeSameAs(paused);
			var lists = view.FindControl<Grid>("ProjectLists")!;
			lists.Bounds.Top.ShouldBeGreaterThanOrEqualTo(view.FindControl<ItemsControl>("ProjectCards")!.Bounds.Bottom);
			view.FindControl<Border>("PausedProjectsPanel")!.Bounds.Left
				.ShouldBeLessThan(view.FindControl<Border>("RecentDirectoriesPanel")!.Bounds.Left);
			window.Width = 300;
			window.UpdateLayout();
			Dispatcher.UIThread.RunJobs();
			lists.Bounds.Width.ShouldBeLessThanOrEqualTo(view.Bounds.Width - 32);
			view.FindControl<Border>("RecentDirectoriesPanel")!.Bounds.Right.ShouldBeLessThanOrEqualTo(lists.Bounds.Width);
		}
		finally { window.Close(); Application.Current!.Styles.Remove(theme); }
	}
	[AvaloniaTest]
	public void Card_actions_keep_their_identity_and_fit_a_narrow_center_pane()
	{
		WorkspaceViewModel project = new(new ProjectRecord("one", "Project one", "C:/one",
			DateTimeOffset.MinValue, DateTimeOffset.MinValue, null), _ => true);
		SessionViewModel session = new(new SessionRecord("agent", AgentKind.Claude, "Claude", "C:/one",
			"claude", null, SessionStatus.Running, DateTimeOffset.MinValue, DateTimeOffset.MinValue));
		project.Sessions.Add(session);
		WebPageViewModel page = new(new WebPageRecord("build", "Build", "https://example.test/", "https://example.test/",
			DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
		project.WebPages.Add(page);
		page.SetBrowserLoaded(true);
		page.SetMonitorStatus(WebMonitorStatus.Activity);
		using RootDashboardViewModel dashboard = new([project], new UnusedReader(), _ => true, a => a(), TimeProvider.System);
		dashboard.Cards.ShouldHaveSingleItem().Agents.ShouldBe([session]);
		RootDashboardView view = new() { DataContext = dashboard };
		Window window = new() { Content = view, Width = 300, Height = 500 };
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		try
		{
			window.Show();
			Dispatcher.UIThread.RunJobs();
			window.UpdateLayout();
			var items = view.FindControl<ItemsControl>("ProjectCards")!;
			items.ItemsSource.ShouldNotBeNull().Cast<object>().Count().ShouldBe(1);
			items.ApplyTemplate();
			window.UpdateLayout();
			items.IsEffectivelyVisible.ShouldBeTrue();
			items.Bounds.Width.ShouldBeGreaterThan(0);
			items.Template.ShouldNotBeNull();
			WorkspaceViewModel? opened = null;
			WorkspaceViewModel? changes = null;
			SessionViewModel? agent = null;
			WebPageViewModel? browser = null;
			view.ProjectRequested += (_, p) => opened = p;
			view.ChangesRequested += (_, p) => changes = p;
			view.AgentRequested += (_, s) => agent = s;
			view.WebPageRequested += (_, p) => browser = p;
			var buttons = view.GetVisualDescendants().OfType<Button>().ToArray();
			buttons.Single(button => button.Classes.Contains("dashboard-web-page"))
				.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			browser.ShouldBeSameAs(page);
			opened.ShouldBeNull();
			var agentButton = buttons.Single(b => b.Classes.Contains("dashboard-agent"));
			agentButton.Focus();
			dashboard.RefreshAgents();
			project.UpdateRecord(project.Record with { Name = "Renamed" });
			Dispatcher.UIThread.RunJobs();
			window.UpdateLayout();
			view.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("dashboard-agent"))
				.ShouldBeSameAs(agentButton);
			agentButton.IsFocused.ShouldBeTrue();
			buttons.ShouldContain(b => b.Classes.Contains("dashboard-agent"),
				string.Join("; ", view.GetVisualDescendants().Select(v => v.GetType().Name + ":" + (v as Control)?.DataContext?.GetType().Name)));
			buttons.Single(b => b.Classes.Contains("dashboard-agent")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			agent.ShouldBeSameAs(session);
			opened.ShouldBeNull();
			changes.ShouldBeNull();
			buttons.Single(b => b.Classes.Contains("dashboard-changes")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			changes.ShouldBeSameAs(project);
			opened.ShouldBeNull();
			buttons.Single(b => b.Classes.Contains("dashboard-title")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			opened.ShouldBeSameAs(project);
			var panel = view.GetVisualDescendants().OfType<WrapPanel>().Single();
			panel.ItemWidth.ShouldBeLessThanOrEqualTo(view.Bounds.Width - 32);
		}
		finally
		{
			window.Close();
			Application.Current!.Styles.Remove(theme);
		}
	}

	private sealed class UnusedReader : IGitWorkingTreeReader
	{
		public Task<WorkingTreeChanges?> ReadChangesAsync(string root, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<FileDiff> ReadDiffAsync(string root, GitFileEntry entry, string? headCommit, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<string?> ReadWorkingTextAsync(string root, string path, CancellationToken cancellationToken) => throw new NotSupportedException();
	}
}
