using System.Collections.ObjectModel;
using CheaterWatch.Application;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CheaterWatch.App.ViewModels;

public sealed class SessionsViewModel : ObservableObject
{
    private const int PageSize = 25;
    private readonly SessionHistoryQueries sessionHistoryQueries;
    private readonly GameMonitorStatus gameMonitorStatus;
    private readonly RecordingStatus recordingStatus;
    private readonly ILogger<SessionsViewModel> logger;
    private readonly CancellationToken applicationStopping;
    private bool _isLoading;
    private bool _hasLoaded;
    private bool _isDetailsLoading;
    private bool _preparingNavigation;
    private string? _errorMessage;
    private string? _detailsErrorMessage;
    private string _searchText = string.Empty;
    private string _selectedGameFilter = "All games";
    private SessionHistoryStatusFilter _selectedStatusFilter;
    private SessionHistoryEntry? _selectedEntry;
    private SessionDetails? _selectedDetails;
    private int _pageIndex;
    private long _totalCount;
    private CancellationTokenSource? _pageLoadCancellation;
    private CancellationTokenSource? _detailsLoadCancellation;

    public ObservableCollection<SessionHistoryEntry> Sessions { get; } = [];
    public IReadOnlyList<string> GameFilters { get; } = ["All games", "Roblox", "Rainbow Six Siege"];
    public IReadOnlyList<SessionHistoryStatusFilter> StatusFilters { get; } =
        Enum.GetValues<SessionHistoryStatusFilter>();

    public GameMonitorStatus GameMonitorStatus => gameMonitorStatus;
    public RecordingStatus RecordingStatus => recordingStatus;
    public AsyncCommand ApplyFiltersCommand { get; }
    public AsyncCommand PreviousPageCommand { get; }
    public AsyncCommand NextPageCommand { get; }
    public AsyncCommand OpenEvidenceCommand { get; }

    public event Action<Guid>? EvidenceNavigationRequested;

    public SessionsViewModel(
        SessionHistoryQueries sessionHistoryQueries,
        GameMonitorStatus gameMonitorStatus,
        RecordingStatus recordingStatus,
        IHostApplicationLifetime applicationLifetime,
        ILogger<SessionsViewModel> logger)
    {
        this.sessionHistoryQueries = sessionHistoryQueries;
        this.gameMonitorStatus = gameMonitorStatus;
        this.recordingStatus = recordingStatus;
        applicationStopping = applicationLifetime.ApplicationStopping;
        this.logger = logger;
        ApplyFiltersCommand = new AsyncCommand(_ => LoadAsync());
        PreviousPageCommand = new AsyncCommand(_ => ChangePageAsync(-1), _ => CanGoToPreviousPage);
        NextPageCommand = new AsyncCommand(_ => ChangePageAsync(1), _ => CanGoToNextPage);
        OpenEvidenceCommand = new AsyncCommand(
            parameter =>
            {
                if (parameter is Guid evidenceId && evidenceId != Guid.Empty)
                {
                    EvidenceNavigationRequested?.Invoke(evidenceId);
                }

                return Task.CompletedTask;
            },
            parameter => parameter is Guid evidenceId && evidenceId != Guid.Empty);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(IsNotLoading));
                OnPropertyChanged(nameof(HasNoResults));
                PreviousPageCommand.NotifyCanExecuteChanged();
                NextPageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsNotLoading => !IsLoading;
    public bool HasLoaded
    {
        get => _hasLoaded;
        private set
        {
            if (SetProperty(ref _hasLoaded, value))
            {
                OnPropertyChanged(nameof(HasNoResults));
                OnPropertyChanged(nameof(HasEmptyWorkspace));
            }
        }
    }

    public bool IsDetailsLoading
    {
        get => _isDetailsLoading;
        private set => SetProperty(ref _isDetailsLoading, value);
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

    public string? DetailsErrorMessage
    {
        get => _detailsErrorMessage;
        private set
        {
            if (SetProperty(ref _detailsErrorMessage, value))
            {
                OnPropertyChanged(nameof(HasDetailsError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasDetailsError => !string.IsNullOrEmpty(DetailsErrorMessage);
    public bool HasSessions => Sessions.Count > 0;
    public bool HasEmptyWorkspace => HasLoaded && !IsLoading && !HasError && TotalCount == 0 &&
                                     string.IsNullOrWhiteSpace(SearchText) &&
                                     SelectedGameFilter == "All games" &&
                                     SelectedStatusFilter == SessionHistoryStatusFilter.All;
    public bool HasNoResults => HasLoaded && !IsLoading && !HasError && TotalCount == 0 && !HasEmptyWorkspace;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                OnPropertyChanged(nameof(HasEmptyWorkspace));
                OnPropertyChanged(nameof(HasNoResults));
            }
        }
    }

    public string SelectedGameFilter
    {
        get => _selectedGameFilter;
        set
        {
            if (SetProperty(ref _selectedGameFilter, value))
            {
                OnPropertyChanged(nameof(HasEmptyWorkspace));
                OnPropertyChanged(nameof(HasNoResults));
                if (HasLoaded && !_preparingNavigation)
                {
                    _ = LoadAsync();
                }
            }
        }
    }

    public SessionHistoryStatusFilter SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (SetProperty(ref _selectedStatusFilter, value))
            {
                OnPropertyChanged(nameof(HasEmptyWorkspace));
                OnPropertyChanged(nameof(HasNoResults));
                if (HasLoaded && !_preparingNavigation)
                {
                    _ = LoadAsync();
                }
            }
        }
    }

    public SessionHistoryEntry? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (SetProperty(ref _selectedEntry, value))
            {
                OnPropertyChanged(nameof(HasSelectedEntry));
                _ = LoadDetailsAsync(value);
            }
        }
    }

    public SessionDetails? SelectedDetails
    {
        get => _selectedDetails;
        private set
        {
            if (SetProperty(ref _selectedDetails, value))
            {
                OnPropertyChanged(nameof(HasSelectedDetails));
            }
        }
    }

    public bool HasSelectedEntry => SelectedEntry is not null;
    public bool HasSelectedDetails => SelectedDetails is not null;
    public long TotalCount
    {
        get => _totalCount;
        private set
        {
            if (SetProperty(ref _totalCount, value))
            {
                OnPropertyChanged(nameof(PageSummary));
                OnPropertyChanged(nameof(HasEmptyWorkspace));
                OnPropertyChanged(nameof(HasNoResults));
            }
        }
    }

    public int PageIndex
    {
        get => _pageIndex;
        private set
        {
            if (SetProperty(ref _pageIndex, value))
            {
                OnPropertyChanged(nameof(PageSummary));
                PreviousPageCommand.NotifyCanExecuteChanged();
                NextPageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string PageSummary =>
        TotalCount == 0
            ? "No matching sessions"
            : $"Showing {PageIndex * PageSize + 1}-{Math.Min((PageIndex + 1L) * PageSize, TotalCount)} of {TotalCount}";

    private bool CanGoToPreviousPage => !IsLoading && PageIndex > 0;
    private bool CanGoToNextPage => !IsLoading && (PageIndex + 1L) * PageSize < TotalCount;

    public Task LoadAsync(CancellationToken cancellationToken = default)
    {
        PageIndex = 0;
        return LoadPageAsync(cancellationToken);
    }

    public void SearchForSession(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("A session ID is required.", nameof(sessionId));
        }

        _preparingNavigation = true;
        SearchText = sessionId.ToString("D");
        SelectedGameFilter = "All games";
        SelectedStatusFilter = SessionHistoryStatusFilter.All;
        _preparingNavigation = false;
        PageIndex = 0;
    }

    private async Task ChangePageAsync(int direction)
    {
        var targetPage = PageIndex + direction;
        if (targetPage < 0 || targetPage * (long)PageSize >= TotalCount)
        {
            return;
        }

        PageIndex = targetPage;
        await LoadPageAsync();
    }

    private async Task LoadPageAsync(CancellationToken cancellationToken = default)
    {
        _pageLoadCancellation?.Cancel();
        var currentLoad = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _pageLoadCancellation = currentLoad;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var result = await sessionHistoryQueries.GetPageAsync(
                new SessionHistoryQuery(
                    SearchText,
                    SelectedGameFilter == "All games" ? null : SelectedGameFilter,
                    SelectedStatusFilter,
                    PageSize,
                    PageIndex * PageSize),
                currentLoad.Token);
            if (currentLoad.IsCancellationRequested)
            {
                return;
            }

            var selectedId = SelectedEntry?.Session.Id;
            Sessions.Clear();
            foreach (var entry in result.Entries)
            {
                Sessions.Add(entry);
            }

            TotalCount = result.TotalCount;
            OnPropertyChanged(nameof(HasSessions));
            OnPropertyChanged(nameof(HasEmptyWorkspace));
            OnPropertyChanged(nameof(HasNoResults));
            HasLoaded = true;
            SelectedEntry = Sessions.FirstOrDefault(entry => entry.Session.Id == selectedId) ??
                            Sessions.FirstOrDefault();
        }
        catch (OperationCanceledException) when (currentLoad.IsCancellationRequested)
        {
        }
        catch (Exception) when (currentLoad.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unable to load session history");
            ErrorMessage = "Sessions could not be loaded. Check the local database and try again.";
        }
        finally
        {
            if (ReferenceEquals(_pageLoadCancellation, currentLoad))
            {
                _pageLoadCancellation = null;
                IsLoading = false;
            }

            currentLoad.Dispose();
        }
    }

    private async Task LoadDetailsAsync(SessionHistoryEntry? entry)
    {
        _detailsLoadCancellation?.Cancel();
        if (entry is null)
        {
            SelectedDetails = null;
            DetailsErrorMessage = null;
            IsDetailsLoading = false;
            return;
        }

        var currentLoad = CancellationTokenSource.CreateLinkedTokenSource(applicationStopping);
        _detailsLoadCancellation = currentLoad;
        IsDetailsLoading = true;
        DetailsErrorMessage = null;
        SelectedDetails = null;
        try
        {
            var details = await sessionHistoryQueries.GetDetailsAsync(entry, currentLoad.Token);
            if (!currentLoad.IsCancellationRequested)
            {
                SelectedDetails = details;
            }
        }
        catch (OperationCanceledException) when (currentLoad.IsCancellationRequested)
        {
        }
        catch (Exception) when (currentLoad.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unable to load details for session {SessionId}", entry.Session.Id);
            DetailsErrorMessage = "Session details could not be loaded. Try selecting the session again.";
        }
        finally
        {
            if (ReferenceEquals(_detailsLoadCancellation, currentLoad))
            {
                _detailsLoadCancellation = null;
                IsDetailsLoading = false;
            }

            currentLoad.Dispose();
        }
    }
}
