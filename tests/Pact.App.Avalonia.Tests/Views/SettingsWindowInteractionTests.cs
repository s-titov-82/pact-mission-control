using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Pact.App.Avalonia.Lifecycle;
using Pact.App.Avalonia.Views.Dialogs;
using Pact.App.Avalonia.Views.Settings;
using Pact.Core.Agents;
using Pact.Core.Platform;
using Pact.Core.Projects;
using Pact.Core.Sessions;
using Pact.Core.Updates;
using Pact.Core.Web.Monitoring;
using Pact.Infrastructure.Storage;
using Pact.Infrastructure.Updates;
using Pact.Presentation.Settings;
using Pact.Presentation.Settings.ViewModels;
using Pact.Presentation.Updates;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Tests.Views;

public sealed class SettingsWindowInteractionTests : IDisposable
{
	private readonly TemporaryDirectory _temporaryDirectory = TemporaryDirectory.Create();
	private string _root => _temporaryDirectory.Path;
	public void Dispose() => _temporaryDirectory.Dispose();

	[AvaloniaTest]
	public async Task Editing_terminal_profile_id_keeps_advanced_settings_open()
	{
		var (vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		window.InitialSection = SettingsSection.LaunchProfiles;
		await window.InitializeAsync();
		window.Show();
		await DrainUiFourTimesAsync();

		var section = vm.ActiveSection.ShouldBeOfType<LaunchProfilesSectionViewModel>();
		var profile = section.SelectedItem.ShouldBeOfType<ShellProfileItemViewModel>();
		var originalId = profile.Id;
		var advanced = window.GetVisualDescendants().OfType<Expander>().Single();
		advanced.IsExpanded.ShouldBeFalse();
		advanced.SetCurrentValue(Expander.IsExpandedProperty, true);
		await DrainUiTwiceAsync();
		var editor = advanced.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "LaunchProfileIdTextBox");
		editor.Focus().ShouldBeTrue();
		editor.CaretIndex = originalId.Length;
		foreach (var suffix in new[] { "x", "y" })
		{
			window.KeyTextInput(suffix);
			await DrainUiTwiceAsync();
			advanced.IsExpanded.ShouldBeTrue();
			editor.IsFocused.ShouldBeTrue();
		}
		profile.Id.ShouldBe(originalId + "xy");
		window.Close();
	}

	[AvaloniaTest]
	public async Task Root_test_terminal_requires_saved_template_edits()
	{
		(var vm, _) = await CreateViewModelAsync();
		AgentProfileRecord? launched = null;
		using SettingsWindow window = new(vm, new RecordingExternalLauncher())
		{
			InitialSection = SettingsSection.LaunchProfiles,
			LaunchTestProfileAsync = (profile, _) =>
			{
				launched = profile;
				return Task.CompletedTask;
			}
		};
		await window.InitializeAsync();
		window.Show();
		await DrainUiTwiceAsync();
		var section = vm.ActiveSection.ShouldBeOfType<LaunchProfilesSectionViewModel>();
		var item = section.SelectedItem.ShouldBeOfType<ShellProfileItemViewModel>();
		item.CommandTemplate = "saved-cli";
		var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, "LaunchTestProfile"));
		button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => window.FindControl<TextBlock>("StatusText")!.Text?.StartsWith("Save or revert", StringComparison.Ordinal) == true);
		launched.ShouldBeNull();
		(await section.SaveAsync(CancellationToken.None)).ShouldBeTrue();
		button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => launched is not null);
		launched!.CommandTemplate.ShouldBe("saved-cli");
		window.Close();
	}

	[AvaloniaTest]
	public async Task Updates_section_hides_file_actions_and_routes_manual_check()
	{
		await using UpdateCoordinator coordinator = new(
			new NoUpdateReleaseClient(),
			TimeProvider.System,
			new StableReleaseVersion(1, 2, 3));
		using UpdatesSectionViewModel updates = new(coordinator);
		(var vm, _) = await CreateViewModelAsync(updatesSection: updates);
		var checks = 0;
		using SettingsWindow window = new(
			vm,
			new RecordingExternalLauncher(),
			checkForUpdatesAsync: _ =>
			{
				checks++;
				return Task.CompletedTask;
			});
		window.InitialSection = SettingsSection.Updates;
		await window.InitializeAsync();
		window.Show();
		await DrainUiTwiceAsync();

		window.FindControl<Button>("OpenRawJsonButton")!.IsVisible.ShouldBeFalse();
		window.FindControl<Button>("RevertButton")!.IsVisible.ShouldBeFalse();
		window.FindControl<Button>("SaveButton")!.IsVisible.ShouldBeFalse();
		window.GetVisualDescendants().OfType<Button>()
			.Single(button => Equals(button.Tag, "CheckForUpdates"))
			.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => checks == 1);
		window.GetVisualDescendants().OfType<Button>().Any(button => Equals(button.Tag, "SoftRestart")).ShouldBeFalse();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Updates_section_routes_restart_only_when_the_package_is_safe()
	{
		StableReleaseVersion version = new(1, 3, 0);
		UpdateRelease release = new(
			version,
			"v1.3.0",
			new Uri("https://github.com/s-titov-82/pact-mission-control/releases/tag/v1.3.0"),
			new UpdateAsset("setup.exe", new Uri("https://github.com/setup.exe"), 42),
			new UpdateAsset("SHA256SUMS.txt", new Uri("https://github.com/SHA256SUMS.txt"), 65));
		PreparedUpdatePackage package = new(
			release,
			Path.Combine(_root, "setup.exe"),
			new string('a', 64),
			"NotSigned");
		await using UpdateCoordinator coordinator = new(
			new FixedReleaseClient(new GitHubReleaseResponse.Available(release)),
			TimeProvider.System,
			new StableReleaseVersion(1, 2, 3),
			new FixedPackageStore(package));
		await coordinator.CheckNowAsync(UpdateCheckOrigin.Manual, CancellationToken.None);
		await coordinator.PrepareUpdateAsync(release, null, CancellationToken.None);
		coordinator.UpdateRestartSafety(canRestart: true);
		using UpdatesSectionViewModel updates = new(coordinator);
		(var vm, _) = await CreateViewModelAsync(updatesSection: updates);
		var restarts = 0;
		using SettingsWindow window = new(
			vm,
			new RecordingExternalLauncher(),
			restartAndUpdateAsync: _ =>
			{
				restarts++;
				return Task.CompletedTask;
			});
		window.InitialSection = SettingsSection.Updates;
		await window.InitializeAsync();
		window.Show();
		await DrainUiTwiceAsync();

		var restart = window.GetVisualDescendants().OfType<Button>()
			.Single(button => Equals(button.Tag, "RestartAndUpdate"));
		restart.IsVisible.ShouldBeTrue();
		restart.Content.ShouldBe("Restart and update");
		restart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => restarts == 1);
		window.Close();
	}

	[AvaloniaTest]
	public async Task Project_editor_lists_web_tabs_and_their_pencil_opens_a_shorter_form()
	{
		(var vm, var workspace) = await CreateViewModelAsync(includeSession: true);
		var now = DateTimeOffset.UtcNow;
		workspace.WebPages.Add(new(new("web", "Docs", "https://example.com/docs", "https://example.com/docs", now, now)));
		using var project = new SettingsWindow(vm, new RecordingExternalLauncher())
		{
			IsObjectEditor = true,
			InitialItemId = workspace.Id
		};
		await project.InitializeAsync();
		project.Show();
		await DrainUiTwiceAsync();
		var list = project.GetVisualDescendants().OfType<ListBox>()
			.Single(control => control.Items.OfType<RootWebPageSettingsItemViewModel>().Any());
		list.SelectedItem = list.Items.OfType<RootWebPageSettingsItemViewModel>().Single();
		await DrainUiTwiceAsync();
		project.GetVisualDescendants().OfType<TextBox>().Any(control => control.Text == "https://example.com/docs").ShouldBeTrue();
		var projectHeight = project.Bounds.Height;
		project.Close();

		using var page = new SettingsWindow(vm, new RecordingExternalLauncher())
		{
			IsObjectEditor = true,
			InitialItemId = workspace.Id,
			InitialSubItemId = "web"
		};
		await page.InitializeAsync();
		page.Show();
		await DrainUiTwiceAsync();
		page.Title.ShouldBe("Edit web page · Docs");
		page.GetVisualDescendants().OfType<TextBox>().Any(control => control.Text == "https://example.com/docs").ShouldBeTrue();
		page.Bounds.Height.ShouldBeLessThan(projectHeight);
		page.Close();
	}

	[AvaloniaTest]
	public async Task Session_pencil_opens_focused_editor_with_the_selected_title()
	{
		(var vm, var workspace) = await CreateViewModelAsync(includeSession: true);
		using var window = new SettingsWindow(vm, new RecordingExternalLauncher()) { IsObjectEditor = true };
		window.InitialItemId = workspace.Id;
		window.InitialSubItemId = workspace.Sessions[0].Record.Id;

		await window.InitializeAsync();
		window.Show();
		await window.FocusSessionTitleWhenReadyAsync();

		window.FindControl<Border>("SettingsNavigation")!.IsVisible.ShouldBeFalse();
		window.Title.ShouldStartWith("Edit session");

		var projects = vm.ActiveSection.ShouldBeOfType<ProjectsSectionViewModel>();
		(projects.SelectedItem?.Id).ShouldBe(workspace.Id);
		(projects.SelectedItem?.SelectedSession?.Id).ShouldBe(workspace.Sessions[0].Record.Id);

		var title = window.GetVisualDescendants().OfType<TextBox>().Where(control => control.Name == "SessionTitleTextBox").ShouldHaveSingleItem();
		title.IsFocused.ShouldBeTrue();
		title.SelectionStart.ShouldBe(0);
		title.SelectionEnd.ShouldBe(title.Text?.Length ?? 0);
		var editorScroll = title.GetVisualAncestors().OfType<ScrollViewer>().First().ShouldBeOfType<ScrollViewer>();
		editorScroll.ShouldNotBeNull();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Appearance_places_icon_options_in_general_and_diagnostics_in_the_fourth_tab()
	{
		var (vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		try
		{
			window.InitialSection = SettingsSection.Appearance;
			await window.InitializeAsync();
			window.Show();
			await DrainUiFourTimesAsync();
			window.UpdateLayout();
			var tabs = window.GetVisualDescendants().OfType<TabControl>().Single();
			tabs.Items.OfType<TabItem>().Select(tab => tab.Header).ShouldBe([
				"General", "Terminal theme", "Notifications", "PACT Dev Tools"]);
			window.GetVisualDescendants().OfType<CheckBox>()
				.Where(checkBox => checkBox.IsEffectivelyVisible).Select(checkBox => checkBox.Content)
				.ShouldBe(["Show favicons", "Show agent icons"]);

			tabs.SelectedIndex = 3;
			await DrainUiFourTimesAsync();
			window.UpdateLayout();
			window.GetVisualDescendants().OfType<CheckBox>()
				.Where(checkBox => checkBox.IsEffectivelyVisible).Select(checkBox => checkBox.Content)
				.ShouldBe(["Show selected tab details", "Show external process metrics"]);
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public async Task Selecting_a_terminal_profile_previews_its_colors_before_saving()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		try
		{
			window.InitialSection = SettingsSection.Appearance;
			await window.InitializeAsync();
			window.Show();
			var appearance = vm.ActiveSection.ShouldBeOfType<AppearanceSectionViewModel>();
			appearance.LoadProfiles("""{"profiles":{"list":[{"name":"Sample","background":"#123456"}]}}""");
			window.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 1;
			await DrainUiFourTimesAsync();
			window.UpdateLayout();
			var picker = window.GetVisualDescendants().OfType<ComboBox>().Single(box => Equals(box.Tag, "TerminalProfile"));
			picker.SelectedIndex.ShouldBe(-1);
			appearance.IsDirty.ShouldBeFalse();
			picker.SelectedIndex = 0;
			await DrainUiTwiceAsync();
			appearance.PreviewBackground.ShouldBe("#123456");
			appearance.IsDirty.ShouldBeTrue();
			await appearance.ReloadAsync(CancellationToken.None);
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public async Task General_settings_offer_application_level_sections()
	{
		var (vm, _) = await CreateViewModelAsync(includeSession: false);
		using var window = CreateWindow(vm);
		window.InitialSection = SettingsSection.Appearance;
		await window.InitializeAsync();
		var navigation = window.FindControl<StackPanel>("SectionList")!;
		navigation.Children.OfType<TextBlock>().Select(heading => heading.Text).ShouldBe([
			"Application", "Agents", "Commands and templates", "Reviews", "Web pages"]);
		var buttons = navigation.Children.OfType<Button>().ToArray();
		var terminalProfiles = Array.FindIndex(buttons, button => Equals(button.Content, "Terminal profiles"));
		buttons.Skip(terminalProfiles + 1).Take(2).Select(AutomationProperties.GetName).ShouldBe(["Skill catalog", "MCP catalog"]);
		var sections = buttons.Select(button => button.Tag).OfType<SettingsSectionViewModelBase>();
		sections.Select(section => section.NavigationLabel).ShouldBe([
			"Appearance", "Terminal profiles", "Saved prompts", "Git actions",
			"Review types", "Reviewers", "Saved links", "Monitored sites"]);
	}

	[AvaloniaTest]
	public async Task Order_arrows_move_the_selected_tab_and_save_its_new_position()
	{
		var (vm, _) = await CreateViewModelAsync();
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		using var window = CreateWindow(vm);
		try
		{
			await window.InitializeAsync();
			window.Show();
			foreach (var id in new[] { SettingsSection.LaunchProfiles, SettingsSection.PromptTemplates, SettingsSection.WebLinkTemplates })
			{
				var section = vm.Sections.Single(item => item.Section == id);
				window.SelectSection(section);
				await DrainUiFourTimesAsync();
				var tabs = window.GetVisualDescendants().OfType<SelectingItemsControl>()
					.Single(control => control.IsEffectivelyVisible && control.SelectedItem is SettingsItemViewModelBase);
				var first = tabs.SelectedItem;
				var right = window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "▶"));
				right.IsEffectivelyEnabled.ShouldBeTrue();
				var point = right.TranslatePoint(new Point(right.Bounds.Width / 2, right.Bounds.Height / 2), window)!.Value;
				window.MouseDown(point, MouseButton.Left);
				window.MouseUp(point, MouseButton.Left);
				await DrainUiFourTimesAsync();
				tabs.SelectedItem.ShouldBeSameAs(first);
				tabs.SelectedIndex.ShouldBe(1);
				(await section.SaveAsync(CancellationToken.None)).ShouldBeTrue();
			}
			window.Close();
		}
		finally
		{
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public async Task Repeated_entry_sections_render_horizontal_tab_strips_with_visible_add_actions()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();

		foreach (var sectionId in new[]
				 {
					 SettingsSection.LaunchProfiles,
					 SettingsSection.WebLinkTemplates,
					 SettingsSection.WebMonitoringRules,
					 SettingsSection.Scenarios
				 })
		{
			var section = vm.Sections.Single(item => item.Section == sectionId);
			window.SelectSection(section);
			window.UpdateLayout();
			await DrainUiFourTimesAsync();

			object items = section switch
			{
				LaunchProfilesSectionViewModel launch => launch.Items,
				WebLinkTemplatesSectionViewModel links => links.Items,
				WebMonitoringRulesSectionViewModel monitoring => monitoring.Items,
				ScenariosSectionViewModel scenarios => scenarios.Items,
				_ => throw new InvalidOperationException()
			};
			AssertTabEditor(window, items);
			AssertVisibleButton(window, "AddItem", section);
		}

		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_tabs_add_and_select_a_new_rule()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var before = section.Items.Count;

		var add = window.GetVisualDescendants()
			.OfType<Button>()
			.Where(button =>
				Equals(button.Tag, "AddItem")
				&& ReferenceEquals(button.DataContext, section))
			.ShouldHaveSingleItem();
		add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await DrainUiFourTimesAsync();

		section.Items.Count.ShouldBe(before + 1);
		var added =
			section.SelectedItem.ShouldBeOfType<WebMonitorRuleItemViewModel>();
		var tabs = window.GetVisualDescendants()
			.OfType<ListBox>()
			.Where(control => ReferenceEquals(control.ItemsSource, section.Items))
			.ShouldHaveSingleItem();
		tabs.SelectedItem.ShouldBeSameAs(added);

		await section.ReloadAsync(CancellationToken.None);
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_delete_button_removes_selected_rule_and_selects_remaining_tab()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(
			vm,
			answers: new Queue<MessageDialogResult>([MessageDialogResult.Yes]));
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var before = section.Items.Count;
		var removed = section.SelectedItem.ShouldNotBeNull();
		var tabs = window.GetVisualDescendants()
			.OfType<ListBox>()
			.Where(control => ReferenceEquals(control.ItemsSource, section.Items))
			.ShouldHaveSingleItem();
		var delete = window.GetVisualDescendants()
			.OfType<Button>()
			.Where(button =>
				Equals(button.Tag, "Delete")
				&& ReferenceEquals(button.DataContext, removed))
			.ShouldHaveSingleItem();

		delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => section.Items.Count == before - 1);
		await DrainUiFourTimesAsync();

		section.SelectedItem.ShouldNotBeNull();
		section.SelectedItem.ShouldNotBeSameAs(removed);
		tabs.SelectedItem.ShouldBeSameAs(section.SelectedItem);
		section.SelectedItem.TabHeader.ShouldNotBe(removed.TabHeader);
		section.IsDirty.ShouldBeTrue();

		await section.ReloadAsync(CancellationToken.None);
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_source_dropdowns_are_role_specific_and_revision_selection_is_two_way()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var item =
			section.SelectedItem.ShouldBeOfType<WebMonitorRuleItemViewModel>();
		var activitySource =
			FindNamed<ComboBox>(window, "WebMonitorActivitySourceComboBox");
		var revisionSource =
			FindNamed<ComboBox>(window, "WebMonitorRevisionSourceComboBox");

		activitySource.ItemsSource!.Cast<WebMonitorValueSource>().ShouldBe([
			WebMonitorValueSource.Exists,
			WebMonitorValueSource.Count,
			WebMonitorValueSource.Text,
			WebMonitorValueSource.Attribute
		]);
		revisionSource.ItemsSource!.Cast<WebMonitorValueSource>().ShouldBe([
			WebMonitorValueSource.Text,
			WebMonitorValueSource.Attribute
		]);

		revisionSource.SelectedItem = WebMonitorValueSource.Attribute;
		await DrainUiFourTimesAsync();
		item.RevisionExtractor.Source.ShouldBe(WebMonitorValueSource.Attribute);

		item.RevisionExtractor.Source = WebMonitorValueSource.Text;
		await DrainUiFourTimesAsync();
		revisionSource.SelectedItem.ShouldBe(WebMonitorValueSource.Text);
		window.Close();
	}

	[AvaloniaTest]
	public async Task Persisted_invalid_revision_source_remains_unchanged_and_visible_as_validation_error()
	{
		(var vm, _) = await CreateViewModelAsync();
		var filePath = new AppPaths(_root).WebMonitorRulesPath;
		var root = JsonNode.Parse(await File.ReadAllTextAsync(filePath))!.AsArray();
		root[0]!["revision"]!["source"] = "count";
		await File.WriteAllTextAsync(
			filePath,
			root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var item =
			section.SelectedItem.ShouldBeOfType<WebMonitorRuleItemViewModel>();
		var revisionSource =
			FindNamed<ComboBox>(window, "WebMonitorRevisionSourceComboBox");
		var warning =
			FindNamed<TextBlock>(window, "WebMonitorRevisionSourceWarningText");

		revisionSource.ItemsSource!.Cast<WebMonitorValueSource>().ShouldBe([
			WebMonitorValueSource.Text,
			WebMonitorValueSource.Attribute
		]);
		revisionSource.SelectedItem.ShouldBeNull();
		item.RevisionExtractor.Source.ShouldBe(WebMonitorValueSource.Count);
		((string?)item.Node["revision"]!["source"]).ShouldBe("count");
		warning.IsEffectivelyVisible.ShouldBeTrue();
		(warning.Text ?? string.Empty).ShouldContain("Count");
		section.IsDirty.ShouldBeFalse();

		(await section.SaveAsync(CancellationToken.None)).ShouldBeFalse();
		(section.StatusText ?? string.Empty).ShouldContain("Revision extractors");
		(section.StatusText ?? string.Empty).ShouldContain("text or attribute");
		item.RevisionExtractor.Source.ShouldBe(WebMonitorValueSource.Count);
		((string?)item.Node["revision"]!["source"]).ShouldBe("count");
		window.Close();
	}

	[AvaloniaTest]
	public async Task Persisted_unknown_revision_source_has_no_selection_and_is_not_rewritten_on_load()
	{
		(var vm, _) = await CreateViewModelAsync();
		var filePath = new AppPaths(_root).WebMonitorRulesPath;
		var root = JsonNode.Parse(await File.ReadAllTextAsync(filePath))!.AsArray();
		root[0]!["revision"]!["source"] = "future-source";
		await File.WriteAllTextAsync(
			filePath,
			root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var item =
			section.SelectedItem.ShouldBeOfType<WebMonitorRuleItemViewModel>();
		var revisionSource =
			FindNamed<ComboBox>(window, "WebMonitorRevisionSourceComboBox");
		var warning =
			FindNamed<TextBlock>(window, "WebMonitorRevisionSourceWarningText");

		revisionSource.SelectedItem.ShouldBeNull();
		item.RevisionExtractor.Source.ShouldBeNull();
		warning.IsEffectivelyVisible.ShouldBeTrue();
		(warning.Text ?? string.Empty).ShouldContain("future-source");
		((string?)item.Node["revision"]!["source"]).ShouldBe("future-source");
		section.IsDirty.ShouldBeFalse();

		(await section.SaveAsync(CancellationToken.None)).ShouldBeFalse();
		(section.StatusText ?? string.Empty).ShouldContain("future-source");
		((string?)item.Node["revision"]!["source"]).ShouldBe("future-source");
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_form_binds_all_fields_and_preserves_unknown_extractor_json()
	{
		(var vm, _) = await CreateViewModelAsync();
		var filePath = new AppPaths(_root).WebMonitorRulesPath;
		var root = JsonNode.Parse(await File.ReadAllTextAsync(filePath))!.AsArray();
		root[0]!["activity"]!["futureActivity"] = "keep-activity";
		root[0]!["revision"]!["futureRevision"] = "keep-revision";
		await File.WriteAllTextAsync(
			filePath,
			root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var item =
			section.SelectedItem.ShouldBeOfType<WebMonitorRuleItemViewModel>();

		var enabled = FindNamed<CheckBox>(window, "WebMonitorEnabledCheckBox");
		var id = FindNamed<TextBox>(window, "WebMonitorIdTextBox");
		var title = FindNamed<TextBox>(window, "WebMonitorTitleTextBox");
		var url = FindNamed<TextBox>(window, "WebMonitorUrlPatternTextBox");
		var interval = FindNamed<TextBox>(window, "WebMonitorIntervalTextBox");
		var activityEnabled =
			FindNamed<CheckBox>(window, "WebMonitorActivityEnabledCheckBox");
		var activitySelector =
			FindNamed<TextBox>(window, "WebMonitorActivitySelectorTextBox");
		var activitySource =
			FindNamed<ComboBox>(window, "WebMonitorActivitySourceComboBox");
		var activityAttribute =
			FindNamed<TextBox>(window, "WebMonitorActivityAttributeNameTextBox");
		var activityPattern =
			FindNamed<TextBox>(window, "WebMonitorActivityMatchPatternTextBox");
		var revisionEnabled =
			FindNamed<CheckBox>(window, "WebMonitorRevisionEnabledCheckBox");
		var revisionSelector =
			FindNamed<TextBox>(window, "WebMonitorRevisionSelectorTextBox");
		var revisionSource =
			FindNamed<ComboBox>(window, "WebMonitorRevisionSourceComboBox");
		var revisionAttribute =
			FindNamed<TextBox>(window, "WebMonitorRevisionAttributeNameTextBox");
		var revisionPattern =
			FindNamed<TextBox>(window, "WebMonitorRevisionMatchPatternTextBox");
		var revisionGroup =
			FindNamed<TextBox>(window, "WebMonitorRevisionCaptureGroupTextBox");

		activityEnabled.IsChecked = false;
		revisionEnabled.IsChecked = false;
		await DrainUiFourTimesAsync();
		item.HasActivityExtractor.ShouldBeFalse();
		item.HasRevisionExtractor.ShouldBeFalse();
		((string?)item.Node["activity"]!["futureActivity"]).ShouldBe("keep-activity");
		((string?)item.Node["revision"]!["futureRevision"]).ShouldBe("keep-revision");
		activityEnabled.IsChecked = true;
		revisionEnabled.IsChecked = true;
		await DrainUiFourTimesAsync();

		enabled.IsChecked = true;
		id.Text = "rule-from-form";
		title.Text = "Rule from form";
		url.Text = "^https://example\\.test/";
		interval.Text = "45";
		activitySelector.Text = ".running";
		activitySource.SelectedItem = WebMonitorValueSource.Attribute;
		activityAttribute.Text = "data-state";
		activityPattern.Text = "^running$";
		revisionSelector.Text = ".latest-build";
		revisionSource.SelectedItem = WebMonitorValueSource.Attribute;
		revisionAttribute.Text = "data-build";
		revisionPattern.Text = "build-(\\d+)";
		revisionGroup.Text = "1";
		await DrainUiFourTimesAsync();

		item.Enabled.ShouldBeTrue();
		item.Id.ShouldBe("rule-from-form");
		item.Title.ShouldBe("Rule from form");
		item.UrlPattern.ShouldBe("^https://example\\.test/");
		item.PollIntervalSecondsText.ShouldBe("45");
		item.HasActivityExtractor.ShouldBeTrue();
		item.ActivityExtractor.Selector.ShouldBe(".running");
		item.ActivityExtractor.Source.ShouldBe(WebMonitorValueSource.Attribute);
		item.ActivityExtractor.AttributeName.ShouldBe("data-state");
		item.ActivityExtractor.MatchPattern.ShouldBe("^running$");
		activityAttribute.IsEffectivelyVisible.ShouldBeTrue();
		activityPattern.IsEffectivelyVisible.ShouldBeTrue();
		item.HasRevisionExtractor.ShouldBeTrue();
		item.RevisionExtractor.Selector.ShouldBe(".latest-build");
		item.RevisionExtractor.Source.ShouldBe(WebMonitorValueSource.Attribute);
		item.RevisionExtractor.AttributeName.ShouldBe("data-build");
		item.RevisionExtractor.MatchPattern.ShouldBe("build-(\\d+)");
		item.RevisionExtractor.CaptureGroupText.ShouldBe("1");
		revisionAttribute.IsEffectivelyVisible.ShouldBeTrue();
		revisionPattern.IsEffectivelyVisible.ShouldBeTrue();
		revisionGroup.IsEffectivelyVisible.ShouldBeTrue();

		item.Enabled = false;
		item.Id = "rule-from-view-model";
		item.Title = "Rule from view model";
		item.UrlPattern = "^https://changed\\.example/";
		item.PollIntervalSecondsText = "60";
		item.ActivityExtractor.Selector = ".view-model-running";
		item.ActivityExtractor.Source = WebMonitorValueSource.Text;
		item.ActivityExtractor.MatchPattern = "^busy$";
		item.RevisionExtractor.Selector = ".view-model-revision";
		item.RevisionExtractor.Source = WebMonitorValueSource.Attribute;
		item.RevisionExtractor.AttributeName = "data-revision";
		item.RevisionExtractor.MatchPattern = "(build)-(\\d+)";
		item.RevisionExtractor.CaptureGroupText = "2";
		await DrainUiFourTimesAsync();

		enabled.IsChecked.ShouldBe(false);
		id.Text.ShouldBe("rule-from-view-model");
		title.Text.ShouldBe("Rule from view model");
		url.Text.ShouldBe("^https://changed\\.example/");
		interval.Text.ShouldBe("60");
		activitySelector.Text.ShouldBe(".view-model-running");
		activitySource.SelectedItem.ShouldBe(WebMonitorValueSource.Text);
		activityAttribute.IsEffectivelyVisible.ShouldBeFalse();
		activityPattern.Text.ShouldBe("^busy$");
		activityPattern.IsEffectivelyVisible.ShouldBeTrue();
		revisionSelector.Text.ShouldBe(".view-model-revision");
		revisionSource.SelectedItem.ShouldBe(WebMonitorValueSource.Attribute);
		revisionAttribute.Text.ShouldBe("data-revision");
		revisionPattern.Text.ShouldBe("(build)-(\\d+)");
		revisionGroup.Text.ShouldBe("2");

		item.ActivityExtractor.Source = WebMonitorValueSource.Count;
		item.RevisionExtractor.Source = WebMonitorValueSource.Text;
		await DrainUiFourTimesAsync();

		activitySource.SelectedItem.ShouldBe(WebMonitorValueSource.Count);
		activityAttribute.IsEffectivelyVisible.ShouldBeFalse();
		activityPattern.IsEffectivelyVisible.ShouldBeFalse();
		revisionSource.SelectedItem.ShouldBe(WebMonitorValueSource.Text);
		revisionAttribute.IsEffectivelyVisible.ShouldBeFalse();
		revisionPattern.IsEffectivelyVisible.ShouldBeTrue();
		revisionGroup.IsEffectivelyVisible.ShouldBeTrue();

		(await section.SaveAsync(CancellationToken.None)).ShouldBeTrue();
		var saved = JsonNode.Parse(await File.ReadAllTextAsync(filePath))!
			.AsArray()[0]!.AsObject();
		((string?)saved["activity"]!["futureActivity"]).ShouldBe("keep-activity");
		((string?)saved["revision"]!["futureRevision"]).ShouldBe("keep-revision");
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_marker_and_test_button_show_success_without_dirtying_section()
	{
		var calls = 0;
		(var vm, _) = await CreateViewModelAsync(
			testCurrentWebTabAsync: (rule, _) =>
			{
				calls++;
				return Task.FromResult(new WebMonitorTestResult(
					UrlMatched: true,
					Activity: true,
					Revision: "1842",
					Error: null));
			});
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();

		var marker = FindNamed<TextBlock>(window, "WebMonitorMarkerWarningText");
		marker.IsEffectivelyVisible.ShouldBeTrue();
		(marker.Text ?? string.Empty).ShouldContain("CHANGE-ME-");
		var test = FindNamed<Button>(window, "WebMonitorTestButton");
		ToolTip.GetTip(test).ShouldBe("Evaluate this rule once against the selected loaded web tab");
		test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => section.TestResultMessage is not null);
		await DrainUiFourTimesAsync();

		calls.ShouldBe(1);
		(section.TestResultMessage ?? string.Empty).ShouldContain("matched");
		(section.TestResultMessage ?? string.Empty).ShouldContain("true");
		(section.TestResultMessage ?? string.Empty).ShouldContain("1842");
		section.IsDirty.ShouldBeFalse();
		var result = FindNamed<TextBlock>(window, "WebMonitorTestResultText");
		result.IsEffectivelyVisible.ShouldBeTrue();
		result.TextWrapping.ShouldBe(TextWrapping.Wrap);
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_test_button_renders_delegate_error()
	{
		var calls = 0;
		(var vm, _) = await CreateViewModelAsync(
			testCurrentWebTabAsync: (_, _) =>
			{
				calls++;
				return Task.FromResult(new WebMonitorTestResult(
					UrlMatched: false,
					Activity: null,
					Revision: null,
					Error: "No loaded web tab is selected."));
			});
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();

		FindNamed<Button>(window, "WebMonitorTestButton")
			.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => section.TestResultMessage is not null);
		await DrainUiFourTimesAsync();

		calls.ShouldBe(1);
		FindNamed<TextBlock>(window, "WebMonitorTestResultText").Text
			.ShouldBe("No loaded web tab is selected.");
		section.IsDirty.ShouldBeFalse();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_test_button_disables_reentry_until_current_test_finishes()
	{
		var calls = 0;
		TaskCompletionSource<WebMonitorTestResult> pending =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		(var vm, _) = await CreateViewModelAsync(
			testCurrentWebTabAsync: (_, _) =>
			{
				calls++;
				return pending.Task;
			});
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var test = FindNamed<Button>(window, "WebMonitorTestButton");

		test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => calls == 1);
		await DrainUiFourTimesAsync();
		section.IsTestInProgress.ShouldBeTrue();
		test.IsEnabled.ShouldBeFalse();

		test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await DrainUiFourTimesAsync();
		calls.ShouldBe(1);

		pending.SetResult(new WebMonitorTestResult(
			UrlMatched: true,
			Activity: false,
			Revision: "done",
			Error: null));
		await WaitUntilAsync(() => !section.IsTestInProgress);
		(section.TestResultMessage ?? string.Empty).ShouldContain("done");
		test.IsEnabled.ShouldBeTrue();
		section.IsDirty.ShouldBeFalse();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_selection_change_cancels_test_and_ignores_stale_completion()
	{
		var calls = 0;
		CancellationToken observedToken = default;
		TaskCompletionSource<WebMonitorTestResult> pending =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		(var vm, _) = await CreateViewModelAsync(
			testCurrentWebTabAsync: (_, token) =>
			{
				calls++;
				observedToken = token;
				return pending.Task;
			});
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var next =
			section.Items[1].ShouldBeOfType<WebMonitorRuleItemViewModel>();

		FindNamed<Button>(window, "WebMonitorTestButton")
			.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => calls == 1);
		section.SelectedItem = next;
		await DrainUiFourTimesAsync();

		observedToken.IsCancellationRequested.ShouldBeTrue();
		section.IsTestInProgress.ShouldBeFalse();
		section.TestResultMessage.ShouldBeNull();
		pending.SetResult(new WebMonitorTestResult(
			UrlMatched: true,
			Activity: true,
			Revision: "stale",
			Error: null));
		await DrainUiFourTimesAsync();
		section.TestResultMessage.ShouldBeNull();
		section.IsDirty.ShouldBeFalse();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_revert_cancels_test_and_ignores_stale_completion()
	{
		var calls = 0;
		CancellationToken observedToken = default;
		TaskCompletionSource<WebMonitorTestResult> pending =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		(var vm, _) = await CreateViewModelAsync(
			testCurrentWebTabAsync: (_, token) =>
			{
				calls++;
				observedToken = token;
				return pending.Task;
			});
		using var window = CreateWindow(
			vm,
			answers: new Queue<MessageDialogResult>([MessageDialogResult.Yes]));
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		section.SelectedItem.ShouldBeOfType<WebMonitorRuleItemViewModel>().Title =
			"Dirty while testing";

		FindNamed<Button>(window, "WebMonitorTestButton")
			.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => calls == 1);
		window.FindControl<Button>("RevertButton")!
			.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => !section.IsDirty);
		await DrainUiFourTimesAsync();

		observedToken.IsCancellationRequested.ShouldBeTrue();
		section.IsTestInProgress.ShouldBeFalse();
		section.TestResultMessage.ShouldBeNull();
		pending.SetResult(new WebMonitorTestResult(
			UrlMatched: true,
			Activity: true,
			Revision: "stale",
			Error: null));
		await DrainUiFourTimesAsync();
		section.TestResultMessage.ShouldBeNull();
		section.IsDirty.ShouldBeFalse();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_window_close_cancels_test_and_ignores_stale_completion()
	{
		var calls = 0;
		CancellationToken observedToken = default;
		TaskCompletionSource<WebMonitorTestResult> pending =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		(var vm, _) = await CreateViewModelAsync(
			testCurrentWebTabAsync: (_, token) =>
			{
				calls++;
				observedToken = token;
				return pending.Task;
			});
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();

		FindNamed<Button>(window, "WebMonitorTestButton")
			.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => calls == 1);
		window.Close();
		await DrainUiFourTimesAsync();

		observedToken.IsCancellationRequested.ShouldBeTrue();
		window.IsVisible.ShouldBeFalse();
		pending.SetResult(new WebMonitorTestResult(
			UrlMatched: true,
			Activity: true,
			Revision: "stale",
			Error: null));
		await DrainUiFourTimesAsync();
		section.TestResultMessage.ShouldBeNull();
		section.IsDirty.ShouldBeFalse();
	}

	[AvaloniaTest]
	public async Task Web_monitoring_revert_and_raw_json_keep_existing_section_conventions()
	{
		(var vm, _) = await CreateViewModelAsync();
		RecordingExternalLauncher launcher = new();
		Queue<MessageDialogResult> answers = new(
			[MessageDialogResult.No, MessageDialogResult.Yes]);
		using var window = CreateWindow(vm, launcher, answers);
		await window.InitializeAsync();
		window.Show();
		var section = ActivateWebMonitoring(vm, window);
		await DrainUiFourTimesAsync();
		var item =
			section.SelectedItem.ShouldBeOfType<WebMonitorRuleItemViewModel>();
		var savedTitle = item.Title;
		item.Title = "Unsaved monitoring title";

		(await window.OpenRawJsonAsync()).ShouldBeTrue();
		launcher.OpenedFiles.ShouldBe([section.FilePath]);
		section.IsDirty.ShouldBeTrue();

		var revert = window.FindControl<Button>("RevertButton").ShouldBeOfType<Button>();
		revert.Content.ShouldBe("Revert");
		revert.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await WaitUntilAsync(() => !section.IsDirty);
		await DrainUiFourTimesAsync();

		section.SelectedItem.ShouldBeOfType<WebMonitorRuleItemViewModel>().Title
			.ShouldBe(savedTitle);
		window.Close();
	}

	[AvaloniaTest]
	public async Task Raw_json_launch_failure_is_projected_through_the_settings_reporter()
	{
		(var vm, _) = await CreateViewModelAsync();
		TaskCompletionSource<Exception> projected = new(
			TaskCreationOptions.RunContinuationsAsynchronously);
		ObservedTaskGroup eventTasks = new(static (_, _) => Task.CompletedTask);
		using var window = CreateWindow(
			vm,
			new ThrowingExternalLauncher(),
			eventTasks: eventTasks,
			reportUserFailureAsync: exception =>
			{
				projected.TrySetResult(exception);
				return Task.CompletedTask;
			});
		await window.InitializeAsync();
		window.Show();

		window.FindControl<Button>("OpenRawJsonButton")!
			.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		await eventTasks.CompleteAndDrainAsync();

		(await projected.Task).Message.ShouldBe("launcher failed");
		window.Close();
	}

	[AvaloniaTest]
	public async Task Prompt_and_git_editors_render_both_tab_levels_with_visible_labels_and_actions()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();

		var prompts = vm.Sections.Single(section => section.Section == SettingsSection.PromptTemplates).ShouldBeOfType<PromptTemplatesSectionViewModel>();
		window.SelectSection(prompts);
		window.UpdateLayout();
		await DrainUiFourTimesAsync();
		var promptGroups = window.GetVisualDescendants()
			.OfType<TabControl>()
			.Where(tabs => ReferenceEquals(tabs.ItemsSource, prompts.Groups))
			.ShouldHaveSingleItem();
		window.TryGetResource(
			"SettingsPrimaryTabItemTheme",
			window.ActualThemeVariant,
			out var primaryTabTheme).ShouldBeTrue();
		window.TryGetResource(
			"SettingsSecondaryTabItemTheme",
			window.ActualThemeVariant,
			out var secondaryTabTheme).ShouldBeTrue();
		promptGroups.ItemContainerTheme.ShouldBeSameAs(primaryTabTheme);
		var promptHeader = promptGroups.ItemTemplate!.Build(prompts.Groups[0]).ShouldBeAssignableTo<Control>()!;
		promptHeader.DataContext = prompts.Groups[0];
		var promptHeaderText = promptHeader.ShouldBeOfType<TextBlock>();
		promptHeaderText.Text.ShouldBe(prompts.Groups[0].Label);
		(promptHeaderText.Padding.Left <= 8).ShouldBeTrue();
		(promptHeaderText.Padding.Top <= 4).ShouldBeTrue();
		var promptContent = promptGroups.ContentTemplate!.Build(prompts.SelectedGroup).ShouldBeAssignableTo<Control>()!;
		promptContent.DataContext = prompts.SelectedGroup;
		var promptItems = promptContent.GetVisualDescendants()
			.OfType<TabControl>()
			.Where(tabs => ReferenceEquals(tabs.ItemsSource, prompts.SelectedGroup!.Items))
			.ShouldHaveSingleItem();
		promptItems.ItemContainerTheme.ShouldBeSameAs(secondaryTabTheme);
		promptItems.SelectedItem.ShouldBeSameAs(prompts.SelectedGroup.SelectedItem);
		AssertVisibleButton(promptContent, "AddPrompt", prompts.SelectedGroup);

		var git = vm.Sections.Single(section => section.Section == SettingsSection.GitHelpers).ShouldBeOfType<GitHelpersSectionViewModel>();
		window.TryGetResource("GitHelpersSectionTemplate", window.ActualThemeVariant, out var gitResource).ShouldBeTrue();
		var gitTemplate = gitResource.ShouldBeAssignableTo<IDataTemplate>()!;
		var gitRoot = gitTemplate.Build(git).ShouldBeAssignableTo<Control>()!;
		gitRoot.DataContext = git;
		var gitTopTabs = gitRoot.GetVisualDescendants().OfType<TabControl>().ShouldHaveSingleItem();
		gitTopTabs.Items
			.OfType<TabItem>()
			.ShouldAllBe(tab => ReferenceEquals(tab.Theme, primaryTabTheme));
		var buttonsTab = gitTopTabs.Items[0].ShouldBeOfType<TabItem>();
		buttonsTab.Header.ShouldBeOfType<TextBlock>().Text.ShouldBe("Buttons");
		var buttonsContent = buttonsTab.Content.ShouldBeAssignableTo<Control>()!;
		var commandTabs = buttonsContent.GetVisualDescendants()
			.OfType<TabControl>()
			.Where(tabs => ReferenceEquals(tabs.ItemsSource, git.CommandItems))
			.ShouldHaveSingleItem();
		commandTabs.ItemContainerTheme.ShouldBeSameAs(secondaryTabTheme);
		commandTabs.SelectedItem.ShouldBeSameAs(git.SelectedCommandItem);
		AssertVisibleButton(buttonsContent, "AddGitCommand", git);

		var moveLeft = buttonsContent.GetVisualDescendants()
			.OfType<Button>()
			.Where(button => Equals(button.Tag, "MoveGitCommandLeft"))
			.ShouldHaveSingleItem();
		var moveRight = buttonsContent.GetVisualDescendants()
			.OfType<Button>()
			.Where(button => Equals(button.Tag, "MoveGitCommandRight"))
			.ShouldHaveSingleItem();
		moveLeft.IsEnabled.ShouldBeFalse();
		moveRight.IsEnabled.ShouldBeTrue();
		ToolTip.GetTip(moveLeft).ShouldBe("Move selected command left");
		ToolTip.GetTip(moveRight).ShouldBe("Move selected command right");

		window.Close();
	}

	[AvaloniaTest]
	public async Task Viewing_reviewer_ids_and_switching_between_agents_keeps_settings_clean()
	{
		var (vm, _) = await CreateViewModelAsync();
		var store = new SettingsFileStore(_root);
		var profiles = JsonNode.Parse(await store.ReadAsync("review-profiles.json", CancellationToken.None))!.AsArray();
		profiles.Add(JsonNode.Parse("""{"id":"custom","kind":"codex","displayName":"Wrapper","commandTemplate":"company-cli --resume"}"""));
		await store.SaveAsync("review-profiles.json", profiles.ToJsonString(), CancellationToken.None);
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		using var window = CreateWindow(vm);
		try
		{
			window.InitialSection = SettingsSection.ReviewProfiles;
			await window.InitializeAsync();
			window.Show();
			await DrainUiFourTimesAsync();
			var section = vm.ActiveSection.ShouldBeOfType<ReviewProfilesSectionViewModel>();
			var original = section.Items.Cast<ReviewProfileItemViewModel>()
				.Select(item => (item.Id, item.Kind, item.CommandTemplate)).ToArray();
			var changes = new List<string>();
			foreach (var item in section.Items)
			{
				item.PropertyChanged += (_, args) => changes.Add($"{item.TabHeader}: {args.PropertyName}");
			}
			var tabs = window.GetVisualDescendants().OfType<ListBox>().Single(list => ReferenceEquals(list.ItemsSource, section.Items));
			foreach (var profile in section.Items.Cast<ReviewProfileItemViewModel>().Append((ReviewProfileItemViewModel)section.Items[0]))
			{
				tabs.SelectedItem = profile;
				await DrainUiFourTimesAsync();
				var id = window.GetVisualDescendants().OfType<TextBox>()
					.Single(box => box.Name == "ReviewerIdTextBox");
				id.IsEffectivelyVisible.ShouldBeTrue();
				id.Text.ShouldBe(profile.Id);
				id.Focus();
				section.IsDirty.ShouldBeFalse(string.Join(", ", changes));
				vm.AnyDirty.ShouldBeFalse();
			}
			section.Items.Cast<ReviewProfileItemViewModel>()
				.Select(item => (item.Id, item.Kind, item.CommandTemplate)).ShouldBe(original);
			var idEditor = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "ReviewerIdTextBox");
			idEditor.Text = "edited-reviewer";
			await DrainUiFourTimesAsync();
			section.IsDirty.ShouldBeTrue();
			section.SelectedItem.ShouldBeOfType<ReviewProfileItemViewModel>().Id.ShouldBe("edited-reviewer");
			(await vm.SaveActiveSectionAsync(CancellationToken.None)).ShouldBeTrue();
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public async Task Visiting_terminal_template_tabs_does_not_mark_profiles_dirty()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();

		var launch = vm.Sections.Single(section => section.Section == SettingsSection.LaunchProfiles).ShouldBeOfType<LaunchProfilesSectionViewModel>();
		var changes = launch.Items.ToDictionary(
			profile => profile,
			_ => new List<string?>());
		foreach (var profile in launch.Items)
		{
			profile.PropertyChanged += (_, args) => changes[profile].Add(args.PropertyName);
		}

		vm.ActiveSection = launch;
		window.SelectSection(launch);
		await DrainUiFourTimesAsync();
		var tabs = window.GetVisualDescendants()
			.OfType<ListBox>()
			.Where(list => ReferenceEquals(list.ItemsSource, launch.Items))
			.ShouldHaveSingleItem();

		foreach (var profile in launch.Items.Take(3))
		{
			tabs.SelectedItem = profile;
			await DrainUiFourTimesAsync();
		}

		foreach (var profile in launch.Items)
		{
			profile.IsItemDirty.ShouldBeFalse(
				$"{profile.TabHeader}: {string.Join(", ", changes[profile])}");
		}
		launch.IsDirty.ShouldBeFalse();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Moving_a_git_command_keeps_its_tab_selected_and_editor_visible()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var resources = CreateWindow(vm);
		await resources.InitializeAsync();
		var git = vm.Sections.Single(section => section.Section == SettingsSection.GitHelpers).ShouldBeOfType<GitHelpersSectionViewModel>();
		resources.TryGetResource(
			"GitHelpersSectionTemplate",
			resources.ActualThemeVariant,
			out var resource).ShouldBeTrue();
		var gitRoot = resource.ShouldBeAssignableTo<IDataTemplate>()!.Build(git).ShouldBeAssignableTo<Control>()!;
		gitRoot.DataContext = git;
		var topTabs = gitRoot.GetVisualDescendants().OfType<TabControl>().ShouldHaveSingleItem();
		var buttonsContent = topTabs.Items[0].ShouldBeOfType<TabItem>()!.Content.ShouldBeAssignableTo<Control>()!;
		buttonsContent.DataContext = git;
		Window host = new() { Width = 900, Height = 700, Content = buttonsContent };
		host.Show();
		await DrainUiFourTimesAsync();
		var selected = git.SelectedCommandItem.ShouldBeAssignableTo<SettingsItemViewModelBase>()!;
		var commandTabs = host.GetVisualDescendants()
			.OfType<TabControl>()
			.Where(tabs => ReferenceEquals(tabs.ItemsSource, git.CommandItems))
			.ShouldHaveSingleItem();

		git.MoveSelectedCommand(1);
		await DrainUiFourTimesAsync();

		git.SelectedCommandItem.ShouldBeSameAs(selected);
		commandTabs.SelectedItem.ShouldBeSameAs(selected);
		commandTabs.IsEffectivelyVisible.ShouldBeTrue();
		host.Close();
	}

	[AvaloniaTest]
	public async Task Scenario_default_reviewer_selection_is_two_way_and_saveable()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		var scenarios = vm.Sections.Single(section => section.Section == SettingsSection.Scenarios).ShouldBeOfType<ScenariosSectionViewModel>();
		window.SelectSection(scenarios);
		await SettingsWindow.DrainUiQueueAsync();

		var scenario = scenarios.SelectedItem.ShouldBeOfType<ScenarioItemViewModel>();
		var selector = window.GetVisualDescendants()
			.OfType<CheckBox>()
			.Single(box => Equals(box.Content, "Strict review by default"));
		selector.IsChecked.ShouldBe(true);
		selector.IsChecked = false;
		await SettingsWindow.DrainUiQueueAsync();

		scenario.DefaultStrict.ShouldBeFalse();
		(await scenarios.SaveAsync(CancellationToken.None)).ShouldBeTrue();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Review_types_load_and_preserve_malformed_fields_when_other_values_are_edited()
	{
		(var vm, _) = await CreateViewModelAsync();
		var path = new AppPaths(_root).ScenariosPath;
		await File.WriteAllTextAsync(path, """
			[{"id":7,"kind":"reviewLoop","name":{},"defaultStrict":"true","legacy":42},
			 {"id":"code-review","kind":"reviewLoop","name":"Code review"}]
			""");
		using SettingsWindow window = new(vm, new RecordingExternalLauncher())
		{
			InitialSection = SettingsSection.Scenarios
		};
		await window.InitializeAsync();
		window.Show();
		await SettingsWindow.DrainUiQueueAsync();
		var section = vm.ActiveSection.ShouldBeOfType<ScenariosSectionViewModel>();
		var legacy = section.Items[0].ShouldBeOfType<ScenarioItemViewModel>();
		legacy.DefaultStrict.ShouldBeTrue();
		legacy.ReviewRules = "Check compatibility.";
		section.Items[1].ShouldBeOfType<ScenarioItemViewModel>().Name = "Check code";

		(await section.SaveAsync(CancellationToken.None)).ShouldBeTrue();

		var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsArray();
		var original = saved[0]!.AsObject();
		original["id"]!.GetValue<int>().ShouldBe(7);
		original["name"].ShouldBeOfType<JsonObject>().Count.ShouldBe(0);
		original["defaultStrict"]!.GetValue<string>().ShouldBe("true");
		original["legacy"]!.GetValue<int>().ShouldBe(42);
		original["reviewRules"]!.GetValue<string>().ShouldBe("Check compatibility.");
		saved[1]!["name"]!.GetValue<string>().ShouldBe("Check code");
		window.Close();
	}

	[AvaloniaTest]
	public async Task Large_settings_editor_keeps_footer_inside_the_window()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();
		window.SelectSection(vm.Sections.Single(section => section.Section == SettingsSection.Scenarios));
		await SettingsWindow.DrainUiQueueAsync();

		var save = window.FindControl<Button>("SaveButton").ShouldBeOfType<Button>();
		save.IsEffectivelyVisible.ShouldBeTrue();
		var savePosition = save.TranslatePoint(default, window).ShouldBeOfType<Point>();
		savePosition.Y.ShouldBeInRange(0, window.ClientSize.Height - save.Bounds.Height);

		window.Close();
	}

	[AvaloniaTest]
	public async Task Leaving_dirty_appearance_tab_can_return_or_save_before_switching()
	{
		var (vm, _) = await CreateViewModelAsync();
		Queue<MessageDialogResult> answers = new([MessageDialogResult.Cancel, MessageDialogResult.Yes]);
		using var window = CreateWindow(vm, answers: answers);
		FluentTheme theme = new();
		Application.Current!.Styles.Add(theme);
		try
		{
			window.InitialSection = SettingsSection.Appearance;
			await window.InitializeAsync();
			window.Show();
			window.UpdateLayout();
			var appearance = vm.ActiveSection.ShouldBeOfType<AppearanceSectionViewModel>();
			appearance.FontFamily = "Consolas";
			var tabs = window.GetVisualDescendants().OfType<TabControl>().Single();
			var next = tabs.ContainerFromIndex(1).ShouldBeOfType<TabItem>();
			var point = next.TranslatePoint(new Point(next.Bounds.Width / 2, next.Bounds.Height / 2), window)!.Value;

			window.MouseDown(point, MouseButton.Left);
			window.MouseUp(point, MouseButton.Left);
			await DrainUiTwiceAsync();
			tabs.SelectedIndex.ShouldBe(0);
			appearance.IsDirty.ShouldBeTrue();

			window.MouseDown(point, MouseButton.Left);
			window.MouseUp(point, MouseButton.Left);
			await WaitUntilAsync(() => vm.SavedAnyFile);
			tabs.SelectedIndex.ShouldBe(1);
			appearance.IsDirty.ShouldBeFalse();
		}
		finally
		{
			window.Close();
			Application.Current.Styles.Remove(theme);
		}
	}

	[AvaloniaTest]
	public async Task Dirty_section_switch_can_cancel_or_discard_and_reload()
	{
		(var vm, _) = await CreateViewModelAsync();
		Queue<MessageDialogResult> answers = new([MessageDialogResult.Cancel, MessageDialogResult.No]);
		using var window = CreateWindow(vm, answers: answers);
		await window.InitializeAsync();

		var launch = vm.Sections.Single(section => section.Section == SettingsSection.LaunchProfiles).ShouldBeOfType<LaunchProfilesSectionViewModel>();
		var first = launch.Items[0].ShouldBeOfType<ShellProfileItemViewModel>();
		var savedName = first.DisplayName;
		vm.ActiveSection = launch;
		window.SelectSection(launch);
		first.DisplayName = "Dirty name";

		var target = vm.Sections.Single(section => section.Section == SettingsSection.WebLinkTemplates);
		(await window.TrySelectSectionAsync(target)).ShouldBeFalse();
		vm.ActiveSection.ShouldBeSameAs(launch);
		first.DisplayName.ShouldBe("Dirty name");

		(await window.TrySelectSectionAsync(target)).ShouldBeTrue();
		vm.ActiveSection.ShouldBeSameAs(target);
		launch.IsDirty.ShouldBeFalse();
		launch.Items[0].ShouldBeOfType<ShellProfileItemViewModel>().DisplayName.ShouldBe(savedName);
	}

	[AvaloniaTest]
	public async Task Open_raw_json_honors_cancel_no_and_yes_without_losing_edits()
	{
		(var vm, _) = await CreateViewModelAsync();
		RecordingExternalLauncher launcher = new();
		Queue<MessageDialogResult> answers = new(
			[MessageDialogResult.Cancel, MessageDialogResult.No, MessageDialogResult.Yes]);
		using var window = CreateWindow(vm, launcher, answers);
		await window.InitializeAsync();

		var launch = ActivateLaunchProfiles(vm, window);
		var first = launch.Items[0].ShouldBeOfType<ShellProfileItemViewModel>();
		first.DisplayName = "Keep this edit";

		(await window.OpenRawJsonAsync()).ShouldBeFalse();
		launcher.OpenedFiles.ShouldBeEmpty();
		launch.IsDirty.ShouldBeTrue();

		(await window.OpenRawJsonAsync()).ShouldBeTrue();
		launcher.OpenedFiles.ShouldBe([launch.FilePath]);
		launch.IsDirty.ShouldBeTrue();

		(await window.OpenRawJsonAsync()).ShouldBeTrue();
		launcher.OpenedFiles.ShouldBe([launch.FilePath, launch.FilePath]);
		launch.IsDirty.ShouldBeFalse();
		window.SavedAnyFile.ShouldBeTrue();
	}

	[AvaloniaTest]
	public async Task Ctrl_s_saves_active_section_and_revert_tracks_dirty_state()
	{
		(var vm, _) = await CreateViewModelAsync();
		using var window = CreateWindow(vm);
		await window.InitializeAsync();
		window.Show();

		var launch = ActivateLaunchProfiles(vm, window);
		window.FindControl<Button>("RevertButton")!.IsEnabled.ShouldBeFalse();
		launch.Items[0].ShouldBeOfType<ShellProfileItemViewModel>().DisplayName = "Saved by shortcut";
		window.FindControl<Button>("RevertButton")!.IsEnabled.ShouldBeTrue();

		KeyEventArgs key = new()
		{
			RoutedEvent = InputElement.KeyDownEvent,
			Key = Key.S,
			KeyModifiers = KeyModifiers.Control
		};
		window.RaiseEvent(key);
		await SettingsWindow.DrainUiQueueAsync();
		await WaitUntilAsync(() => !launch.IsDirty);

		key.Handled.ShouldBeTrue();
		launch.IsDirty.ShouldBeFalse();
		window.SavedAnyFile.ShouldBeTrue();
		window.FindControl<Button>("RevertButton")!.IsEnabled.ShouldBeFalse();
		window.Close();
	}

	[AvaloniaTest]
	public async Task Escape_uses_the_close_discard_path()
	{
		(var vm, _) = await CreateViewModelAsync();
		Queue<MessageDialogResult> answers = new([MessageDialogResult.Cancel, MessageDialogResult.No]);
		using var window = CreateWindow(vm, answers: answers);
		await window.InitializeAsync();
		window.Show();
		var launch = ActivateLaunchProfiles(vm, window);
		launch.Items[0].ShouldBeOfType<ShellProfileItemViewModel>().DisplayName = "Unsaved";

		RaiseEscape(window);
		await DrainUiTwiceAsync();
		window.IsVisible.ShouldBeTrue();

		RaiseEscape(window);
		await DrainUiTwiceAsync();
		window.IsVisible.ShouldBeFalse();
	}

	[AvaloniaTest]
	public async Task Delete_uses_injected_owned_confirmation()
	{
		(var vm, _) = await CreateViewModelAsync();
		Queue<MessageDialogResult> answers = new([MessageDialogResult.No, MessageDialogResult.Yes]);
		using var window = CreateWindow(vm, answers: answers);
		await window.InitializeAsync();
		var launch = ActivateLaunchProfiles(vm, window);
		var item = launch.Items[0];
		var before = launch.Items.Count;

		(await window.TryDeleteItemAsync(item)).ShouldBeFalse();
		launch.Items.Count.ShouldBe(before);
		(await window.TryDeleteItemAsync(item)).ShouldBeTrue();
		launch.Items.Count.ShouldBe(before - 1);
	}

	private async Task<(SettingsWindowViewModel ViewModel, WorkspaceViewModel Workspace)> CreateViewModelAsync(
		bool includeSession = false,
		Func<WebMonitorRule, CancellationToken, Task<WebMonitorTestResult>>?
			testCurrentWebTabAsync = null,
		UpdatesSectionViewModel? updatesSection = null)
	{
		SettingsFileStore store = new(_root);
		await store.EnsureDefaultFilesAsync(CancellationToken.None);
		var projectRoot = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
		var now = DateTimeOffset.UtcNow;
		WorkspaceViewModel workspace = new(
			new ProjectRecord("project-1", "Project one", projectRoot, now, now, null),
			_ => false);
		if (includeSession)
		{
			workspace.Sessions.Add(new SessionViewModel(new SessionRecord(
				"session-1", AgentKind.Codex, "Codex session", projectRoot, "codex", null,
				SessionStatus.Running, now, now)));
		}

		SettingsWindowViewModel vm = new(
			store,
			() => [workspace],
			new FakeProjectSettingsEditor(),
			() => Task.FromResult<string?>(null),
			testCurrentWebTabAsync: testCurrentWebTabAsync,
			updatesSection: updatesSection);
		return (vm, workspace);
	}

	private static SettingsWindow CreateWindow(
		SettingsWindowViewModel vm,
		IExternalLauncher? launcher = null,
		Queue<MessageDialogResult>? answers = null,
		ObservedTaskGroup? eventTasks = null,
		Func<Exception, Task>? reportUserFailureAsync = null) => new SettingsWindow(
			vm,
			launcher ?? new RecordingExternalLauncher(),
			request => Task.FromResult(answers?.Dequeue() ?? request.DefaultResult),
			eventTasks: eventTasks,
			reportUserFailureAsync: reportUserFailureAsync);

	private static LaunchProfilesSectionViewModel ActivateLaunchProfiles(
		SettingsWindowViewModel vm,
		SettingsWindow window)
	{
		var launch = vm.Sections.Single(section => section.Section == SettingsSection.LaunchProfiles).ShouldBeOfType<LaunchProfilesSectionViewModel>();
		vm.ActiveSection = launch;
		window.SelectSection(launch);
		return launch;
	}

	private static WebMonitoringRulesSectionViewModel ActivateWebMonitoring(
		SettingsWindowViewModel vm,
		SettingsWindow window)
	{
		var monitoring = vm.Sections
			.Single(section => section.Section == SettingsSection.WebMonitoringRules)
			.ShouldBeOfType<WebMonitoringRulesSectionViewModel>();
		vm.ActiveSection = monitoring;
		window.SelectSection(monitoring);
		return monitoring;
	}

	private static TControl FindNamed<TControl>(Control root, string name)
		where TControl : Control => root.GetVisualDescendants()
			.OfType<TControl>()
			.Where(control => string.Equals(control.Name, name, StringComparison.Ordinal))
			.ShouldHaveSingleItem();

	private static void RaiseEscape(SettingsWindow window) => window.RaiseEvent(new KeyEventArgs
	{
		RoutedEvent = InputElement.KeyDownEvent,
		Key = Key.Escape
	});

	private static void AssertTabEditor(Control root, object itemsSource)
	{
		var tabs = root.GetVisualDescendants()
			.OfType<ListBox>()
			.Where(control => ReferenceEquals(control.ItemsSource, itemsSource))
			.ShouldHaveSingleItem();
		tabs.IsEffectivelyVisible.ShouldBeTrue();
		ScrollViewer.GetHorizontalScrollBarVisibility(tabs).ShouldBe(global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
		ScrollViewer.GetVerticalScrollBarVisibility(tabs).ShouldBe(global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
		var panel = tabs.ItemsPanel!.Build().ShouldBeOfType<StackPanel>();
		panel.Orientation.ShouldBe(Orientation.Horizontal);
		tabs.ItemContainerTheme.ShouldNotBeNull();
		var first = itemsSource.ShouldBeAssignableTo<System.Collections.IEnumerable>()!.Cast<object>().First();
		var header = tabs.ItemTemplate!.Build(first).ShouldBeAssignableTo<Control>()!;
		header.DataContext = first;
		string.IsNullOrWhiteSpace(header.ShouldBeOfType<TextBlock>().Text).ShouldBeFalse();
	}

	private static void AssertVisibleButton(Control root, string tag, object dataContext)
	{
		var button = root.GetVisualDescendants()
			.OfType<Button>()
			.Where(candidate =>
				Equals(candidate.Tag, tag)
				&& ReferenceEquals(candidate.DataContext, dataContext))
			.ShouldHaveSingleItem();
		button.IsEffectivelyVisible.ShouldBeTrue();
	}

	private static async Task DrainUiTwiceAsync()
	{
		await SettingsWindow.DrainUiQueueAsync();
		await SettingsWindow.DrainUiQueueAsync();
	}

	private static async Task DrainUiFourTimesAsync()
	{
		await DrainUiTwiceAsync();
		await DrainUiTwiceAsync();
	}

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
		while (!condition())
		{
			await Task.Delay(10, timeout.Token);
		}
	}

	private sealed class RecordingExternalLauncher : IExternalLauncher
	{
		public List<string> OpenedFiles { get; } = [];

		public Task OpenFileAsync(string path)
		{
			OpenedFiles.Add(path);
			return Task.CompletedTask;
		}

		public Task OpenHttpUriAsync(Uri uri) => Task.CompletedTask;
	}

	private sealed class ThrowingExternalLauncher : IExternalLauncher
	{
		public Task OpenFileAsync(string path) =>
			Task.FromException(new IOException("launcher failed"));

		public Task OpenHttpUriAsync(Uri uri) =>
			Task.FromException(new IOException("launcher failed"));
	}

	private sealed class FakeProjectSettingsEditor : IProjectSettingsEditor
	{
		public Task UpdateWebPageSettingsAsync(string id, RootWebPageSettingsEdit edit, CancellationToken ct) => throw new NotSupportedException();

		public Task UpdateProjectSettingsAsync(string projectId, ProjectSettingsEdit edit, CancellationToken ct) =>
			Task.CompletedTask;

		public Task UpdateSessionSettingsAsync(string sessionId, SessionSettingsEdit edit, CancellationToken ct) =>
			Task.CompletedTask;

		public Task<string?> CreateProjectForDirectoryAsync(string directory, CancellationToken ct) =>
			Task.FromResult<string?>(null);
	}

	private sealed class NoUpdateReleaseClient : IGitHubReleaseClient
	{
		public Task<GitHubReleaseResponse> GetLatestStableAsync(
			StableReleaseVersion runningVersion,
			CancellationToken cancellationToken) =>
			Task.FromResult<GitHubReleaseResponse>(new GitHubReleaseResponse.NoUpdate());
	}

	private sealed class FixedReleaseClient(GitHubReleaseResponse response) : IGitHubReleaseClient
	{
		public Task<GitHubReleaseResponse> GetLatestStableAsync(
			StableReleaseVersion runningVersion,
			CancellationToken cancellationToken) => Task.FromResult(response);
	}

	private sealed class FixedPackageStore(PreparedUpdatePackage package) : IUpdatePackageStore
	{
		public Task<PreparedUpdatePackage?> TryGetVerifiedAsync(
			UpdateRelease release,
			CancellationToken cancellationToken) => Task.FromResult<PreparedUpdatePackage?>(package);

		public Task<PreparedUpdatePackage> DownloadAndVerifyAsync(
			UpdateRelease release,
			IProgress<long>? progress,
			CancellationToken cancellationToken) => Task.FromResult(package);
	}
}
