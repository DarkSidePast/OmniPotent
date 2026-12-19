using System.Collections.ObjectModel;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using Microsoft.Extensions.Logging;

namespace CheaterWatch.App.ViewModels;

public sealed class GameMonitorViewModel : ObservableObject
{
    private const int RecentSessionLimit = 5;
    private readonly ISessionRepository _sessionRepository;
    private readonly ILogger<GameMonitorViewModel> _logger;
    private bool _isLoading;
    private bool _hasLoaded;
    private string? _errorMessage;

    public GameMonitorViewModel(
        ISessionRepository sessionRepository,
        GameMonitorStatus gameMonitorStatus,
        RecordingStatus recordingStatus,
        SettingsViewModel settings,
        ILogger<GameMonitorViewModel> logger)
    {
        _sessionRepository = sessionRepository;
        _logger = logger;
        GameMonitorStatus = gameMonitorStatus;
        RecordingStatus = recordingStatus;
        Settings = settings;
        RefreshCommand = new AsyncCommand(_ => LoadAsync());
    }

    public AsyncCommand RefreshCommand { get; }
    public ObservableCollection<SessionRecord> RecentSessions { get; } = [];
    public GameMonitorStatus GameMonitorStatus { get; }
    public RecordingStatus RecordingStatus { get; }
    public SettingsViewModel Settings { get; }

    public SessionRecord? CurrentSession =>
        RecentSessions.FirstOrDefault(session => session.EndedAtUtc is null);

    public bool HasRecentActivity => RecentSessions.Count > 0;

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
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
            var sessions = await _sessionRepository.GetRecentWithCurrentAsync(
                RecentSessionLimit,
                cancellationToken);
            RecentSessions.Clear();
            foreach (var session in sessions)
            {
                RecentSessions.Add(session);
            }

            OnPropertyChanged(nameof(CurrentSession));
            OnPropertyChanged(nameof(HasRecentActivity));
            HasLoaded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to load recent game-monitor sessions");
            ErrorMessage = "Recent monitoring activity could not be loaded. Check the local database and try again.";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
