using System.Windows.Threading;
using CheaterWatch.Application;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Media;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WpfApplication = System.Windows.Application;

namespace CheaterWatch.App.ViewModels;

public sealed class DashboardViewModel : ObservableObject
{
    private const int RecentDisplayItemLimit = 3;
    private const int RecentActivityLimit = 5;
    private readonly WorkspaceQueries _workspaceQueries;
    private readonly IGameplayAnalysisService _analysisService;
    private readonly LlamaCppEngineService _engineService;
    private readonly IGameplayAnalysisProviderSelector _providerSelector;
    private readonly ILogger<DashboardViewModel> _logger;
    private readonly CancellationToken _applicationStopping;
    private readonly DispatcherTimer _sessionDurationTimer;
    private WorkspaceDashboard? _loadedDashboard;
    private bool _isLoading;
    private bool _hasLoaded;
    private string? _errorMessage;
    private long _evidenceCount;
    private long _sessionCount;
    private long _observationCount;
    private DashboardSessionSummary? _currentSession;
    private IReadOnlyList<DashboardSessionSummary> _recentSessions = [];
    private IReadOnlyList<EvidenceRecord> _recentEvidence = [];
    private IReadOnlyList<DashboardObservationSummary> _recentObservations = [];
    private IReadOnlyList<DashboardActivityItem> _recentActivity = [];
    private GameplayAnalysisCapability _analysisCapability;

    public DashboardViewModel(
        WorkspaceQueries workspaceQueries,
        GameMonitorStatus gameMonitorStatus,
        RecordingStatus recordingStatus,
        IGameplayAnalysisService analysisService,
        LlamaCppEngineService engineService,
        IGameplayAnalysisProviderSelector providerSelector,
        IHostApplicationLifetime applicationLifetime,
        ILogger<DashboardViewModel> logger)
    {
        _workspaceQueries = workspaceQueries;
        GameMonitorStatus = gameMonitorStatus;
        RecordingStatus = recordingStatus;
        _analysisService = analysisService;
        _engineService = engineService;
        _providerSelector = providerSelector;
        _applicationStopping = applicationLifetime.ApplicationStopping;
        _logger = logger;
        _analysisCapability = analysisService.GetCapability();
        RefreshCommand = new AsyncCommand(
            _ => LoadAsync(_applicationStopping),
            _ => !IsLoading);
        _sessionDurationTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(30),
            DispatcherPriority.Background,
            OnSessionDurationTimerTick,
            WpfApplication.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);
        _sessionDurationTimer.Stop();

        _engineService.StatusChanged += OnAnalysisAvailabilityChanged;
        _providerSelector.SelectionChanged += OnAnalysisAvailabilityChanged;
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasLoaded
    {
        get => _hasLoaded;
        private set => SetProperty(ref _hasLoaded, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public AsyncCommand RefreshCommand { get; }

    public long EvidenceCount
    {
        get => _evidenceCount;
        private set => SetProperty(ref _evidenceCount, value);
    }

    public long SessionCount
    {
        get => _sessionCount;
        private set => SetProperty(ref _sessionCount, value);
    }

    public long ObservationCount
    {
        get => _observationCount;
        private set => SetProperty(ref _observationCount, value);
    }

    public DashboardSessionSummary? CurrentSession
    {
        get => _currentSession;
        private set
        {
            if (SetProperty(ref _currentSession, value))
            {
                OnPropertyChanged(nameof(HasCurrentSession));
                OnPropertyChanged(nameof(CurrentSessionTitle));
                OnPropertyChanged(nameof(CurrentSessionDetails));
            }
        }
    }

    public IReadOnlyList<DashboardSessionSummary> RecentSessions
    {
        get => _recentSessions;
        private set
        {
            if (SetProperty(ref _recentSessions, value))
            {
                OnPropertyChanged(nameof(HasRecentSessions));
            }
        }
    }

    public IReadOnlyList<EvidenceRecord> RecentEvidence
    {
        get => _recentEvidence;
        private set
        {
            if (SetProperty(ref _recentEvidence, value))
            {
                OnPropertyChanged(nameof(HasRecentEvidence));
            }
        }
    }

    public IReadOnlyList<DashboardObservationSummary> RecentObservations
    {
        get => _recentObservations;
        private set
        {
            if (SetProperty(ref _recentObservations, value))
            {
                OnPropertyChanged(nameof(HasRecentObservations));
            }
        }
    }

    public IReadOnlyList<DashboardActivityItem> RecentActivity
    {
        get => _recentActivity;
        private set
        {
            if (SetProperty(ref _recentActivity, value))
            {
                OnPropertyChanged(nameof(HasRecentActivity));
            }
        }
    }

    public bool HasCurrentSession => CurrentSession is not null;
    public string CurrentSessionTitle =>
        CurrentSession?.Game ?? "No active game session";
    public string CurrentSessionDetails =>
        CurrentSession is { } session
            ? $"{session.StateText} · {session.DurationText} · started {session.StartedAtUtc:MMM d, HH:mm} UTC"
            : "A session appears here when an enabled monitor detects a supported game.";
    public bool HasRecentSessions => RecentSessions.Count > 0;
    public bool HasRecentEvidence => RecentEvidence.Count > 0;
    public bool HasRecentObservations => RecentObservations.Count > 0;
    public bool HasRecentActivity => RecentActivity.Count > 0;
    public GameMonitorStatus GameMonitorStatus { get; }
    public RecordingStatus RecordingStatus { get; }

    public GameplayAnalysisCapability AnalysisCapability
    {
        get => _analysisCapability;
        private set
        {
            if (SetProperty(ref _analysisCapability, value))
            {
                OnPropertyChanged(nameof(AnalysisStateText));
                OnPropertyChanged(nameof(IsAnalysisAvailable));
            }
        }
    }

    public string AnalysisStateText
    {
        get
        {
            if (!AnalysisCapability.IsEnabled)
            {
                return "Disabled";
            }

            if (AnalysisCapability.IsAvailable)
            {
                return "Ready";
            }

            return string.Equals(
                AnalysisCapability.ProviderId,
                GameplayAnalysisProviderIds.SmolVlm2,
                StringComparison.Ordinal)
                ? _engineService.VisionAvailabilityState
                : "Unavailable";
        }
    }

    public bool IsAnalysisAvailable =>
        AnalysisCapability.IsEnabled && AnalysisCapability.IsAvailable;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var dashboard = await _workspaceQueries.GetDashboardAsync(cancellationToken);
            ApplyDashboard(dashboard);
            HasLoaded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to load the workspace dashboard");
            ErrorMessage = "The dashboard could not be loaded. Check the local database and try again.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyDashboard(WorkspaceDashboard dashboard)
    {
        _loadedDashboard = dashboard;
        EvidenceCount = dashboard.Overview.EvidenceCount;
        SessionCount = dashboard.Overview.SessionCount;
        ObservationCount = dashboard.Overview.ObservationCount;

        var now = DateTimeOffset.UtcNow;
        UpdateSessionSummaries(dashboard, now);
        if (dashboard.CurrentSession is null)
        {
            _sessionDurationTimer.Stop();
        }
        else
        {
            _sessionDurationTimer.Start();
        }

        RefreshAnalysisAvailability();
    }

    private void UpdateSessionSummaries(WorkspaceDashboard dashboard, DateTimeOffset now)
    {
        CurrentSession = dashboard.CurrentSession is { } currentSession
            ? CreateSessionSummary(currentSession, now)
            : null;
        RecentSessions = dashboard.RecentSessions
            .Take(RecentDisplayItemLimit)
            .Select(session => CreateSessionSummary(session, now))
            .ToArray();
        RecentEvidence = dashboard.RecentEvidence.Take(RecentDisplayItemLimit).ToArray();
        RecentObservations = dashboard.RecentObservations
            .Take(RecentDisplayItemLimit)
            .Select(observation => new DashboardObservationSummary(
                FormatCategory(observation.Category),
                observation.Description,
                FormatReviewStatus(observation.ReviewStatus),
                observation.ObservedAtUtc))
            .ToArray();
        RecentActivity = CreateRecentActivity(dashboard, now);
    }

    private static IReadOnlyList<DashboardActivityItem> CreateRecentActivity(
        WorkspaceDashboard dashboard,
        DateTimeOffset now)
    {
        var activity = new List<DashboardActivityItem>(
            dashboard.RecentEvidence.Count +
            dashboard.RecentSessions.Count +
            dashboard.RecentObservations.Count);

        activity.AddRange(dashboard.RecentEvidence.Select(evidence => new DashboardActivityItem(
            "Evidence",
            evidence.FileName,
            string.IsNullOrWhiteSpace(evidence.Description) ? evidence.Source : evidence.Description,
            evidence.AddedAtUtc)));

        activity.AddRange(dashboard.RecentSessions.Select(session =>
        {
            var summary = CreateSessionSummary(session, now);
            return new DashboardActivityItem(
                "Session",
                session.Game,
                $"{summary.StateText} · {summary.DurationText}",
                session.EndedAtUtc ?? session.StartedAtUtc);
        }));

        activity.AddRange(dashboard.RecentObservations.Select(observation => new DashboardActivityItem(
            "Observation",
            $"Observation · {FormatCategory(observation.Category)}",
            observation.Description,
            observation.ObservedAtUtc)));

        return activity
            .OrderByDescending(item => item.OccurredAtUtc)
            .ThenBy(item => item.Kind, StringComparer.Ordinal)
            .Take(RecentActivityLimit)
            .ToArray();
    }

    private static string FormatCategory(GameplayObservationCategory category) =>
        category switch
        {
            GameplayObservationCategory.UnusualVisualPattern => "Unusual visual pattern",
            GameplayObservationCategory.PotentialTrackingBehavior => "Potential tracking behavior",
            GameplayObservationCategory.CameraMovement => "Camera movement",
            GameplayObservationCategory.RepeatedVisualPattern => "Repeated visual pattern",
            GameplayObservationCategory.ContextualInconsistency => "Contextual inconsistency",
            GameplayObservationCategory.Other => "Other",
            _ => category.ToString()
        };

    private static string FormatReviewStatus(ObservationReviewStatus reviewStatus) =>
        reviewStatus switch
        {
            ObservationReviewStatus.NeedsReview => "Needs review",
            ObservationReviewStatus.Confirmed => "Confirmed",
            ObservationReviewStatus.Dismissed => "Dismissed",
            _ => reviewStatus.ToString()
        };

    private void OnSessionDurationTimerTick(object? sender, EventArgs eventArgs)
    {
        if (_loadedDashboard is { } dashboard)
        {
            UpdateSessionSummaries(dashboard, DateTimeOffset.UtcNow);
        }
    }

    private static DashboardSessionSummary CreateSessionSummary(
        SessionRecord session,
        DateTimeOffset now)
    {
        var isActive = session.EndedAtUtc is null;
        var duration = (session.EndedAtUtc ?? now) - session.StartedAtUtc;
        return new DashboardSessionSummary(
            session.Game,
            isActive ? "In progress" : "Completed",
            session.StartedAtUtc,
            FormatDuration(duration),
            isActive);
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            return "Duration unavailable";
        }

        var totalHours = (int)duration.TotalHours;
        return totalHours > 0
            ? $"{totalHours}h {duration.Minutes:D2}m"
            : $"{duration.Minutes}m {duration.Seconds:D2}s";
    }

    private void OnAnalysisAvailabilityChanged(object? sender, EventArgs eventArgs)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshAnalysisAvailability();
            return;
        }

        _ = dispatcher.BeginInvoke(RefreshAnalysisAvailability);
    }

    private void RefreshAnalysisAvailability()
    {
        AnalysisCapability = _analysisService.GetCapability();
    }
}

public sealed record DashboardSessionSummary(
    string Game,
    string StateText,
    DateTimeOffset StartedAtUtc,
    string DurationText,
    bool IsActive);

public sealed record DashboardActivityItem(
    string Kind,
    string Title,
    string Detail,
    DateTimeOffset OccurredAtUtc);

public sealed record DashboardObservationSummary(
    string Category,
    string Description,
    string ReviewStatus,
    DateTimeOffset ObservedAtUtc);
