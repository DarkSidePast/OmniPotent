using System.Windows.Threading;

namespace CheaterWatch.App.ViewModels;

public sealed class GameMonitorStatus(Dispatcher dispatcher) : ObservableObject
{
    private string _robloxStatus = "Monitoring disabled";
    private string _rainbowSixSiegeStatus = "Monitoring disabled";
    private bool _isRobloxMonitoringEnabled;
    private bool _isRainbowSixSiegeMonitoringEnabled;
    private bool _isDetectionUnavailable;

    public string RobloxStatus
    {
        get => _robloxStatus;
        private set => SetProperty(ref _robloxStatus, value);
    }

    public string RainbowSixSiegeStatus
    {
        get => _rainbowSixSiegeStatus;
        private set => SetProperty(ref _rainbowSixSiegeStatus, value);
    }

    public bool IsRobloxMonitoringEnabled => _isRobloxMonitoringEnabled;
    public bool IsRainbowSixSiegeMonitoringEnabled => _isRainbowSixSiegeMonitoringEnabled;
    public bool IsAnyMonitoringEnabled => _isRobloxMonitoringEnabled || _isRainbowSixSiegeMonitoringEnabled;
    public bool IsDetectionUnavailable => _isDetectionUnavailable;
    public string MonitoringStatusText =>
        _isDetectionUnavailable
            ? "Detection unavailable"
            : IsAnyMonitoringEnabled
                ? "Monitoring active"
                : "Monitoring inactive";

    internal Task UpdateAsync(
        bool robloxEnabled,
        int robloxProcessCount,
        bool siegeEnabled,
        int siegeProcessCount) =>
        dispatcher.InvokeAsync(() =>
        {
            var wasRobloxEnabled = _isRobloxMonitoringEnabled;
            var wasSiegeEnabled = _isRainbowSixSiegeMonitoringEnabled;
            var wasDetectionUnavailable = _isDetectionUnavailable;
            var previousOverallMonitoring = IsAnyMonitoringEnabled;

            _isRobloxMonitoringEnabled = robloxEnabled;
            _isRainbowSixSiegeMonitoringEnabled = siegeEnabled;
            _isDetectionUnavailable = false;
            RobloxStatus = GetStatus(robloxEnabled, robloxProcessCount);
            RainbowSixSiegeStatus = GetStatus(siegeEnabled, siegeProcessCount);

            if (wasRobloxEnabled != _isRobloxMonitoringEnabled)
            {
                OnPropertyChanged(nameof(IsRobloxMonitoringEnabled));
            }

            if (wasSiegeEnabled != _isRainbowSixSiegeMonitoringEnabled)
            {
                OnPropertyChanged(nameof(IsRainbowSixSiegeMonitoringEnabled));
            }

            if (previousOverallMonitoring != IsAnyMonitoringEnabled)
            {
                OnPropertyChanged(nameof(IsAnyMonitoringEnabled));
            }

            if (wasDetectionUnavailable != _isDetectionUnavailable)
            {
                OnPropertyChanged(nameof(IsDetectionUnavailable));
            }

            if (wasDetectionUnavailable ||
                previousOverallMonitoring != IsAnyMonitoringEnabled)
            {
                OnPropertyChanged(nameof(MonitoringStatusText));
            }
        }).Task;

    internal Task SetErrorAsync() =>
        dispatcher.InvokeAsync(() =>
        {
            var wasDetectionUnavailable = _isDetectionUnavailable;
            _isDetectionUnavailable = true;
            RobloxStatus = "Detection unavailable; see application log";
            RainbowSixSiegeStatus = "Detection unavailable; see application log";
            if (!wasDetectionUnavailable)
            {
                OnPropertyChanged(nameof(IsDetectionUnavailable));
                OnPropertyChanged(nameof(MonitoringStatusText));
            }
        }).Task;

    private static string GetStatus(bool enabled, int processCount) =>
        !enabled
            ? "Monitoring disabled"
            : processCount == 0
                ? "No game process detected"
                : $"Game detected · {processCount} process{(processCount == 1 ? string.Empty : "es")}";
}
