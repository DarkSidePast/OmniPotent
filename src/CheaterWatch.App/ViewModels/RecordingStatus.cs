using System.Windows.Input;
using System.Windows.Threading;
using CheaterWatch.Application;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Models;
using Microsoft.Extensions.Logging;

namespace CheaterWatch.App.ViewModels;

public sealed class RecordingStatus : ObservableObject
{
    private readonly Dispatcher _dispatcher;
    private readonly IRecordingCoordinator _coordinator;
    private readonly ILogger<RecordingStatus> _logger;
    private readonly DispatcherTimer _durationTimer;
    private RecordingSnapshot? _roblox;
    private RecordingSnapshot? _siege;

    public RecordingStatus(
        Dispatcher dispatcher,
        IRecordingCoordinator coordinator,
        ILogger<RecordingStatus> logger)
    {
        _dispatcher = dispatcher;
        _coordinator = coordinator;
        _logger = logger;
        StopRecordingCommand = new StopCommand(this);
        coordinator.StateChanged += OnStateChanged;
        _durationTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(1),
            DispatcherPriority.Background,
            OnDurationTimerTick,
            dispatcher);
    }

    public ICommand StopRecordingCommand { get; }
    public string RobloxStatus => GetStatus(_roblox);
    public string SiegeStatus => GetStatus(_siege);
    public string? RobloxOutputPath => _roblox?.OutputPath;
    public string? SiegeOutputPath => _siege?.OutputPath;
    public bool HasActiveRecording => IsActive(_roblox) || IsActive(_siege);
    public bool HasRecordingError => _roblox?.State == RecordingState.Failed || _siege?.State == RecordingState.Failed;
    public string RecordingStatusText =>
        HasActiveRecording
            ? "Active"
            : HasRecordingError
                ? "Failed"
                : "Inactive";

    public string? ActiveRecordingDetails
    {
        get
        {
            var recording = IsActive(_roblox) ? _roblox : IsActive(_siege) ? _siege : null;
            if (recording is null)
            {
                return null;
            }

            var game = recording.Game == SupportedGame.Roblox ? "Roblox" : "Rainbow Six Siege";
            return $"{game} · session {recording.SessionId} · {recording.State}";
        }
    }

    private void OnStateChanged(RecordingSnapshot snapshot)
    {
        _ = _dispatcher.InvokeAsync(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(RecordingSnapshot snapshot)
    {
        if (snapshot.Game == SupportedGame.Roblox)
        {
            _roblox = snapshot;
        }
        else
        {
            _siege = snapshot;
        }

        OnPropertyChanged(nameof(RobloxStatus));
        OnPropertyChanged(nameof(SiegeStatus));
        OnPropertyChanged(nameof(RobloxOutputPath));
        OnPropertyChanged(nameof(SiegeOutputPath));
        OnPropertyChanged(nameof(HasActiveRecording));
        OnPropertyChanged(nameof(HasRecordingError));
        OnPropertyChanged(nameof(RecordingStatusText));
        OnPropertyChanged(nameof(ActiveRecordingDetails));
        ((StopCommand)StopRecordingCommand).NotifyCanExecuteChanged();
    }

    private void OnDurationTimerTick(object? sender, EventArgs e)
    {
        if (IsActive(_roblox) || IsActive(_siege))
        {
            OnPropertyChanged(nameof(RobloxStatus));
            OnPropertyChanged(nameof(SiegeStatus));
        }
    }

    private async Task StopAsync()
    {
        try
        {
            await _coordinator.StopAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to stop active recordings");
        }
    }

    private static bool IsActive(RecordingSnapshot? snapshot) =>
        snapshot?.State is RecordingState.Starting or RecordingState.Recording or RecordingState.Finalizing;

    private static string GetStatus(RecordingSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return "No active recording";
        }

        return snapshot.State switch
        {
            RecordingState.Starting => "Starting capture…",
            RecordingState.Recording => $"Recording · session {snapshot.SessionId} · {FormatDuration(snapshot.StartedAtUtc)}",
            RecordingState.Finalizing => "Finalizing recording…",
            RecordingState.Stopped => "Recording saved",
            RecordingState.Failed => $"Recording failed: {snapshot.Error}",
            _ => "No active recording"
        };
    }

    private static string FormatDuration(DateTimeOffset? startedAtUtc)
    {
        var duration = startedAtUtc.HasValue ? DateTimeOffset.UtcNow - startedAtUtc.Value : TimeSpan.Zero;
        return $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private sealed class StopCommand(RecordingStatus owner) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => owner.HasActiveRecording;

        public async void Execute(object? parameter) => await owner.StopAsync();

        public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
