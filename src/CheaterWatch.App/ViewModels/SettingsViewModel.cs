using System.Globalization;
using System.Windows;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Application;
using CheaterWatch.Infrastructure.Media;
using Microsoft.Extensions.Logging;
using WpfApplication = System.Windows.Application;

namespace CheaterWatch.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly IAppSettingsStore _settingsStore;
    private readonly IAppSettingsValueStore _settingsValueStore;
    private readonly GameMonitoringOptions _monitoringOptions;
    private readonly RecordingOptions _recordingOptions;
    private readonly GameplayAnalysisOptions _gameplayAnalysisOptions;
    private readonly IGameplayAnalysisService _gameplayAnalysisService;
    private readonly IGameplayAnalysisProviderSelector _analysisProviderSelector;
    private readonly LlamaCppEngineService _llamaEngineService;
    private readonly ILogger<SettingsViewModel> _logger;
    private Task _pendingSave = Task.CompletedTask;
    private bool _isLoading;
    private bool _hasLoaded;
    private bool _showFullEvidencePaths;
    private bool _monitorRoblox;
    private bool _monitorRainbowSixSiege;
    private bool _recordRoblox = true;
    private bool _recordRainbowSixSiege = true;
    private bool _autoAnalyzeCompletedRecordings;
    private bool _enableGameplayAnalysis;
    private string? _statusMessage;
    private bool _statusIsError;
    private string _selectedAnalysisProviderId = GameplayAnalysisProviderIds.PixelDiffV1;
    private string _llamaServerPath = string.Empty;
    private string _llamaMainModelPath = string.Empty;
    private string _llamaProjectorPath = string.Empty;
    private string _llamaHost = "127.0.0.1";
    private string _llamaPort = "9330";
    private string _llamaContextSize = "4096";
    private string _llamaGpuLayerCount = "-1";
    private string _llamaStartupTimeoutSeconds = "180";
    private string _llamaVisionRequestTimeoutSeconds = "600";

    public SettingsViewModel(
        IAppSettingsStore settingsStore,
        IAppSettingsValueStore settingsValueStore,
        GameMonitoringOptions monitoringOptions,
        RecordingOptions recordingOptions,
        GameplayAnalysisOptions gameplayAnalysisOptions,
        IGameplayAnalysisService gameplayAnalysisService,
        IGameplayAnalysisProviderSelector analysisProviderSelector,
        LlamaCppEngineService llamaEngineService,
        ILogger<SettingsViewModel> logger)
    {
        _settingsStore = settingsStore;
        _settingsValueStore = settingsValueStore;
        _monitoringOptions = monitoringOptions;
        _recordingOptions = recordingOptions;
        _gameplayAnalysisOptions = gameplayAnalysisOptions;
        _gameplayAnalysisService = gameplayAnalysisService;
        _analysisProviderSelector = analysisProviderSelector;
        _llamaEngineService = llamaEngineService;
        _logger = logger;
        ApplyLlamaEngineSettingsCommand = new AsyncCommand(
            _ => ApplyLlamaEngineSettingsAsync(),
            _ => HasLoaded);
        ApplyGameplayAnalysisProviderCommand = new AsyncCommand(
            _ => ApplyGameplayAnalysisProviderAsync(),
            _ => HasLoaded);
        _llamaEngineService.StatusChanged += OnLlamaEngineStatusChanged;
        _analysisProviderSelector.SelectionChanged += OnAnalysisProviderSelectionChanged;
    }

    public AsyncCommand ApplyLlamaEngineSettingsCommand { get; }
    public AsyncCommand ApplyGameplayAnalysisProviderCommand { get; }

    public LlamaCppEngineStatus EngineStatus => _llamaEngineService.Status;
    public IReadOnlyList<AnalysisProviderOptionViewModel> AnalysisProviderOptions =>
        _analysisProviderSelector.GetProviders()
            .Select(CreateAnalysisProviderOption)
            .ToArray();

    public string SelectedAnalysisProviderStatus =>
        AnalysisProviderOptions.FirstOrDefault(option =>
            option.ProviderId == SelectedAnalysisProviderId)?.StatusMessage ?? "Select a registered provider.";

    public string SelectedAnalysisProviderId
    {
        get => _selectedAnalysisProviderId;
        set
        {
            if (SetProperty(ref _selectedAnalysisProviderId, value))
            {
                OnPropertyChanged(nameof(SelectedAnalysisProviderStatus));
            }
        }
    }

    public string LlamaServerPath
    {
        get => _llamaServerPath;
        set => SetProperty(ref _llamaServerPath, value);
    }

    public string LlamaMainModelPath
    {
        get => _llamaMainModelPath;
        set => SetProperty(ref _llamaMainModelPath, value);
    }

    public string LlamaProjectorPath
    {
        get => _llamaProjectorPath;
        set => SetProperty(ref _llamaProjectorPath, value);
    }

    public string LlamaHost
    {
        get => _llamaHost;
        set => SetProperty(ref _llamaHost, value);
    }

    public string LlamaPort
    {
        get => _llamaPort;
        set => SetProperty(ref _llamaPort, value);
    }

    public string LlamaContextSize
    {
        get => _llamaContextSize;
        set => SetProperty(ref _llamaContextSize, value);
    }

    public string LlamaGpuLayerCount
    {
        get => _llamaGpuLayerCount;
        set => SetProperty(ref _llamaGpuLayerCount, value);
    }

    public string LlamaStartupTimeoutSeconds
    {
        get => _llamaStartupTimeoutSeconds;
        set => SetProperty(ref _llamaStartupTimeoutSeconds, value);
    }

    public string LlamaVisionRequestTimeoutSeconds
    {
        get => _llamaVisionRequestTimeoutSeconds;
        set => SetProperty(ref _llamaVisionRequestTimeoutSeconds, value);
    }

    public bool HasLoaded
    {
        get => _hasLoaded;
        private set
        {
            if (SetProperty(ref _hasLoaded, value))
            {
                ApplyLlamaEngineSettingsCommand.NotifyCanExecuteChanged();
                ApplyGameplayAnalysisProviderCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool ShowFullEvidencePaths
    {
        get => _showFullEvidencePaths;
        set
        {
            if (SetProperty(ref _showFullEvidencePaths, value) && !_isLoading)
            {
                StatusMessage = null;
                _pendingSave = SavePreferenceAsync(
                    _pendingSave,
                    AppSettingKeys.ShowFullEvidencePaths,
                    value);
            }
        }
    }

    public bool MonitorRoblox
    {
        get => _monitorRoblox;
        set
        {
            if (SetProperty(ref _monitorRoblox, value) && !_isLoading)
            {
                _monitoringOptions.RobloxEnabled = value;
                StatusMessage = null;
                _pendingSave = SavePreferenceAsync(_pendingSave, AppSettingKeys.MonitorRoblox, value);
            }
        }
    }

    public bool MonitorRainbowSixSiege
    {
        get => _monitorRainbowSixSiege;
        set
        {
            if (SetProperty(ref _monitorRainbowSixSiege, value) && !_isLoading)
            {
                _monitoringOptions.RainbowSixSiegeEnabled = value;
                StatusMessage = null;
                _pendingSave = SavePreferenceAsync(
                    _pendingSave,
                    AppSettingKeys.MonitorRainbowSixSiege,
                    value);
            }
        }
    }

    public bool RecordRoblox
    {
        get => _recordRoblox;
        set
        {
            if (SetProperty(ref _recordRoblox, value) && !_isLoading)
            {
                _recordingOptions.RobloxEnabled = value;
                StatusMessage = null;
                _pendingSave = SavePreferenceAsync(_pendingSave, AppSettingKeys.RecordRoblox, value);
            }
        }
    }

    public bool RecordRainbowSixSiege
    {
        get => _recordRainbowSixSiege;
        set
        {
            if (SetProperty(ref _recordRainbowSixSiege, value) && !_isLoading)
            {
                _recordingOptions.RainbowSixSiegeEnabled = value;
                StatusMessage = null;
                _pendingSave = SavePreferenceAsync(
                    _pendingSave,
                    AppSettingKeys.RecordRainbowSixSiege,
                    value);
            }
        }
    }

    public bool AutoAnalyzeCompletedRecordings
    {
        get => _autoAnalyzeCompletedRecordings;
        set
        {
            if (SetProperty(ref _autoAnalyzeCompletedRecordings, value) && !_isLoading)
            {
                _recordingOptions.AutoAnalyzeCompletedRecordings = value;
                StatusMessage = null;
                _pendingSave = SavePreferenceAsync(
                    _pendingSave,
                    AppSettingKeys.AutoAnalyzeCompletedRecordings,
                    value);
            }
        }
    }

    public bool EnableGameplayAnalysis
    {
        get => _enableGameplayAnalysis;
        set
        {
            if (SetProperty(ref _enableGameplayAnalysis, value) && !_isLoading)
            {
                _gameplayAnalysisOptions.Enabled = value;
                StatusMessage = null;
                _pendingSave = SavePreferenceAsync(
                    _pendingSave,
                    AppSettingKeys.EnableGameplayAnalysis,
                    value);
                OnPropertyChanged(nameof(AnalysisCapability));
            }
        }
    }

    public GameplayAnalysisCapability AnalysisCapability => _gameplayAnalysisService.GetCapability();

    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatusMessage));
            }
        }
    }

    public bool HasStatusMessage => !string.IsNullOrEmpty(StatusMessage);

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (HasLoaded || _isLoading)
        {
            return;
        }

        _isLoading = true;
        try
        {
            ShowFullEvidencePaths = await _settingsStore.GetBooleanAsync(
                AppSettingKeys.ShowFullEvidencePaths,
                defaultValue: false,
                cancellationToken);
            MonitorRoblox = await _settingsStore.GetBooleanAsync(
                AppSettingKeys.MonitorRoblox,
                defaultValue: false,
                cancellationToken);
            MonitorRainbowSixSiege = await _settingsStore.GetBooleanAsync(
                AppSettingKeys.MonitorRainbowSixSiege,
                defaultValue: false,
                cancellationToken);
            RecordRoblox = await _settingsStore.GetBooleanAsync(
                AppSettingKeys.RecordRoblox,
                defaultValue: true,
                cancellationToken);
            RecordRainbowSixSiege = await _settingsStore.GetBooleanAsync(
                AppSettingKeys.RecordRainbowSixSiege,
                defaultValue: true,
                cancellationToken);
            AutoAnalyzeCompletedRecordings = await _settingsStore.GetBooleanAsync(
                AppSettingKeys.AutoAnalyzeCompletedRecordings,
                defaultValue: false,
                cancellationToken);
            EnableGameplayAnalysis = await _settingsStore.GetBooleanAsync(
                AppSettingKeys.EnableGameplayAnalysis,
                defaultValue: false,
                cancellationToken);
            _monitoringOptions.RobloxEnabled = MonitorRoblox;
            _monitoringOptions.RainbowSixSiegeEnabled = MonitorRainbowSixSiege;
            _recordingOptions.RobloxEnabled = RecordRoblox;
            _recordingOptions.RainbowSixSiegeEnabled = RecordRainbowSixSiege;
            _recordingOptions.AutoAnalyzeCompletedRecordings = AutoAnalyzeCompletedRecordings;
            _gameplayAnalysisOptions.Enabled = EnableGameplayAnalysis;
            await _llamaEngineService.LoadSettingsAsync(cancellationToken);
            var selectedProviderId = await _settingsValueStore.GetValueAsync(
                AppSettingKeys.SelectedGameplayAnalysisProvider,
                cancellationToken);
            if (selectedProviderId is not null)
            {
                _analysisProviderSelector.SelectProvider(selectedProviderId);
            }

            SelectedAnalysisProviderId = _analysisProviderSelector.SelectedProviderId;
            LoadLlamaEngineFields(_llamaEngineService.Settings);
            OnPropertyChanged(nameof(EngineStatus));
            OnPropertyChanged(nameof(AnalysisCapability));
            OnPropertyChanged(nameof(AnalysisProviderOptions));
            OnPropertyChanged(nameof(SelectedAnalysisProviderStatus));
            StatusMessage = null;
            StatusIsError = false;
            HasLoaded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to load application settings");
            StatusMessage = "Settings could not be loaded. Changes may not be saved.";
            StatusIsError = true;
            HasLoaded = true;
        }
        finally
        {
            _isLoading = false;
        }
    }

    internal Task FlushPendingSaveAsync() => _pendingSave;

    private async Task SavePreferenceAsync(Task previousSave, string key, bool value)
    {
        try
        {
            await previousSave;
            await _settingsStore.SetBooleanAsync(
                key,
                value);
            StatusMessage = "Preference saved on this device.";
            StatusIsError = false;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to save application settings");
            StatusMessage = "The preference could not be saved. Check the local database.";
            StatusIsError = true;
        }
    }

    private async Task ApplyLlamaEngineSettingsAsync()
    {
        if (!int.TryParse(LlamaPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ||
            !int.TryParse(LlamaContextSize, NumberStyles.Integer, CultureInfo.InvariantCulture, out var contextSize) ||
            !int.TryParse(LlamaGpuLayerCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gpuLayerCount) ||
            !int.TryParse(
                LlamaStartupTimeoutSeconds,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var startupTimeoutSeconds) ||
            !int.TryParse(
                LlamaVisionRequestTimeoutSeconds,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var visionRequestTimeoutSeconds))
        {
            StatusMessage = "Port, context size, GPU layers, startup timeout, and vision request timeout must be whole numbers.";
            StatusIsError = true;
            return;
        }

        var settings = new LlamaCppEngineSettings
        {
            ExecutablePath = LlamaServerPath.Trim(),
            MainModelPath = LlamaMainModelPath.Trim(),
            ProjectorPath = LlamaProjectorPath.Trim(),
            Host = LlamaHost.Trim(),
            Port = port,
            ContextSize = contextSize,
            GpuLayerCount = gpuLayerCount,
            StartupTimeoutSeconds = startupTimeoutSeconds,
            VisionRequestTimeoutSeconds = visionRequestTimeoutSeconds
        };

        try
        {
            var ready = await _llamaEngineService.ApplySettingsAndStartAsync(settings);
            OnPropertyChanged(nameof(EngineStatus));
            StatusMessage = _llamaEngineService.Status.Message;
            StatusIsError = !ready;
            OnPropertyChanged(nameof(AnalysisCapability));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to apply llama.cpp engine settings");
            StatusMessage = $"AI engine settings could not be applied: {exception.Message}";
            StatusIsError = true;
        }
    }

    private async Task ApplyGameplayAnalysisProviderAsync()
    {
        var selectedProvider = _analysisProviderSelector.GetProviders()
            .FirstOrDefault(provider => provider.ProviderId == SelectedAnalysisProviderId);
        if (selectedProvider is null)
        {
            StatusMessage = "The selected analysis provider is not registered.";
            StatusIsError = true;
            return;
        }

        try
        {
            await _settingsValueStore.SetValueAsync(
                AppSettingKeys.SelectedGameplayAnalysisProvider,
                selectedProvider.ProviderId);
            _analysisProviderSelector.SelectProvider(selectedProvider.ProviderId);

            if (selectedProvider.IsAi)
            {
                var ready = await _llamaEngineService.StartAsync();
                OnPropertyChanged(nameof(EngineStatus));
                OnPropertyChanged(nameof(AnalysisProviderOptions));
                OnPropertyChanged(nameof(SelectedAnalysisProviderStatus));
                StatusMessage = ready
                    ? $"Selected {selectedProvider.DisplayName}; the managed vision engine is ready."
                    : $"Selected {selectedProvider.DisplayName}, but it is unavailable: {_llamaEngineService.Status.Message}";
                StatusIsError = !ready;
            }
            else
            {
                StatusMessage = $"{selectedProvider.DisplayName} selected. It analyzes pixel changes deterministically and is not an AI model.";
                StatusIsError = false;
            }

            OnPropertyChanged(nameof(AnalysisCapability));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to select gameplay analysis provider {ProviderId}", SelectedAnalysisProviderId);
            SelectedAnalysisProviderId = _analysisProviderSelector.SelectedProviderId;
            StatusMessage = $"The analysis provider could not be selected: {exception.Message}";
            StatusIsError = true;
        }
    }

    private AnalysisProviderOptionViewModel CreateAnalysisProviderOption(
        GameplayAnalysisProviderDescriptor provider)
    {
        if (!provider.IsAi)
        {
            return new AnalysisProviderOptionViewModel(
                provider.ProviderId,
                provider.DisplayName,
                provider.ModelId,
                provider.IsAvailable ? "Available" : "Faulted",
                provider.UnavailableReason ?? "Deterministic pixel-difference analysis; no AI model is used.");
        }

        return new AnalysisProviderOptionViewModel(
            provider.ProviderId,
            provider.DisplayName,
            provider.ModelId,
            _llamaEngineService.VisionAvailabilityState,
            _llamaEngineService.VisionAvailabilityMessage);
    }

    private void LoadLlamaEngineFields(LlamaCppEngineSettings settings)
    {
        LlamaServerPath = settings.ExecutablePath;
        LlamaMainModelPath = settings.MainModelPath;
        LlamaProjectorPath = settings.ProjectorPath;
        LlamaHost = settings.Host;
        LlamaPort = settings.Port.ToString(CultureInfo.InvariantCulture);
        LlamaContextSize = settings.ContextSize.ToString(CultureInfo.InvariantCulture);
        LlamaGpuLayerCount = settings.GpuLayerCount.ToString(CultureInfo.InvariantCulture);
        LlamaStartupTimeoutSeconds = settings.StartupTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        LlamaVisionRequestTimeoutSeconds =
            settings.VisionRequestTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    }

    private void OnLlamaEngineStatusChanged(object? sender, EventArgs eventArgs)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            OnPropertyChanged(nameof(EngineStatus));
            OnPropertyChanged(nameof(AnalysisCapability));
            OnPropertyChanged(nameof(AnalysisProviderOptions));
            OnPropertyChanged(nameof(SelectedAnalysisProviderStatus));
            return;
        }

        _ = dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(EngineStatus));
            OnPropertyChanged(nameof(AnalysisCapability));
            OnPropertyChanged(nameof(AnalysisProviderOptions));
            OnPropertyChanged(nameof(SelectedAnalysisProviderStatus));
        });
    }

    private void OnAnalysisProviderSelectionChanged(object? sender, EventArgs eventArgs)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            OnPropertyChanged(nameof(AnalysisCapability));
            OnPropertyChanged(nameof(AnalysisProviderOptions));
            OnPropertyChanged(nameof(SelectedAnalysisProviderStatus));
            return;
        }

        _ = dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(AnalysisCapability));
            OnPropertyChanged(nameof(AnalysisProviderOptions));
            OnPropertyChanged(nameof(SelectedAnalysisProviderStatus));
        });
    }
}

public sealed record AnalysisProviderOptionViewModel(
    string ProviderId,
    string DisplayName,
    string ModelId,
    string Availability,
    string StatusMessage);
