using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Pact.App.Avalonia.Views;
using Pact.Core.Agents;
using Pact.Core.Projects;
using Pact.Core.Reviews;
using Pact.Core.Sessions;
using Pact.Core.Web;
using Pact.Core.Web.Monitoring;
using Pact.Presentation.Services;
using Pact.Presentation.Services.Reviews;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Tests.Views;

public sealed class ProjectTreeRowActionsHeadlessTests
{
	[AvaloniaTest]
	public void Project_and_root_agent_rows_show_distinct_logos_before_the_title()
	{
		ProjectTreeView view = new();
		var codex = CreateSession();
		var claude = new SessionViewModel(codex.Record with { Kind = AgentKind.Claude, Title = "Claude" });
		var agy = new SessionViewModel(codex.Record with { Kind = AgentKind.Agy, Title = "Antigravity" });
		var hermes = new SessionViewModel(codex.Record with { Kind = AgentKind.Hermes, Title = "Hermes" });
		var shell = new SessionViewModel(codex.Record with { Kind = AgentKind.Pwsh, Title = "PowerShell" });
		foreach (var build in new Func<ProjectTreeView, object, Control>[] { BuildRow, BuildRootRow })
		{
			var logos = new List<IImage>();
			foreach (var session in new[] { codex, claude, hermes, agy })
			{
				var row = build(view, session);
				row.Measure(new Size(400, 100));
				row.Arrange(new Rect(row.DesiredSize));
				var logo = row.GetVisualDescendants().OfType<Image>().SingleOrDefault();
				logo.ShouldNotBeNull("the agent's row should display a logo");
				logo.Source.ShouldNotBeNull();
				logo.Source.Size.Width.ShouldBeGreaterThan(0);
				logo.IsVisible.ShouldBeTrue();
				logo.Bounds.Width.ShouldBeGreaterThan(0);
				var title = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == session.Title);
				logo.Bounds.Right.ShouldBeLessThanOrEqualTo(title.Bounds.Left);
				logos.Add(logo.Source);
			}
			logos.Distinct().Count().ShouldBe(4);
			build(view, shell).GetVisualDescendants().OfType<Image>().Single().IsVisible.ShouldBeFalse();
		}
	}

	[AvaloniaTest]
	public void Project_and_root_web_rows_replace_the_globe_with_the_sites_favicon()
	{
		const string pixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR4nGMAAQAABQABDQottAAAAABJRU5ErkJggg==";
		ProjectTreeView view = new();
		foreach (var build in new Func<ProjectTreeView, object, Control>[] { BuildRow, BuildRootRow })
		{
			var page = CreateWebPage();
			var row = build(view, page);
			row.Measure(new Size(400, 100));
			row.Arrange(new Rect(row.DesiredSize));
			var image = row.GetVisualDescendants().OfType<Image>().Single();
			var title = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == page.Title);
			var globe = image.Source.ShouldBeOfType<DrawingImage>();
			image.Bounds.Width.ShouldBeGreaterThan(0);
			image.Bounds.Right.ShouldBeLessThanOrEqualTo(title.Bounds.Left);

			page.SetFavicon(Convert.FromBase64String(pixelPng));
			var bitmap = image.Source.ShouldBeOfType<Bitmap>();
			var rebuiltRow = build(view, page);
			rebuiltRow.GetVisualDescendants().OfType<Image>().Single().Source.ShouldBeSameAs(bitmap);
			page.SetFavicon(null);
			image.Source.ShouldBeSameAs(globe);
		}
	}

	[AvaloniaTest]
	public void Double_tap_requests_the_same_manual_toggle_on_project_and_root_rows_but_not_buttons()
	{
		var session = CreateSession();
		ProjectTreeView view = new();
		List<SessionViewModel> requested = [];
		view.ReadLaterToggleRequested += (_, item) => requested.Add(item);
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		Window window = new() { Width = 600, Height = 650 };
		try
		{
			window.Show();
			PointerPressedEventArgs? pressed = null;
			window.PointerPressed += (_, args) => pressed = args;
			window.MouseDown(new Point(5, 5), MouseButton.Left);
			window.MouseUp(new Point(5, 5), MouseButton.Left);
			pressed.ShouldNotBeNull();
			foreach (var row in new[] { BuildRow(view, session), BuildRootRow(view, session) })
			{
				window.Content = row;
				window.UpdateLayout();
				row.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, pressed));
				row.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, pressed));
				var count = requested.Count;
				row.GetVisualDescendants().OfType<Button>().First()
					.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, pressed));
				requested.Count.ShouldBe(count);
				session.UpdateRecord(session.Record with { IsMarkedForLater = true });
				Dispatcher.UIThread.RunJobs();
				row.GetVisualDescendants().OfType<TextBlock>()
					.Single(text => text.Text == "◇ Read later").IsVisible.ShouldBeTrue();
			}
			requested.Count.ShouldBe(4);
			requested.ShouldAllBe(item => ReferenceEquals(item, session));
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public void Review_delivery_attention_is_visible_on_both_rows_and_clears_without_rebuilding_them()
	{
		var author = CreateSession();
		SessionViewModel reviewer = new(author.Record with { Id = "reviewer-1", Title = "Reviewer" });
		ProjectTreeView view = new();
		view.FindControl<TreeView>("ProjectTree")!.ItemsSource = new[] { author, reviewer };
		ReviewSummary summary = new("review-1", "project-1", author.Record.Id, reviewer.Record.Id,
			ReviewState.Running, 1, ReviewRole.Reviewer, "log.md", 3);
		author.ApplyReviews([summary]);
		reviewer.ApplyReviews([summary]);
		SolidColorBrush danger = new(Color.Parse("#CC1234"));
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		Window window = new() { Width = 600, Height = 650, Content = view };
		window.Resources["AppDangerBrush"] = danger;
		try
		{
			window.Show();
			window.UpdateLayout();
			Dispatcher.UIThread.RunJobs();
			window.UpdateLayout();
			Dispatcher.UIThread.RunJobs();
			var badges = view.GetVisualDescendants().OfType<Button>()
				.Where(button => button.Classes.Contains("review-badge") && button.IsVisible).ToArray();
			badges.Length.ShouldBe(2);
			foreach (var badge in badges)
			{
				badge.Content.ShouldBeOfType<TextBlock>().Text.ShouldBe("⇄");
				badge.Foreground.ShouldNotBeSameAs(danger);
			}

			var failed = summary with { DeliveryIssue = "Notification to reviewer: the pasted text never showed." };
			author.ApplyReviews([failed]);
			reviewer.ApplyReviews([failed]);
			Dispatcher.UIThread.RunJobs();

			var warnings = view.GetVisualDescendants().OfType<TextBlock>()
				.Where(text => text.Text == "Review needs attention" && text.IsVisible).ToArray();
			warnings.Length.ShouldBe(2);
			foreach (var warning in warnings)
			{
				warning.Foreground.ShouldBeSameAs(danger);
			}
			foreach (var badge in badges)
			{
				badge.Content.ShouldBeOfType<TextBlock>().Text.ShouldBe("!");
				badge.Foreground.ShouldBeSameAs(danger);
				ToolTip.GetTip(badge)!.ToString()!.ShouldContain("pact_get_review_turn");
			}

			author.ApplyReviews([summary]);
			reviewer.ApplyReviews([summary]);
			Dispatcher.UIThread.RunJobs();

			foreach (var warning in warnings)
			{
				warning.IsVisible.ShouldBeFalse();
			}
			foreach (var badge in badges)
			{
				badge.Content.ShouldBeOfType<TextBlock>().Text.ShouldBe("⇄");
				badge.Foreground.ShouldNotBeSameAs(danger);
			}

			author.ApplyReviews([]);
			reviewer.ApplyReviews([]);
			Dispatcher.UIThread.RunJobs();

			foreach (var warning in warnings)
			{
				warning.IsVisible.ShouldBeFalse();
			}
			foreach (var badge in badges)
			{
				badge.IsVisible.ShouldBeFalse();
			}
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public void Review_delivery_attention_stays_visible_when_the_project_is_collapsed()
	{
		var now = DateTimeOffset.UtcNow;
		var author = CreateSession();
		SessionViewModel reviewer = new(author.Record with { Id = "reviewer-1", Title = "Reviewer" });
		WorkspaceViewModel workspace = new(new ProjectRecord("project-1", "Project", @"C:\repo", now, now, null)
		{
			IsCollapsed = true
		});
		workspace.Sessions.Add(author);
		workspace.Sessions.Add(reviewer);
		ReviewSummary review = new("review-1", workspace.Id, author.Record.Id, reviewer.Record.Id,
			ReviewState.Running, 2, ReviewRole.Author, "log.md", 3);
		var failed = review with { DeliveryIssue = "Notification to author: the pasted text never showed." };
		author.ApplyReviews([failed]);
		reviewer.ApplyReviews([failed]);
		workspace.RefreshReviewAttention();
		ProjectTreeView view = new();
		var tree = view.FindControl<TreeView>("ProjectTree")!;
		tree.ItemsSource = new[] { workspace };
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		Window window = new() { Width = 600, Height = 650, Content = view };
		try
		{
			window.Show();
			Dispatcher.UIThread.RunJobs();
			window.UpdateLayout();
			Dispatcher.UIThread.RunJobs();
			var project = tree.ContainerFromItem(workspace).ShouldBeOfType<TreeViewItem>();
			project.IsExpanded.ShouldBeFalse();
			var warning = project.GetVisualDescendants().OfType<TextBlock>()
				.SingleOrDefault(text => text.Text == "Review needs attention" && text.IsVisible).ShouldNotBeNull();
			ToolTip.GetTip(warning)!.ToString()!.ShouldContain("Codex");
			ToolTip.GetTip(warning)!.ToString()!.ShouldContain("author's session");
			ToolTip.GetTip(warning)!.ToString()!.ShouldNotContain("Click to open the log");

			author.ApplyReviews([review]);
			reviewer.ApplyReviews([review]);
			workspace.RefreshReviewAttention();
			Dispatcher.UIThread.RunJobs();

			warning.IsVisible.ShouldBeFalse();
			project.IsExpanded.ShouldBeFalse();
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public void SessionPencilRaisesEditSessionRequested()
	{
		ProjectTreeView view = new();
		var session = CreateSession();
		SessionViewModel? received = null;
		view.EditSessionRequested += (_, value) => received = value;
		var edit = FindButtonByToolTip(BuildRow(view, session), "Edit session settings");

		edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

		edit.IsEnabled.ShouldBeTrue();
		received.ShouldBeSameAs(session);
	}

	[AvaloniaTest]
	public void SessionRestartAndCloseActionsCarryTheRowSession()
	{
		ProjectTreeView view = new();
		var session = CreateSession();
		SessionViewModel? restarted = null;
		bool? preferResume = null;
		SessionViewModel? closed = null;
		view.RestartSessionRequested += (_, request) =>
		{
			restarted = request.Session;
			preferResume = request.PreferResumeCommand;
		};
		view.CloseSessionRequested += (_, value) => closed = value;

		var row = BuildRow(view, session);
		var restart = FindButtonByToolTip(row, "Restart session");
		var flyout = restart.Flyout.ShouldBeOfType<MenuFlyout>();

		restart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		flyout.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Restart current"))
			.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
		FindButtonByToolTip(row, "Close session").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

		restarted.ShouldBeSameAs(session);
		preferResume.ShouldBe(true);
		closed.ShouldBeSameAs(session);
	}

	[AvaloniaTest]
	public void WebPageReloadAndCloseActionsCarryTheRowPage()
	{
		ProjectTreeView view = new();
		var page = CreateWebPage();
		WebPageViewModel? reloaded = null;
		WebPageViewModel? closed = null;
		view.ReloadWebPageRequested += (_, value) => reloaded = value;
		view.CloseWebPageRequested += (_, value) => closed = value;

		var row = BuildRow(view, page);
		FindButtonByToolTip(row, "Reload web page").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		FindButtonByToolTip(row, "Close web page").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

		reloaded.ShouldBeSameAs(page);
		closed.ShouldBeSameAs(page);
	}

	[AvaloniaTest]
	public void RightClickingWebPageRowRaisesFullAddressCopyRequest()
	{
		ProjectTreeView view = new();
		var page = CreateWebPage();
		WebPageViewModel? requested = null;
		view.CopyWebPageAddressRequested += (_, value) => requested = value;
		var row = BuildRow(view, page);
		Window window = new() { Width = 500, Height = 200, Content = row };

		try
		{
			window.Show();
			window.UpdateLayout();
			var point = row.Bounds.Center;
			window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
			window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);

			requested.ShouldBeSameAs(page);
		}
		finally
		{
			window.Close();
		}
	}

	[AvaloniaTest]
	public void LoadedWebPageDoesNotReserveSpaceForHiddenStatusIndicator()
	{
		ProjectTreeView view = new();
		var page = CreateWebPage();
		page.SetBrowserLoaded(true);
		var row = BuildRow(view, page);
		Dispatcher.UIThread.RunJobs();

		row.Measure(new Size(400, double.PositiveInfinity));

		var indicator = row.GetSelfAndVisualDescendants()
			.OfType<Grid>()
			.Single(grid => grid.Name == "WebPageStatusIndicator");
		indicator.DesiredSize.Width.ShouldBe(0);
	}

	[AvaloniaTest]
	public void RootLoadedWebPageDoesNotReserveSpaceForHiddenStatusIndicator()
	{
		ProjectTreeView view = new();
		var page = new WebPageViewModel(CreateWebPage().Record, isRootItem: true);
		page.SetBrowserLoaded(true);
		var row = BuildRootRow(view, page);
		Dispatcher.UIThread.RunJobs();

		row.Measure(new Size(400, double.PositiveInfinity));

		var indicator = row.GetSelfAndVisualDescendants()
			.OfType<Grid>()
			.Single(grid => grid.Name == "WebPageStatusIndicator");
		indicator.DesiredSize.Width.ShouldBe(0);
	}

	[AvaloniaTest]
	public void WebPageStatusUsesOneCellAndLoadingSuppressesEveryMonitorGlyph()
	{
		ProjectTreeView view = new();
		var page = CreateWebPage();
		page.SetBrowserLoaded(true);
		page.SetMonitorStatus(WebMonitorStatus.Activity);
		page.SetMonitorDiagnostic("web-1 / rule-1 / Timeout");
		var row = BuildRow(view, page);
		Dispatcher.UIThread.RunJobs();

		var status = row.GetSelfAndVisualDescendants()
			.OfType<Grid>()
			.Single(grid => grid.Name == "WebPageStatusIndicator");
		var loading = status.GetSelfAndVisualDescendants()
			.OfType<TextBlock>()
			.Single(text => text.Name == "WebPageLoadingIndicator");
		var activity = status.GetSelfAndVisualDescendants()
			.OfType<TextBlock>()
			.Single(text => text.Name == "WebPageActivityIndicator");
		var unread = status.GetSelfAndVisualDescendants()
			.OfType<TextBlock>()
			.Single(text => text.Name == "WebPageUnreadIndicator");
		var paused = status.GetSelfAndVisualDescendants()
			.OfType<PathIcon>()
			.Single(icon => icon.Name == "WebPagePausedIndicator");

		activity.IsVisible.ShouldBeTrue();
		activity.Text.ShouldNotBeNullOrWhiteSpace();
		activity.Classes.ShouldContain("busy");
		ToolTip.GetTip(activity).ShouldBe(page.MonitorToolTip);
		unread.IsVisible.ShouldBeFalse();
		paused.IsVisible.ShouldBeFalse();
		status.Children.ShouldContain(activity);
		status.Children.ShouldContain(unread);
		status.Children.ShouldContain(paused);
		Grid.GetColumn(status).ShouldBe(0);
		status.GetVisualAncestors().OfType<Grid>().First().ColumnDefinitions.Count.ShouldBe(3);

		page.SetMonitorStatus(WebMonitorStatus.Unread);
		Dispatcher.UIThread.RunJobs();

		activity.IsVisible.ShouldBeFalse();
		unread.IsVisible.ShouldBeTrue();
		unread.Text.ShouldBe("●");
		unread.Classes.ShouldContain("unread");
		ToolTip.GetTip(unread).ShouldBe(page.MonitorToolTip);
		unread.Foreground.ShouldNotBeNull();
		activity.Foreground.ShouldBe(unread.Foreground);

		page.SetMonitorStatus(WebMonitorStatus.None);
		page.SetBrowserLoaded(false);
		Dispatcher.UIThread.RunJobs();

		activity.IsVisible.ShouldBeFalse();
		unread.IsVisible.ShouldBeFalse();
		paused.IsVisible.ShouldBeTrue();
		ToolTip.GetTip(paused).ShouldBe(page.MonitorToolTip);

		status.GetSelfAndVisualDescendants()
			.OfType<TextBlock>()
			.Select(text => text.Text ?? string.Empty)
			.ShouldNotContain(text =>
				text.Contains("building", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(text, "unread", StringComparison.OrdinalIgnoreCase));

		page.SetMonitorStatus(WebMonitorStatus.Activity);
		page.SetLoading(true);
		Dispatcher.UIThread.RunJobs();

		loading.IsVisible.ShouldBeTrue();
		activity.IsVisible.ShouldBeFalse();
		unread.IsVisible.ShouldBeFalse();
		paused.IsVisible.ShouldBeFalse();

		page.SetMonitorStatus(WebMonitorStatus.Unread);
		Dispatcher.UIThread.RunJobs();
		activity.IsVisible.ShouldBeFalse();
		unread.IsVisible.ShouldBeFalse();
		paused.IsVisible.ShouldBeFalse();

		page.SetMonitorStatus(WebMonitorStatus.None);
		Dispatcher.UIThread.RunJobs();
		activity.IsVisible.ShouldBeFalse();
		unread.IsVisible.ShouldBeFalse();
		paused.IsVisible.ShouldBeFalse();
	}

	[AvaloniaTest]
	public void SessionWithoutStatusDoesNotReserveSpaceForStatusIndicator()
	{
		ProjectTreeView view = new();
		var session = CreateSession();
		var row = BuildRow(view, session);
		Dispatcher.UIThread.RunJobs();

		row.Measure(new Size(400, double.PositiveInfinity));

		var indicator = row.GetSelfAndVisualDescendants()
			.OfType<Grid>()
			.Single(grid => grid.Name == "SessionStatusIndicator");
		indicator.DesiredSize.Width.ShouldBe(0);
	}

	[AvaloniaTest]
	public void RootSessionWithoutStatusDoesNotReserveSpaceForStatusIndicator()
	{
		ProjectTreeView view = new();
		var session = new SessionViewModel(CreateSession().Record, isRootItem: true);
		var row = BuildRootRow(view, session);
		Dispatcher.UIThread.RunJobs();

		row.Measure(new Size(400, double.PositiveInfinity));

		var indicator = row.GetSelfAndVisualDescendants()
			.OfType<Grid>()
			.Single(grid => grid.Name == "SessionStatusIndicator");
		indicator.DesiredSize.Width.ShouldBe(0);
	}

	[AvaloniaTest]
	public void RootSessionWithPausedIndicatorShowsTheSamePauseGlyphAsAProjectSession()
	{
		ProjectTreeView view = new();
		var session = new SessionViewModel(CreateSession().Record, isRootItem: true);
		TerminalTabStatusCoordinator statuses = new(action => action());
		statuses.RegisterSession(session);
		statuses.OnLifecycleChanged(
			session.Record.Id,
			SessionStatus.Stopped,
			DateTimeOffset.UtcNow);
		var row = BuildRootRow(view, session);
		Dispatcher.UIThread.RunJobs();

		var paused = row.GetSelfAndVisualDescendants()
			.OfType<PathIcon>()
			.Single(icon => icon.Name == "SessionPausedIndicator");

		paused.IsVisible.ShouldBeTrue();
	}

	[AvaloniaTest]
	public void SessionStatusDescriptionIsRenderedAsMutedSubtitle()
	{
		ProjectTreeView view = new();
		var session = CreateSession();
		TerminalTabStatusCoordinator statuses = new(action => action());
		statuses.RegisterSession(session);
		statuses.OnScreenSnapshot(
			session.Record.Id,
			"Working (1m 12s · esc to interrupt)",
			DateTimeOffset.UtcNow);
		var row = BuildRow(view, session);
		Dispatcher.UIThread.RunJobs();

		var description = row.GetSelfAndVisualDescendants()
			.OfType<TextBlock>()
			.Single(text => text.Name == "SessionStatusDescription");

		description.Text.ShouldBe("Working");
		description.FontSize.ShouldBe(12);
		description.Foreground.ShouldNotBeNull();
	}

	[AvaloniaTest]
	public void SessionRowUsesOnePrimaryIndicatorForFailedState()
	{
		ProjectTreeView view = new();
		var session = CreateSession();
		TerminalTabStatusCoordinator statuses = new(action => action());
		statuses.RegisterSession(session);
		statuses.OnLifecycleChanged(session.Record.Id, SessionStatus.Failed, DateTimeOffset.UtcNow);
		var row = BuildRow(view, session);
		Dispatcher.UIThread.RunJobs();

		var indicator = row.GetSelfAndVisualDescendants()
			.OfType<TextBlock>()
			.Single(text => text.Name == "SessionPrimaryIndicator");

		indicator.IsVisible.ShouldBeTrue();
		indicator.Text.ShouldBe("●");
		indicator.Classes.ShouldContain("failed");
	}

	[AvaloniaTest]
	public void Background_wait_replaces_the_spinner_in_project_and_root_rows()
	{
		foreach (var root in new[] { false, true })
		{
			ProjectTreeView view = new();
			var session = new SessionViewModel(CreateSession().Record with { Kind = AgentKind.Agy }, isRootItem: root);
			TerminalTabStatusCoordinator statuses = new(action => action());
			statuses.RegisterSession(session);
			var row = root ? BuildRootRow(view, session) : BuildRow(view, session);
			var hourglass = row.GetSelfAndVisualDescendants().OfType<PathIcon>()
				.Single(icon => icon.Name == "SessionBackgroundWaitIndicator");
			var spinner = row.GetSelfAndVisualDescendants().OfType<TextBlock>()
				.Single(text => text.Name == "SessionPrimaryIndicator");
			const string prompt = "────────────────────\n>\n────────────────────\n";
			var now = DateTimeOffset.UtcNow;
			statuses.OnScreenSnapshot(session.Record.Id, prompt + "● Agent(review)", now);
			Dispatcher.UIThread.RunJobs();
			hourglass.IsVisible.ShouldBeTrue();
			ToolTip.GetTip(hourglass).ShouldBe("Waiting for 1 subagent");
			spinner.IsVisible.ShouldBeFalse();
			statuses.OnScreenSnapshot(session.Record.Id, prompt + "esc to cancel", now.AddSeconds(1));
			Dispatcher.UIThread.RunJobs();
			hourglass.IsVisible.ShouldBeFalse();
			spinner.IsVisible.ShouldBeTrue();
			spinner.Classes.ShouldContain("busy");
		}
	}

	[AvaloniaTest]
	public void BusySpinnerAdvancesFramesWithoutXamlAnimation()
	{
		ProjectTreeView view = new();
		var now = DateTimeOffset.UtcNow;
		WorkspaceViewModel workspace = new(new ProjectRecord(
			"project-1", "Project", @"C:\repo", now, now, null));
		var session = CreateSession();
		workspace.Sessions.Add(session);
		TerminalTabStatusCoordinator statuses = new(action => action());
		statuses.RegisterSession(session);
		statuses.OnUserInput(session.Record.Id, "\r", DateTimeOffset.UtcNow);
		view.DataContext = new { Workspaces = new[] { workspace } };
		Window window = new() { Width = 500, Height = 300, Content = view };

		try
		{
			window.Show();
			Dispatcher.UIThread.RunJobs();
			window.UpdateLayout();
			Dispatcher.UIThread.RunJobs();
			var firstFrame = view.AdvanceBusySpinnerFrame();
			var secondFrame = view.AdvanceBusySpinnerFrame();

			secondFrame.ShouldNotBe(firstFrame);
		}
		finally
		{
			window.Close();
		}
	}

	[AvaloniaTest]
	public void DisabledSelectionActivationIgnoresTransientTreeSelection()
	{
		ProjectTreeView view = new();
		var session = CreateSession();
		object? received = null;
		view.SelectedItemChanged += (_, item) => received = item;
		var tree = view.FindControl<TreeView>("ProjectTree")!;

		view.SetSelectionActivationEnabled(false);
		tree.SelectedItem = session;

		received.ShouldBeNull();
		tree.SelectedItem.ShouldBeNull();

		view.SetSelectionActivationEnabled(true);
		tree.SelectedItem = session;

		received.ShouldBeNull();
		tree.SelectedItem.ShouldBeNull();

		view.NotifyUserSelectionInput();
		tree.SelectedItem = session;

		received.ShouldBeSameAs(session);
		tree.SelectedItem.ShouldBeNull();
	}

	[AvaloniaTest]
	public void NoteCloseActionCarriesTheRowNote()
	{
		ProjectTreeView view = new();
		ProjectNoteViewModel note = new(
			new NotesTabRecord("note-1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
			@"C:\repo");
		ProjectNoteViewModel? closed = null;
		view.CloseNoteRequested += (_, value) => closed = value;

		var row = BuildRow(view, note);
		FindButtonByToolTip(row, "Hide notes").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

		closed.ShouldBeSameAs(note);
	}

	private static Control BuildRow(ProjectTreeView view, object item)
	{
		var tree = view.FindControl<TreeView>("ProjectTree")!;
		var template = tree.DataTemplates.Single(candidate => candidate.Match(item));
		var row = template.Build(item)!;
		row.DataContext = item;
		return row;
	}

	private static Control BuildRootRow(ProjectTreeView view, object item)
	{
		var tree = view.FindControl<TreeView>("RootTree")!;
		var template = tree.DataTemplates.Single(candidate => candidate.Match(item));
		var row = template.Build(item)!;
		row.DataContext = item;
		return row;
	}

	private static Button FindButtonByToolTip(Control row, string toolTip) =>
		row.GetSelfAndVisualDescendants()
			.OfType<Button>()
			.Single(button => Equals(ToolTip.GetTip(button), toolTip));

	private static SessionViewModel CreateSession()
	{
		var now = DateTimeOffset.UtcNow;
		return new SessionViewModel(new SessionRecord(
			"session-1",
			AgentKind.Codex,
			"Codex",
			@"C:\repo",
			"codex",
			"codex resume abc",
			SessionStatus.Running,
			now,
			now));
	}

	private static WebPageViewModel CreateWebPage()
	{
		var now = DateTimeOffset.UtcNow;
		return new WebPageViewModel(new WebPageRecord(
			"web-1",
			"GitLab",
			"https://gitlab.example",
			"https://gitlab.example/project",
			now,
			now));
	}

}
