using System.ComponentModel;
using System.Runtime.CompilerServices;
using Pact.Core.Sessions;
using Pact.Presentation.Services;
using Pact.Presentation.Services.Reviews;

namespace Pact.Presentation.ViewModels;

/// <summary>
/// A terminal session row in the project tree, carrying its derived tab indicator and the review
/// it takes part in.
/// </summary>
public sealed class SessionViewModel : INotifyPropertyChanged
{
	/// <summary>
	/// Creates a view model over a saved session.
	/// </summary>
	/// <param name="record">Persisted session state.</param>
	/// <param name="projectRootPath">
	/// Owning project's root. Supplied so a session running in the project root can hide its
	/// redundant working-directory subtitle.
	/// </param>
	/// <param name="isRootItem">Whether the session belongs to the project-independent ROOT area.</param>
	public SessionViewModel(
		SessionRecord record,
		string? projectRootPath = null,
		bool isRootItem = false)
	{
		Record = record;
		ProjectRootPath = projectRootPath;
		IsRootItem = isRootItem;
	}

	/// <inheritdoc />
	public event PropertyChangedEventHandler? PropertyChanged;

	/// <summary>Persisted session state.</summary>
	public SessionRecord Record { get; private set; }

	/// <summary>Actual command mode of the last successful process start during this Pact run.</summary>
	public TerminalStartMode? LastStartedMode { get; set; }

	/// <summary>Durable manual attention bookmark, independent of screen classification.</summary>
	public bool IsMarkedForLater => Record.IsMarkedForLater;

	/// <summary>Whether the session belongs to the project-independent ROOT area.</summary>
	public bool IsRootItem { get; }

	/// <summary>Owning project directory, absent for a ROOT session.</summary>
	public string? ProjectRootPath { get; }

	/// <summary>Whether the user explicitly paused this ROOT session.</summary>
	public bool IsManuallyPaused { get; private set; }

	/// <summary>Whether the ROOT row offers its pause action.</summary>
	public bool CanPause => IsRootItem && !IsManuallyPaused;

	/// <summary>Whether the ROOT row offers its resume action.</summary>
	public bool CanResume => IsRootItem && IsManuallyPaused;

	/// <summary>Tab label.</summary>
	public string Title => Record.Title;

	/// <summary>Label used when this session is offered as a send target.</summary>
	public string TargetDisplayName => Title;

	/// <summary>Agent kind as a lower-case token, used to select the row's icon.</summary>
	public string TerminalKind => Record.Kind.ToString().ToLowerInvariant();

	/// <summary>Working directory text, empty when it matches the project root.</summary>
	public string WorkingDirectoryText => ShowWorkingDirectory
		? Record.WorkingDirectory
		: string.Empty;

	/// <summary>
	/// Whether the working directory differs from the project root and is therefore worth showing.
	/// </summary>
	public bool ShowWorkingDirectory => !PathsEqual(Record.WorkingDirectory, ProjectRootPath);

	/// <summary>Secondary row text.</summary>
	public string Subtitle => WorkingDirectoryText;

	/// <summary>Session status as text, for binding.</summary>
	public string Status => Record.Status.ToString();

	/// <summary>
	/// Badge derived by the status engine. UI evidence only — never read as scenario progress.
	/// </summary>
	public TerminalTabIndicator Indicator { get; private set; }

	/// <summary>The terminal indicator eligible for attention outside the terminal tree.</summary>
	internal TerminalTabIndicator AttentionIndicator =>
		Indicator == TerminalTabIndicator.Unread && HasReviewTurnUnread
			? TerminalTabIndicator.None
			: Indicator;

	/// <summary>Whether the pending unread completions all came from automatic review turns.</summary>
	public bool HasReviewTurnUnread { get; private set; }

	/// <summary>
	/// Whether the tree row needs its single status cell for an engine indicator or an explicit
	/// ROOT pause glyph.
	/// </summary>
	public bool ShowStatusIndicator =>
		Indicator != TerminalTabIndicator.None || IsManuallyPaused;

	/// <summary>
	/// Whether the single status cell displays the pause glyph from terminal lifecycle evidence
	/// or explicit per-item ROOT pause state.
	/// </summary>
	public bool ShowPausedIndicator =>
		Indicator == TerminalTabIndicator.Paused || IsManuallyPaused;

	/// <summary>Show the hourglass instead of the spinner while only background work remains.</summary>
	public bool IsWaitingForBackground { get; private set; }

	/// <summary>Latest accepted classifier text displayed below the terminal title.</summary>
	public string StatusDescription { get; private set; } = string.Empty;

	/// <summary>Whether this tab is the selected item.</summary>
	public bool IsCurrentTerminal { get; private set; }

	/// <summary>The review this session takes part in, or <see langword="null"/>.</summary>
	public SessionReviewBadge? Review { get; private set; }

	/// <summary>Whether the row shows its review badge.</summary>
	public bool HasReview => Review is not null;

	/// <summary>Whether this agent supports a conversation-reset command.</summary>
	public bool CanResetAgentSession =>
		!IsManuallyPaused && AgentResetCommands.TryGetResetCommand(Record.Kind, out _);

	/// <summary>When the current activity began, used to show elapsed busy time.</summary>
	public DateTimeOffset BusySince { get; private set; }

	internal void ApplyTerminalStatus(
		TerminalTabIndicator indicator,
		DateTimeOffset? activityStartedAt,
		string statusDescription,
		bool hasReviewTurnUnread = false,
		bool isWaitingForBackground = false)
	{
		if (IsWaitingForBackground != isWaitingForBackground)
		{
			IsWaitingForBackground = isWaitingForBackground;
			OnPropertyChanged(nameof(IsWaitingForBackground));
		}

		if (StatusDescription != statusDescription)
		{
			StatusDescription = statusDescription;
			OnPropertyChanged(nameof(StatusDescription));
		}

		if (activityStartedAt is DateTimeOffset startedAt && BusySince != startedAt)
		{
			BusySince = startedAt;
			OnPropertyChanged(nameof(BusySince));
		}

		var indicatorChanged = Indicator != indicator;
		if (!indicatorChanged && HasReviewTurnUnread == hasReviewTurnUnread)
		{
			return;
		}

		var previousAttention = AttentionIndicator;
		var previousReviewTurnUnread = HasReviewTurnUnread;
		HasReviewTurnUnread = hasReviewTurnUnread;
		Indicator = indicator;
		if (indicatorChanged)
		{
			OnPropertyChanged(nameof(Indicator));
			OnPropertyChanged(nameof(ShowStatusIndicator));
			OnPropertyChanged(nameof(ShowPausedIndicator));
		}
		if (HasReviewTurnUnread != previousReviewTurnUnread)
		{
			OnPropertyChanged(nameof(HasReviewTurnUnread));
		}
		if (AttentionIndicator != previousAttention)
		{
			OnPropertyChanged(nameof(AttentionIndicator));
		}
	}

	/// <summary>Shows the review among <paramref name="reviews"/> that this session takes part in.</summary>
	public void ApplyReviews(IEnumerable<ReviewSummary> reviews)
	{
		var review = SessionReviewBadge.For(reviews, Record.Id);
		if (Review == review)
		{
			return;
		}

		var hadReview = HasReview;
		Review = review;
		OnPropertyChanged(nameof(Review));
		if (hadReview != HasReview)
		{
			OnPropertyChanged(nameof(HasReview));
		}
	}

	/// <summary>Sets whether this tab is the selected item.</summary>
	public void SetCurrentTerminal(bool isCurrentTerminal)
	{
		if (IsCurrentTerminal == isCurrentTerminal)
		{
			return;
		}

		IsCurrentTerminal = isCurrentTerminal;
		OnPropertyChanged(nameof(IsCurrentTerminal));
	}

	/// <summary>Projects the persisted per-item ROOT pause state onto the row.</summary>
	public void SetManuallyPaused(bool isManuallyPaused)
	{
		if (IsManuallyPaused == isManuallyPaused)
		{
			return;
		}

		IsManuallyPaused = isManuallyPaused;
		OnPropertyChanged(nameof(IsManuallyPaused));
		OnPropertyChanged(nameof(ShowStatusIndicator));
		OnPropertyChanged(nameof(ShowPausedIndicator));
		OnPropertyChanged(nameof(CanPause));
		OnPropertyChanged(nameof(CanResume));
		OnPropertyChanged(nameof(CanResetAgentSession));
	}

	/// <summary>
	/// Replaces the persisted state and raises change notifications for the derived properties.
	/// </summary>
	public void UpdateRecord(SessionRecord record)
	{
		if (Equals(Record, record))
		{
			return;
		}

		Record = record;
		OnPropertyChanged(nameof(Record));
		OnPropertyChanged(nameof(IsMarkedForLater));
		OnPropertyChanged(nameof(Title));
		OnPropertyChanged(nameof(TargetDisplayName));
		OnPropertyChanged(nameof(TerminalKind));
		OnPropertyChanged(nameof(WorkingDirectoryText));
		OnPropertyChanged(nameof(ShowWorkingDirectory));
		OnPropertyChanged(nameof(Subtitle));
		OnPropertyChanged(nameof(Status));
		OnPropertyChanged(nameof(CanResetAgentSession));
	}

	private static bool PathsEqual(string path, string? otherPath)
	{
		if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(otherPath))
		{
			return false;
		}

		return string.Equals(
			NormalizePath(path),
			NormalizePath(otherPath),
			StringComparison.OrdinalIgnoreCase);
	}

	private static string NormalizePath(string path) => path.Trim()
			.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

	private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
