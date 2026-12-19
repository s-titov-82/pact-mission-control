using System.ComponentModel;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Pact.App.Avalonia.Lifecycle;
using Pact.App.Avalonia.Views.Diff;
using Pact.Core.Agents;
using Pact.Core.Prompting;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Views;

internal sealed partial class RightActionsPanel : UserControl
{
	private bool _syncingSelection;

	public RightActionsPanel()
	{
		InitializeComponent();
		RightPanelPinButton.Click += (_, _) => TogglePinRequested?.Invoke(this, EventArgs.Empty);
		AttentionFeed.ItemRequested += (_, item) => AttentionItemRequested?.Invoke(this, item);
		// The remark lists open over the diff, right up to this panel.
		RemarksPanel.AlignTarget = this;
	}

	internal event EventHandler? TogglePinRequested;

	internal void SetPanelPinned(bool pinned)
	{
		var label = pinned ? "Unpin actions panel" : "Pin actions panel";
		RightPanelPinButton.Content = new PathIcon
		{
			Width = 16,
			Height = 16,
			Data = global::Avalonia.Media.Geometry.Parse(pinned
				? "M4 1 H12 V3 H11 V8 L14 10 V11 H8.75 L8 16 L7.25 11 H2 V10 L5 8 V3 H4 Z"
				: "M8 1 L15 8 L14 9 L13 8 L10 11 L9 14 L6 11 L1 15 L5 10 L2 7 L5 6 L8 3 L7 2 Z")
		};
		ToolTip.SetTip(RightPanelPinButton, label);
		AutomationProperties.SetName(RightPanelPinButton, label);
	}

	internal void RevealAttentionFeed()
	{
		if (AttentionFeed.IsVisible)
		{
			AttentionFeed.BringIntoView();
			AttentionFeed.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.IsEffectivelyVisible)?.Focus();
		}
	}

	/// <summary>Raised when the tree's selection moves to a node, folder or document.</summary>
	public event EventHandler<MarkdownTreeNodeViewModel>? TreeNodeSelected;

	/// <summary>Raised when a folder row is tapped, including an already-selected one.</summary>
	public event EventHandler<MarkdownTreeNodeViewModel>? FolderToggleRequested;

	public event EventHandler<PromptTemplateRecord>? QuickActionRequested;
	public event EventHandler? SettingsRequested;
	/// <summary>Opens the catalog directly from the main workspace.</summary>
	public event EventHandler? SkillCatalogRequested;
	/// <summary>Opens the MCP server catalog directly from the main workspace.</summary>
	public event EventHandler? McpCatalogRequested;
	/// <summary>Requests activation of a current global attention target.</summary>
	public event EventHandler<AttentionItem>? AttentionItemRequested;
	public event EventHandler? RestartAndUpdateRequested;

	/// <summary>Requests a live review scope for the shown project.</summary>
	public event EventHandler<GitReviewScope>? ReviewScopeRequested;

	/// <summary>Change list shown by the Changes entry; <see langword="null"/> hides the entry.</summary>
	public ProjectChangesViewModel? Changes
	{
		get;
		set
		{
			if (ReferenceEquals(field, value))
			{
				return;
			}

			field?.PropertyChanged -= OnChangesPropertyChanged;
			field = value;
			field?.PropertyChanged += OnChangesPropertyChanged;
			RefreshChangesEntry();
		}
	}

	private void OnChangesPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(ProjectChangesViewModel.EntryTitle)
			or nameof(ProjectChangesViewModel.EntrySubtitle)
			or nameof(ProjectChangesViewModel.IsAvailable)
			or nameof(ProjectChangesViewModel.WorkingTreeFileCount)
			or nameof(ProjectChangesViewModel.UnmergedEntryTitle)
			or nameof(ProjectChangesViewModel.UnmergedEntrySubtitle)
			or nameof(ProjectChangesViewModel.UnpushedEntryTitle)
			or nameof(ProjectChangesViewModel.UnpushedEntrySubtitle))
		{
			RefreshChangesEntry();
		}
	}

	private void RefreshChangesEntry()
	{
		var changes = Changes;
		ChangesSection.IsVisible = changes is not null;
		ChangesEntry.IsVisible = changes is not null;
		ChangesEntryTitle.Text = changes?.EntryTitle;
		SetLineTotals(ChangesEntryMessage, ChangesEntryAdded, ChangesEntryRemoved,
			changes?.EntrySubtitle, changes?.GetReviewLineTotals(GitReviewScope.Uncommitted));
		UnmergedEntryTitle.Text = changes?.UnmergedEntryTitle;
		SetLineTotals(UnmergedEntryMessage, UnmergedEntryAdded, UnmergedEntryRemoved,
			changes?.UnmergedEntrySubtitle, changes?.GetReviewLineTotals(GitReviewScope.Unmerged));
		UnmergedEntry.IsEnabled = changes?.CanChooseReviewScopes == true;
		UnpushedEntry.IsEnabled = changes?.CanChooseReviewScopes == true;
		UnpushedEntryTitle.Text = changes?.UnpushedEntryTitle;
		SetLineTotals(UnpushedEntryMessage, UnpushedEntryAdded, UnpushedEntryRemoved,
			changes?.UnpushedEntrySubtitle, changes?.GetReviewLineTotals(GitReviewScope.Unpushed));
		ToolTip.SetTip(UnmergedEntry, changes?.TargetDescription);
		ToolTip.SetTip(UnpushedEntry, changes?.UnpushedDescription);
	}

	private static void SetLineTotals(Run message, Run added, Run removed, string? fallback, (int Added, int Removed)? totals)
	{
		if (totals is { } counts)
		{
			message.Text = null;
			added.Text = string.Create(CultureInfo.InvariantCulture, $"+{counts.Added} ");
			removed.Text = string.Create(CultureInfo.InvariantCulture, $"−{counts.Removed}");
		}
		else
		{
			message.Text = fallback;
			added.Text = removed.Text = null;
		}
	}

	/// <summary>Remark threads of the same project as <see cref="Changes"/>; their open count goes under the entry.</summary>
	public ChangesRemarksViewModel? Remarks
	{
		get;
		set
		{
			if (ReferenceEquals(field, value))
			{
				return;
			}

			field?.PropertyChanged -= OnRemarksPropertyChanged;
			field = value;
			field?.PropertyChanged += OnRemarksPropertyChanged;
			RefreshRemarksLine();
		}
	}

	private void OnRemarksPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(ChangesRemarksViewModel.OpenCount))
		{
			RefreshRemarksLine();
		}
	}

	private void RefreshRemarksLine()
	{
		var open = Remarks?.OpenCount ?? 0;
		ChangesEntryRemarks.IsVisible = open > 0;
		ChangesEntryRemarks.Text = open > 0 ? string.Create(CultureInfo.InvariantCulture, $"remarks: {open}") : null;
	}

	private void OnChangesEntryClicked(object? sender, RoutedEventArgs e) =>
		ReviewScopeRequested?.Invoke(this, GitReviewScope.Uncommitted);
	private void OnUnmergedEntryClicked(object? sender, RoutedEventArgs e) =>
		ReviewScopeRequested?.Invoke(this, GitReviewScope.Unmerged);
	private void OnUnpushedEntryClicked(object? sender, RoutedEventArgs e) =>
		ReviewScopeRequested?.Invoke(this, GitReviewScope.Unpushed);

	/// <summary>Raised when a linked file is clicked.</summary>
	public event EventHandler<AgentFileItem>? AgentFileRequested;

	/// <summary>Raised when a linked file's ✕ is clicked.</summary>
	public event EventHandler<AgentFileItem>? AgentFileRemoveRequested;

	/// <summary>Files the shown session's agent linked; <see langword="null"/> or empty hides the list.</summary>
	public AgentFilesViewModel? AgentFiles
	{
		get;
		set
		{
			if (ReferenceEquals(field, value))
			{
				return;
			}

			field?.PropertyChanged -= OnAgentFilesPropertyChanged;
			field = value;
			field?.PropertyChanged += OnAgentFilesPropertyChanged;
			RefreshAgentFiles();
		}
	}

	private void OnAgentFilesPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(AgentFilesViewModel.Items) or nameof(AgentFilesViewModel.HasItems))
		{
			RefreshAgentFiles();
		}
	}

	private void RefreshAgentFiles()
	{
		TransferSessionButton.IsVisible = AgentFiles?.Session.Record.Kind is AgentKind.Claude or AgentKind.Codex or AgentKind.Agy;
		AgentFilesSection.IsVisible = AgentFiles?.HasItems == true;
		AgentFilesList.ItemsSource = AgentFiles?.Items;
	}

	internal event EventHandler<Control>? TransferSessionRequested;

	private void OnTransferSessionClicked(object? sender, RoutedEventArgs e) =>
		TransferSessionRequested?.Invoke(this, TransferSessionButton);

	private void OnAgentFileClicked(object? sender, RoutedEventArgs e)
	{
		if (sender is Control { DataContext: AgentFileItem item })
		{
			AgentFileRequested?.Invoke(this, item);
		}
	}

	private void OnAgentFileRemoveClicked(object? sender, RoutedEventArgs e)
	{
		e.Handled = true;
		if (sender is Control { DataContext: AgentFileItem item })
		{
			AgentFileRemoveRequested?.Invoke(this, item);
		}
	}

	/// <summary>Shows a review log path as its file name.</summary>
	public static FuncValueConverter<string?, string?> FileNameOnly { get; } =
		new(path => path is null ? null : Path.GetFileNameWithoutExtension(path));

	/// <summary>Project screen whose tab list this panel shows: changed files or review logs.</summary>
	public ProjectScreenViewModel? ProjectScreen
	{
		get;
		set
		{
			if (ReferenceEquals(field, value))
			{
				return;
			}

			field?.PropertyChanged -= OnProjectScreenPropertyChanged;
			_screenChanges?.PropertyChanged -= OnScreenChangesPropertyChanged;
			field = value;
			_screenChanges = value?.Changes;
			ResetChangedFileTree();
			field?.PropertyChanged += OnProjectScreenPropertyChanged;
			_screenChanges?.PropertyChanged += OnScreenChangesPropertyChanged;
			RefreshProjectList();
		}
	}

	private ProjectChangesViewModel? _screenChanges;

	private void OnProjectScreenPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(ProjectScreenViewModel.SelectedTab)
			or nameof(ProjectScreenViewModel.ReviewLogs)
			or nameof(ProjectScreenViewModel.SelectedReviewLog))
		{
			RefreshProjectList();
		}
	}

	private void OnScreenChangesPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(ProjectChangesViewModel.Files)
			or nameof(ProjectChangesViewModel.SelectedFile))
		{
			RefreshProjectList();
		}
	}

	private void RefreshProjectList()
	{
		RefreshDocumentTree();
		var tab = ProjectScreen?.SelectedTab;
		var showsFiles = tab == ProjectScreenTab.Changes && _screenChanges is not null;
		var showsLogs = tab == ProjectScreenTab.ReviewLogs;
		ProjectListSection.IsVisible = showsFiles || showsLogs;
		ProjectListTitle.Text = showsFiles ? "Changed files" : "Review logs";
		ChangedFilesTree.IsVisible = showsFiles;
		ReviewLogList.IsVisible = showsLogs;
		DeleteAllReviewLogsButton.IsVisible = showsLogs && ProjectScreen!.HasReviewLogs;
		// The remark buttons sit under the files they are about; a project screen has no quick actions.
		RemarksPanel.Remarks = showsFiles ? ProjectScreen!.Remarks : null;
		RemarksPanel.IsVisible = RemarksPanel.Remarks is not null;
		QuickActionsSection.IsVisible = ProjectScreen is null;
		_syncingSelection = true;
		try
		{
			if (showsFiles)
			{ RefreshChangedFileTree(_screenChanges!); }
			ReviewLogList.ItemsSource = showsLogs ? ProjectScreen!.ReviewLogs : null;
			ReviewLogList.SelectedItem = showsLogs ? ProjectScreen!.SelectedReviewLog : null;
		}
		finally
		{
			_syncingSelection = false;
		}

		RefreshListRows();
	}

	private void OnChangedFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		if (_syncingSelection || _screenChanges is not { } changes
			|| ChangedFilesTree.SelectedItem is not ChangedFileTreeNode { File: { } file }
			|| ReferenceEquals(file, changes.SelectedFile))
		{
			return;
		}

		RunSelection(() => changes.SelectFileAsync(file, CancellationToken.None));
	}

	private void OnReviewLogSelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		if (_syncingSelection || ProjectScreen is not { } screen
			|| ReviewLogList.SelectedItem is not string log
			|| string.Equals(log, screen.SelectedReviewLog, StringComparison.Ordinal))
		{
			return;
		}

		RunSelection(() => screen.SelectReviewLogAsync(log, CancellationToken.None));
	}

	/// <summary>Raised with a log's project-relative path when its delete button is clicked.</summary>
	public event EventHandler<string>? DeleteReviewLogRequested;

	private void OnDeleteReviewLogClicked(object? sender, RoutedEventArgs e)
	{
		e.Handled = true;
		if (sender is Control { DataContext: string log })
		{
			DeleteReviewLogRequested?.Invoke(this, log);
		}
	}

	/// <summary>Raised when the delete-all button of the review log list is clicked.</summary>
	public event EventHandler? DeleteAllReviewLogsRequested;

	private void OnDeleteAllReviewLogsClicked(object? sender, RoutedEventArgs e) =>
		DeleteAllReviewLogsRequested?.Invoke(this, EventArgs.Empty);

	internal void ConfigureLifecycle(ObservedTaskGroup eventTasks)
	{
		_eventTasks = eventTasks ?? throw new ArgumentNullException(nameof(eventTasks));
		RemarksPanel.ConfigureLifecycle(eventTasks);
	}

	private ObservedTaskGroup _eventTasks = new(static (_, _) => Task.CompletedTask);

	private void RunSelection(Func<Task> selection) =>
		_eventTasks.TryRun("right-panel-project-list", selection, static _ => Task.CompletedTask);

	/// <summary>Documentation workspace whose tree this panel renders, if any.</summary>
	public DocsAndNotesWorkspaceViewModel? Workspace
	{
		get;
		set
		{
			if (ReferenceEquals(field, value))
			{
				return;
			}

			field?.PropertyChanged -= OnWorkspacePropertyChanged;
			field = value;
			field?.PropertyChanged += OnWorkspacePropertyChanged;
			RefreshDocumentTree();
		}
	}

	/// <summary>Shows or hides metadata-only facts for the selected tab.</summary>
	public void SetSelectedTabDetails(SelectedTabDetailsViewModel? details, bool visible)
	{
		SelectedTabDetailsSection.DataContext = details;
		SelectedTabDetailsSection.IsVisible = visible && details is not null;
	}

	/// <summary>Displays transient action or error text separately from selected-tab facts.</summary>
	public void SetStatusText(string? text)
	{
		StatusText.Text = text;
		StatusText.IsVisible = !string.IsNullOrWhiteSpace(text);
	}

	public void SetUpdateRestartAction(bool visible, string text)
	{
		RestartAndUpdateButton.Content = text;
		RestartAndUpdateButton.IsVisible = visible;
	}

	private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(DocsAndNotesWorkspaceViewModel.VisibleTree)
			or nameof(DocsAndNotesWorkspaceViewModel.SelectedSection)
			or nameof(DocsAndNotesWorkspaceViewModel.SelectedNode)
			or nameof(DocsAndNotesWorkspaceViewModel.ShowsDocumentTree))
		{
			RefreshDocumentTree();
		}
	}

	private void RefreshDocumentTree()
	{
		DocumentsSection.IsVisible = Workspace?.ShowsDocumentTree == true
			&& (ProjectScreen is null || ProjectScreen.SelectedTab == ProjectScreenTab.Docs);
		RefreshListRows();
		_syncingSelection = true;
		try
		{
			DocumentTree.ItemsSource = Workspace?.VisibleTree;
			DocumentTree.SelectedItem = Workspace?.SelectedNode;
		}
		finally
		{
			_syncingSelection = false;
		}
	}

	// The docs tree and the project list share one row. A hidden child still leaves a star row
	// occupying the remaining height, so the row itself has to collapse; without a list, the
	// free space sits between the Changes entry and the tab details.
	private void RefreshListRows()
	{
		var showsList = DocumentsSection.IsVisible || ProjectListSection.IsVisible;
		DefaultActionsPanel.RowDefinitions[1].Height = showsList
			? new GridLength(1, GridUnitType.Star)
			: new GridLength(0);
		DefaultActionsPanel.RowDefinitions[4].Height = showsList
			? new GridLength(0)
			: new GridLength(1, GridUnitType.Star);
	}

	private void OnDocumentTreeSelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		if (_syncingSelection)
		{
			return;
		}

		if (DocumentTree.SelectedItem is MarkdownTreeNodeViewModel node)
		{
			TreeNodeSelected?.Invoke(this, node);
		}
	}

	private void OnDocumentRowTapped(object? sender, TappedEventArgs e)
	{
		// Tapped fires for a repeat click on an already-selected row, which
		// SelectionChanged cannot report, so it is the collapse signal.
		if (sender is Control { DataContext: MarkdownTreeNodeViewModel { IsFolder: true } node })
		{
			FolderToggleRequested?.Invoke(this, node);
		}
	}

	private void OnQuickActionClicked(object? sender, RoutedEventArgs e)
	{
		if (sender is Control { DataContext: PromptTemplateRecord template })
		{
			QuickActionRequested?.Invoke(this, template);
		}
	}

	private void OnSettingsClicked(object? sender, RoutedEventArgs e) =>
		SettingsRequested?.Invoke(this, EventArgs.Empty);

	private void OnSkillCatalogClicked(object? sender, RoutedEventArgs e) =>
		SkillCatalogRequested?.Invoke(this, EventArgs.Empty);

	private void OnMcpCatalogClicked(object? sender, RoutedEventArgs e) =>
		McpCatalogRequested?.Invoke(this, EventArgs.Empty);

	private void OnRestartAndUpdateClicked(object? sender, RoutedEventArgs e) =>
		RestartAndUpdateRequested?.Invoke(this, EventArgs.Empty);

}
