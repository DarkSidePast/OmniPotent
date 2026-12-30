using System.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CheaterWatch.App.ViewModels;

public sealed class MainWindowViewModel : ObservableObject
{
    private readonly DashboardViewModel _dashboard;
    private readonly GameMonitorViewModel _gameMonitor;
    private readonly EvidenceViewModel _evidence;
    private readonly SessionsViewModel _sessions;
    private readonly GameplayAnalysisViewModel _analysis;
    private readonly AiAnalysisViewModel _aiAnalysis;
    private readonly LocalChatViewModel _localChat;
    private readonly SettingsViewModel _settings;
    private readonly CancellationToken _applicationStopping;
    private NavigationItem _selectedNavigation;
    private object _currentPage = null!;
    private string _pageTitle = string.Empty;
    private string _pageDescription = string.Empty;

    public MainWindowViewModel(
        DashboardViewModel dashboard,
        GameMonitorViewModel gameMonitor,
        EvidenceViewModel evidence,
        SessionsViewModel sessions,
        GameplayAnalysisViewModel analysis,
        AiAnalysisViewModel aiAnalysis,
        LocalChatViewModel localChat,
        SettingsViewModel settings,
        GameMonitorStatus gameMonitorStatus,
        RecordingStatus recordingStatus,
        IHostApplicationLifetime applicationLifetime,
        ILogger<MainWindowViewModel> logger)
    {
        _dashboard = dashboard;
        _gameMonitor = gameMonitor;
        _evidence = evidence;
        _sessions = sessions;
        _analysis = analysis;
        _aiAnalysis = aiAnalysis;
        _localChat = localChat;
        _settings = settings;
        _applicationStopping = applicationLifetime.ApplicationStopping;
        GameMonitorStatus = gameMonitorStatus;
        RecordingStatus = recordingStatus;

        NavigationItems =
        [
            new("Overview", "OV", "Workspace summary and record counts", _dashboard),
            new("Game Monitor", "GM", "Live process detection and recording status", _gameMonitor),
            new("Evidence", "EV", "Evidence records and metadata", _evidence),
            new("Sessions", "SE", "Recorded game sessions", _sessions),
            new("Observations", "OB", "Visual analysis findings for human review", _analysis),
            new("AI Analysis", "AI", "Historical reliability indicators from recorded review outcomes", _aiAnalysis),
            new("AI Chat", "CH", "Chat with the local llama.cpp model", _localChat),
            new("Reports", "RE", "Review-ready summaries", new EmptyPageViewModel(
                "Reports",
                "Prepare clear summaries from reviewed workspace records.",
                "No reports available",
                "Reports can be prepared after evidence and assessment records exist.")),
            new("Settings", "ST", "Application preferences and local data", _settings)
        ];

        _selectedNavigation = NavigationItems[0];
        CurrentPage = _selectedNavigation.Page;
        PageTitle = _selectedNavigation.Title;
        PageDescription = _selectedNavigation.Description;
        NavigateToCommand = new AsyncCommand(
            NavigateToAsync,
            CanNavigateTo);
        _evidence.SessionNavigationRequested += OpenSessionFromEvidence;
        _sessions.EvidenceNavigationRequested += OpenEvidenceFromSession;
        logger.LogInformation("Main application shell initialized with {NavigationCount} pages", NavigationItems.Count);
    }

    public IReadOnlyList<NavigationItem> NavigationItems { get; }
    public AsyncCommand NavigateToCommand { get; }
    public GameMonitorStatus GameMonitorStatus { get; }
    public RecordingStatus RecordingStatus { get; }

    public NavigationItem SelectedNavigation
    {
        get => _selectedNavigation;
        set
        {
            var leavingEvidencePage = _selectedNavigation.Page is EvidenceViewModel;
            if (!SetProperty(ref _selectedNavigation, value))
            {
                return;
            }

            if (leavingEvidencePage)
            {
                _evidence.StopPlayback();
            }

            CurrentPage = value.Page;
            PageTitle = value.Title;
            PageDescription = value.Description;

            if (value.Page is EvidenceViewModel)
            {
                _ = _evidence.LoadAsync(_applicationStopping);
            }
            else if (value.Page is SessionsViewModel)
            {
                _ = _sessions.LoadAsync(_applicationStopping);
            }
            else if (value.Page is GameMonitorViewModel)
            {
                _ = _gameMonitor.LoadAsync(_applicationStopping);
            }
            else if (value.Page is DashboardViewModel)
            {
                _ = _dashboard.LoadAsync(_applicationStopping);
            }
            else if (value.Page is GameplayAnalysisViewModel)
            {
                _ = _analysis.LoadAsync(_applicationStopping);
            }
            else if (value.Page is AiAnalysisViewModel)
            {
                _ = _aiAnalysis.LoadAsync(_applicationStopping);
            }
        }
    }

    public object CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    public string PageTitle
    {
        get => _pageTitle;
        private set => SetProperty(ref _pageTitle, value);
    }

    public string PageDescription
    {
        get => _pageDescription;
        private set => SetProperty(ref _pageDescription, value);
    }

    private bool CanNavigateTo(object? parameter) =>
        parameter is string title &&
        NavigationItems.Any(item => string.Equals(item.Title, title, StringComparison.Ordinal));

    private Task NavigateToAsync(object? parameter)
    {
        var navigation = NavigationItems.FirstOrDefault(item =>
            string.Equals(item.Title, parameter as string, StringComparison.Ordinal));
        if (navigation is not null)
        {
            SelectedNavigation = navigation;
        }

        return Task.CompletedTask;
    }

    private void OpenSessionFromEvidence(Guid sessionId)
    {
        _sessions.SearchForSession(sessionId);
        SelectedNavigation = NavigationItems.Single(item => ReferenceEquals(item.Page, _sessions));
    }

    private void OpenEvidenceFromSession(Guid evidenceId)
    {
        _evidence.SearchForEvidence(evidenceId);
        SelectedNavigation = NavigationItems.Single(item => ReferenceEquals(item.Page, _evidence));
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _applicationStopping);

        await Task.WhenAll(
            _dashboard.LoadAsync(linkedCancellation.Token),
            _settings.LoadAsync(linkedCancellation.Token));
    }
}
