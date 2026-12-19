using System.Globalization;
using System.Net;
using System.Text.Json;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Infrastructure.Media;

public sealed class LlamaCppServerOutputEventArgs(bool isStandardError, string message) : EventArgs
{
    public bool IsStandardError { get; } = isStandardError;
    public string Message { get; } = message;
}

public sealed class LlamaCppEngineService : IAsyncDisposable, IDisposable
{
    private const string MainModelFileName = "SmolVLM2-2.2B-Instruct-Q4_K_M.gguf";
    private const string ProjectorFileName = "mmproj-SmolVLM2-2.2B-Instruct-Q8_0.gguf";
    private const int MaximumDiagnosticLines = 80;
    private const int MaximumDiagnosticLineLength = 2048;
    private static readonly TimeSpan ProcessCloseTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProcessKillTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadinessPollInterval = TimeSpan.FromMilliseconds(250);
    private readonly IAppSettingsValueStore _settingsStore;
    private readonly ILlamaCppServerProcessFactory _processFactory;
    private readonly HttpClient _httpClient;
    private readonly LlamaCppVisionModelClient _visionClient;
    private readonly LlamaCppVisionModelOptions _visionOptions;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _statusSync = new();
    private readonly object _diagnosticsSync = new();
    private readonly Queue<string> _diagnostics = new();
    private volatile ILlamaCppServerProcess? _ownedProcess;
    private Task _processMonitor = Task.CompletedTask;
    private LlamaCppEngineStatus _status = new(
        LlamaCppEngineState.Stopped,
        "The local vision engine has not started.",
        null,
        false);
    private LlamaCppEngineSettings _settings = new();
    private bool _settingsLoaded;
    private volatile bool _stoppingProcess;
    private bool _disposed;

    public LlamaCppEngineService(
        IAppSettingsValueStore settingsStore,
        ILlamaCppServerProcessFactory processFactory,
        HttpClient httpClient,
        LlamaCppVisionModelClient visionClient,
        LlamaCppVisionModelOptions visionOptions)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(processFactory);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(visionClient);
        ArgumentNullException.ThrowIfNull(visionOptions);
        _settingsStore = settingsStore;
        _processFactory = processFactory;
        _httpClient = httpClient;
        _visionClient = visionClient;
        _visionOptions = visionOptions;
        _visionClient.AvailabilityChanged += OnVisionAvailabilityChanged;
    }

    public event EventHandler? StatusChanged;
    public event EventHandler<LlamaCppServerOutputEventArgs>? ServerOutput;

    public LlamaCppEngineStatus Status
    {
        get
        {
            lock (_statusSync)
            {
                return _status;
            }
        }
    }

    public LlamaCppEngineSettings Settings => _settings;

    public string VisionAvailabilityState
    {
        get
        {
            var status = Status;
            return status.State switch
            {
                LlamaCppEngineState.Starting => "Starting",
                LlamaCppEngineState.Stopping => "Stopping",
                LlamaCppEngineState.Ready when _visionClient.IsAvailable => "Ready",
                LlamaCppEngineState.Ready => "Faulted",
                LlamaCppEngineState.Failed when HasAnyConfiguredEnginePath => "Faulted",
                LlamaCppEngineState.Failed => "Not configured",
                LlamaCppEngineState.Stopped when HasConfiguredEnginePaths => "Engine stopped",
                _ => "Not configured"
            };
        }
    }

    public string VisionAvailabilityMessage
    {
        get
        {
            var status = Status;
            return VisionAvailabilityState switch
            {
                "Ready" => status.Message,
                "Faulted" when status.State == LlamaCppEngineState.Ready =>
                    _visionClient.UnavailableReason ?? "The vision provider is unavailable despite engine readiness.",
                "Faulted" => status.Message,
                "Starting" or "Stopping" => status.Message,
                "Engine stopped" => "Configured paths are saved; start the engine to verify them and check server readiness.",
                _ => "Configure or discover llama-server.exe, the SmolVLM2 model, and its multimodal projector."
            };
        }
    }

    public IReadOnlyList<string> Diagnostics
    {
        get
        {
            lock (_diagnosticsSync)
            {
                return _diagnostics.ToArray();
            }
        }
    }

    public async Task LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await LoadSettingsCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!_settingsLoaded)
            {
                await LoadSettingsCoreAsync(cancellationToken).ConfigureAwait(false);
            }

            return await StartCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CleanupFailedStartAsync().ConfigureAwait(false);
            _visionClient.MarkUnavailable("Engine startup was cancelled.");
            SetStatus(new LlamaCppEngineStatus(
                LlamaCppEngineState.Stopped,
                "Engine startup was cancelled.",
                null,
                false));
            throw;
        }
        catch (OperationCanceledException)
        {
            await CleanupFailedStartAsync().ConfigureAwait(false);
            var message = AddRecentDiagnostics(
                $"llama.cpp did not become ready within {_settings.StartupTimeoutSeconds} seconds.");
            _visionClient.MarkUnavailable(message);
            SetStatus(new LlamaCppEngineStatus(LlamaCppEngineState.Failed, message, null, false));
            return false;
        }
        catch (Exception exception)
        {
            await CleanupFailedStartAsync().ConfigureAwait(false);
            var message = AddRecentDiagnostics(exception.Message);
            _visionClient.MarkUnavailable(message);
            SetStatus(new LlamaCppEngineStatus(LlamaCppEngineState.Failed, message, null, false));
            return false;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<bool> ApplySettingsAndStartAsync(
        LlamaCppEngineSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            ValidateSettings(settings);
            if (_ownedProcess is null && Status.IsReady)
            {
                SetStatus(new LlamaCppEngineStatus(
                    LlamaCppEngineState.Stopping,
                    "Applying updated local vision engine settings.",
                    Status.ModelId,
                    false));
            }

            await StopOwnedProcessCoreAsync().ConfigureAwait(false);
            _visionClient.MarkUnavailable("Applying updated local vision engine settings.");
            SetStatus(new LlamaCppEngineStatus(
                LlamaCppEngineState.Stopped,
                "Applying updated local vision engine settings.",
                null,
                false));
            await PersistSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
            _settings = settings;
            _settingsLoaded = true;
            return await StartCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CleanupFailedStartAsync().ConfigureAwait(false);
            _visionClient.MarkUnavailable("Engine configuration was cancelled.");
            SetStatus(new LlamaCppEngineStatus(
                LlamaCppEngineState.Stopped,
                "Engine configuration was cancelled.",
                null,
                false));
            throw;
        }
        catch (OperationCanceledException)
        {
            await CleanupFailedStartAsync().ConfigureAwait(false);
            var message = AddRecentDiagnostics(
                $"llama.cpp did not become ready within {_settings.StartupTimeoutSeconds} seconds.");
            _visionClient.MarkUnavailable(message);
            SetStatus(new LlamaCppEngineStatus(LlamaCppEngineState.Failed, message, null, false));
            return false;
        }
        catch (Exception exception)
        {
            await CleanupFailedStartAsync().ConfigureAwait(false);
            var message = AddRecentDiagnostics(exception.Message);
            _visionClient.MarkUnavailable(message);
            SetStatus(new LlamaCppEngineStatus(LlamaCppEngineState.Failed, message, null, false));
            return false;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State == LlamaCppEngineState.Stopped && _ownedProcess is null)
            {
                _visionClient.MarkUnavailable("The local vision engine is stopped.");
                return;
            }

            if (_ownedProcess is null && Status.IsReady)
            {
                SetStatus(new LlamaCppEngineStatus(
                    LlamaCppEngineState.Stopping,
                    "Stopping the local vision engine connection.",
                    Status.ModelId,
                    false));
            }

            await StopOwnedProcessCoreAsync().ConfigureAwait(false);
            _visionClient.MarkUnavailable("The local vision engine is stopped.");
            SetStatus(new LlamaCppEngineStatus(
                LlamaCppEngineState.Stopped,
                "The local vision engine is stopped.",
                null,
                false));
        }
        catch (Exception exception)
        {
            var message = AddRecentDiagnostics($"The local vision engine did not stop cleanly: {exception.Message}");
            _visionClient.MarkUnavailable(message);
            SetStatus(new LlamaCppEngineStatus(
                LlamaCppEngineState.Failed,
                message,
                null,
                _ownedProcess is not null));
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _visionClient.AvailabilityChanged -= OnVisionAvailabilityChanged;
            _disposed = true;
            _lifecycleGate.Dispose();
        }
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    private async Task LoadSettingsCoreAsync(CancellationToken cancellationToken)
    {
        if (_settingsLoaded)
        {
            return;
        }

        var executablePath = await GetSettingAsync(
            AppSettingKeys.LlamaServerExecutablePath,
            cancellationToken).ConfigureAwait(false);
        var mainModelPath = await GetSettingAsync(
            AppSettingKeys.LlamaMainModelPath,
            cancellationToken).ConfigureAwait(false);
        var projectorPath = await GetSettingAsync(
            AppSettingKeys.LlamaProjectorPath,
            cancellationToken).ConfigureAwait(false);
        var host = await GetSettingAsync(AppSettingKeys.LlamaHost, cancellationToken).ConfigureAwait(false);
        var port = await GetIntegerSettingAsync(AppSettingKeys.LlamaPort, 9330, cancellationToken)
            .ConfigureAwait(false);
        var contextSize = await GetIntegerSettingAsync(AppSettingKeys.LlamaContextSize, 4096, cancellationToken)
            .ConfigureAwait(false);
        var gpuLayerCount = await GetIntegerSettingAsync(AppSettingKeys.LlamaGpuLayerCount, -1, cancellationToken)
            .ConfigureAwait(false);
        var startupTimeoutSeconds = await GetIntegerSettingAsync(
                AppSettingKeys.LlamaStartupTimeoutSeconds,
                180,
                cancellationToken)
            .ConfigureAwait(false);
        var visionRequestTimeoutSeconds = await GetIntegerSettingAsync(
                AppSettingKeys.LlamaVisionRequestTimeoutSeconds,
                600,
                cancellationToken)
            .ConfigureAwait(false);

        var settings = new LlamaCppEngineSettings
        {
            ExecutablePath = executablePath ?? string.Empty,
            MainModelPath = mainModelPath ?? string.Empty,
            ProjectorPath = projectorPath ?? string.Empty,
            Host = host ?? "127.0.0.1",
            Port = port,
            ContextSize = contextSize,
            GpuLayerCount = gpuLayerCount,
            StartupTimeoutSeconds = startupTimeoutSeconds,
            VisionRequestTimeoutSeconds = visionRequestTimeoutSeconds
        };
        ValidateSettings(settings);
        _settings = settings;
        _settingsLoaded = true;
    }

    private async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken) =>
        await _settingsStore.GetValueAsync(key, cancellationToken).ConfigureAwait(false);

    private async Task<int> GetIntegerSettingAsync(
        string key,
        int defaultValue,
        CancellationToken cancellationToken)
    {
        var value = await GetSettingAsync(key, cancellationToken).ConfigureAwait(false);
        if (value is null)
        {
            return defaultValue;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new InvalidDataException($"The stored value for setting '{key}' is not a valid integer.");
    }

    private async Task PersistSettingsAsync(
        LlamaCppEngineSettings settings,
        CancellationToken cancellationToken)
    {
        await _settingsStore.SetValuesAsync(
            new Dictionary<string, string>
            {
                [AppSettingKeys.LlamaServerExecutablePath] = settings.ExecutablePath,
                [AppSettingKeys.LlamaMainModelPath] = settings.MainModelPath,
                [AppSettingKeys.LlamaProjectorPath] = settings.ProjectorPath,
                [AppSettingKeys.LlamaHost] = settings.Host,
                [AppSettingKeys.LlamaPort] = settings.Port.ToString(CultureInfo.InvariantCulture),
                [AppSettingKeys.LlamaContextSize] = settings.ContextSize.ToString(CultureInfo.InvariantCulture),
                [AppSettingKeys.LlamaGpuLayerCount] = settings.GpuLayerCount.ToString(CultureInfo.InvariantCulture),
                [AppSettingKeys.LlamaStartupTimeoutSeconds] =
                    settings.StartupTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
                [AppSettingKeys.LlamaVisionRequestTimeoutSeconds] =
                    settings.VisionRequestTimeoutSeconds.ToString(CultureInfo.InvariantCulture)
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> StartCoreAsync(CancellationToken cancellationToken)
    {
        if (Status.IsReady && (_ownedProcess is null || !_ownedProcess.HasExited))
        {
            return true;
        }

        if (_ownedProcess is not null)
        {
            await StopOwnedProcessCoreAsync().ConfigureAwait(false);
        }

        SetStatus(new LlamaCppEngineStatus(
            LlamaCppEngineState.Starting,
            "Locating llama.cpp and the configured vision model.",
            null,
            false));

        var resolved = ResolvePaths(_settings, cancellationToken);
        ValidateSettings(resolved);
        _settings = resolved;
        await PersistSettingsAsync(resolved, cancellationToken).ConfigureAwait(false);

        var endpoint = new Uri($"http://{resolved.Host}:{resolved.Port}/");
        var expectedModelId = Path.GetFileName(resolved.MainModelPath);
        _visionOptions.Endpoint = endpoint;
        _visionOptions.ModelName = expectedModelId;
        _visionOptions.RequestTimeout = TimeSpan.FromSeconds(resolved.VisionRequestTimeoutSeconds);

        using var startupTimeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(resolved.StartupTimeoutSeconds));
        using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            startupTimeout.Token);

        var existing = await ProbeEndpointAsync(endpoint, expectedModelId, startupCancellation.Token)
            .ConfigureAwait(false);
        if (existing.Kind == EndpointProbeKind.Incompatible)
        {
            throw new InvalidOperationException(existing.Message);
        }

        if (existing.Kind == EndpointProbeKind.Ready)
        {
            await ConfirmVisionClientAsync(cancellationToken).ConfigureAwait(false);
            SetStatus(new LlamaCppEngineStatus(
                LlamaCppEngineState.Ready,
                $"Reusing compatible llama.cpp server ({existing.ModelId}). This process is not owned by OmniSight.",
                existing.ModelId,
                false));
            return true;
        }

        var expectedId = expectedModelId;
        var executable = resolved.ExecutablePath;
        if (existing.Kind == EndpointProbeKind.Loading)
        {
            var loadedModel = await WaitForReadinessAsync(
                    endpoint,
                    expectedId,
                    process: null,
                    startupCancellation.Token)
                .ConfigureAwait(false);
            await ConfirmVisionClientAsync(cancellationToken).ConfigureAwait(false);
            SetStatus(new LlamaCppEngineStatus(
                LlamaCppEngineState.Ready,
                $"Reusing compatible llama.cpp server ({loadedModel}). This process is not owned by OmniSight.",
                loadedModel,
                false));
            return true;
        }

        var arguments = CreateArguments(resolved, expectedId);
        _ownedProcess = _processFactory.Start(
            executable,
            arguments,
            line => CaptureServerOutput(isStandardError: false, line),
            line => CaptureServerOutput(isStandardError: true, line));
        var startedProcess = _ownedProcess;
        _stoppingProcess = false;
        _processMonitor = MonitorProcessExitAsync(startedProcess);

        SetStatus(new LlamaCppEngineStatus(
            LlamaCppEngineState.Starting,
            "llama.cpp started; waiting for the configured model to become ready.",
            null,
            true));

        try
        {
            var modelId = await WaitForReadinessAsync(
                    endpoint,
                    expectedId,
                    startedProcess,
                    startupCancellation.Token)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await ConfirmVisionClientAsync(cancellationToken).ConfigureAwait(false);
            if (startedProcess.HasExited)
            {
                throw new InvalidOperationException(
                    $"llama-server.exe exited with code {startedProcess.ExitCode} during readiness.");
            }

            SetStatus(new LlamaCppEngineStatus(
                LlamaCppEngineState.Ready,
                $"llama.cpp is ready with model '{modelId}'.",
                modelId,
                true));
            return true;
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested &&
            startupTimeout.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"llama.cpp did not become ready within {resolved.StartupTimeoutSeconds} seconds.");
        }
    }

    private async Task<EndpointProbeResult> ProbeEndpointAsync(
        Uri endpoint,
        string expectedModelId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token);
            using var response = await _httpClient.GetAsync(
                    new Uri(endpoint, "v1/models"),
                    HttpCompletionOption.ResponseHeadersRead,
                    linkedCancellation.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return new EndpointProbeResult(EndpointProbeKind.Loading, null, null);
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                return new EndpointProbeResult(
                    EndpointProbeKind.Incompatible,
                    null,
                    $"The configured endpoint responded with HTTP {(int)response.StatusCode}; it is not a compatible llama.cpp model endpoint.");
            }

            var body = await LlamaCppVisionModelClient.ReadLimitedContentAsync(
                    response.Content,
                    64 * 1024,
                    linkedCancellation.Token)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            if (LlamaCppVisionModelClient.TryFindModel(document.RootElement, expectedModelId, out var modelId))
            {
                return new EndpointProbeResult(EndpointProbeKind.Ready, modelId, null);
            }

            var reportedModels = ReadModelIds(document.RootElement);
            return new EndpointProbeResult(
                EndpointProbeKind.Incompatible,
                null,
                $"The configured llama.cpp endpoint is serving '{string.Join(", ", reportedModels)}', not the expected model '{expectedModelId}'.");
        }
        catch (HttpRequestException exception) when (exception.StatusCode is null)
        {
            return new EndpointProbeResult(EndpointProbeKind.Unavailable, null, exception.Message);
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested)
        {
            return new EndpointProbeResult(EndpointProbeKind.Unavailable, null, "The endpoint probe timed out.");
        }
        catch (JsonException exception)
        {
            return new EndpointProbeResult(
                EndpointProbeKind.Incompatible,
                null,
                $"The configured endpoint returned invalid model metadata: {exception.Message}");
        }
        catch (InvalidDataException exception)
        {
            return new EndpointProbeResult(EndpointProbeKind.Incompatible, null, exception.Message);
        }
    }

    private async Task<string> WaitForReadinessAsync(
        Uri endpoint,
        string expectedModelId,
        ILlamaCppServerProcess? process,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process?.HasExited == true)
            {
                throw new InvalidOperationException(
                    $"llama-server.exe exited with code {process.ExitCode} before becoming ready.");
            }

            var probe = await ProbeEndpointAsync(endpoint, expectedModelId, cancellationToken).ConfigureAwait(false);
            if (probe.Kind == EndpointProbeKind.Ready)
            {
                return probe.ModelId!;
            }

            if (probe.Kind == EndpointProbeKind.Incompatible)
            {
                throw new InvalidOperationException(probe.Message);
            }

            await Task.Delay(ReadinessPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ConfirmVisionClientAsync(CancellationToken cancellationToken)
    {
        await _visionClient.RefreshAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        if (!_visionClient.IsAvailable)
        {
            throw new InvalidOperationException(
                _visionClient.UnavailableReason ?? "The vision client could not connect to the ready llama.cpp server.");
        }
    }

    private async Task MonitorProcessExitAsync(ILlamaCppServerProcess process)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            CaptureServerOutput(isStandardError: true, $"Unable to monitor llama-server.exe: {exception.Message}");
            return;
        }

        if (!ReferenceEquals(_ownedProcess, process) || _stoppingProcess)
        {
            return;
        }

        var message = AddRecentDiagnostics(
            $"The OmniSight-owned llama-server.exe exited unexpectedly with code {process.ExitCode}.");
        _visionClient.MarkUnavailable(message);
        SetStatus(new LlamaCppEngineStatus(LlamaCppEngineState.Failed, message, null, true));
    }

    private void OnVisionAvailabilityChanged(object? sender, EventArgs eventArgs)
    {
        if (!Status.IsReady || _visionClient.IsAvailable || _stoppingProcess)
        {
            return;
        }

        var message = _visionClient.UnavailableReason ?? "The local vision provider became unavailable.";
        SetStatus(new LlamaCppEngineStatus(
            LlamaCppEngineState.Failed,
            message,
            null,
            _ownedProcess is not null));
    }

    private async Task StopOwnedProcessCoreAsync()
    {
        var process = _ownedProcess;
        if (process is null)
        {
            return;
        }

        _stoppingProcess = true;
        _visionClient.MarkUnavailable("The local vision engine is stopping.");
        SetStatus(new LlamaCppEngineStatus(
            LlamaCppEngineState.Stopping,
            "Stopping the llama.cpp process started by OmniSight.",
            Status.ModelId,
            true));

        try
        {
            if (!process.HasExited)
            {
                var closeRequested = false;
                try
                {
                    closeRequested = process.TryCloseMainWindow();
                }
                catch (InvalidOperationException exception)
                {
                    CaptureServerOutput(isStandardError: true, exception.Message);
                }

                if (closeRequested)
                {
                    await WaitForExitWithinAsync(process, ProcessCloseTimeout).ConfigureAwait(false);
                }

                if (!process.HasExited)
                {
                    process.KillEntireProcessTree();
                    await WaitForExitWithinAsync(process, ProcessKillTimeout).ConfigureAwait(false);
                }
            }

            if (!process.HasExited)
            {
                throw new TimeoutException("llama-server.exe remained alive after the bounded termination attempt.");
            }

            await process.DisposeAsync().ConfigureAwait(false);
            _ownedProcess = null;
            await _processMonitor.ConfigureAwait(false);
        }
        finally
        {
            _stoppingProcess = false;
        }
    }

    private static async Task WaitForExitWithinAsync(ILlamaCppServerProcess process, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    private async Task CleanupFailedStartAsync()
    {
        if (_ownedProcess is null)
        {
            return;
        }

        try
        {
            await StopOwnedProcessCoreAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            CaptureServerOutput(isStandardError: true, $"Failed to clean up llama-server.exe: {exception.Message}");
        }
    }

    private LlamaCppEngineSettings ResolvePaths(
        LlamaCppEngineSettings settings,
        CancellationToken cancellationToken)
    {
        var executablePath = ResolveExecutablePath(settings.ExecutablePath, cancellationToken);
        var executableDirectory = Path.GetDirectoryName(executablePath)
            ?? throw new InvalidDataException("The llama-server executable path has no parent directory.");
        var modelRoots = GetModelSearchRoots(executableDirectory);
        var mainModelPath = ResolveFilePath(
            settings.MainModelPath,
            MainModelFileName,
            modelRoots,
            cancellationToken);
        var projectorPath = ResolveFilePath(
            settings.ProjectorPath,
            ProjectorFileName,
            modelRoots,
            cancellationToken);
        return settings with
        {
            ExecutablePath = executablePath,
            MainModelPath = mainModelPath,
            ProjectorPath = projectorPath
        };
    }

    private static string ResolveExecutablePath(string configuredPath, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var fullPath = Path.GetFullPath(configuredPath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("The configured llama.cpp server executable was not found.", fullPath);
            }

            if (!string.Equals(Path.GetFileName(fullPath), "llama-server.exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The configured server executable must be named llama-server.exe.");
            }

            return fullPath;
        }

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "llama-server.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "llama.cpp",
                "llama-server.exe")
        };
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            candidates.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(directory => Path.Combine(directory.Trim(), "llama-server.exe")));
        }

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new FileNotFoundException(
            "Could not locate llama-server.exe automatically. Set its path in AI engine settings.");
    }

    private static string ResolveFilePath(
        string configuredPath,
        string expectedFileName,
        IReadOnlyList<string> searchRoots,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var fullPath = Path.GetFullPath(configuredPath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"The configured model file '{expectedFileName}' was not found.", fullPath);
            }

            if (!string.Equals(Path.GetFileName(fullPath), expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"The configured model file must be named '{expectedFileName}'.");
            }

            return fullPath;
        }

        foreach (var root in searchRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(root) &&
                string.Equals(Path.GetFileName(root), expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(root);
            }

            if (!Directory.Exists(root))
            {
                continue;
            }

            var found = Directory.EnumerateFiles(
                    root,
                    expectedFileName,
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        MaxRecursionDepth = 8
                    })
                .FirstOrDefault();
            if (found is not null)
            {
                return Path.GetFullPath(found);
            }
        }

        throw new FileNotFoundException(
            $"Could not locate '{expectedFileName}' automatically. Set its path in AI engine settings.");
    }

    private static IReadOnlyList<string> GetModelSearchRoots(string executableDirectory)
    {
        var roots = new List<string>
        {
            executableDirectory,
            Path.Combine(executableDirectory, "models"),
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "models"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "llama.cpp",
                "models")
        };
        foreach (var variable in new[] { "HF_HUB_CACHE", "HUGGINGFACE_HUB_CACHE", "LLAMA_MODEL_DIR" })
        {
            var root = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(root))
            {
                roots.Add(root);
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            roots.Add(Path.Combine(
                userProfile,
                ".cache",
                "huggingface",
                "hub",
                "models--ggml-org--SmolVLM2-2.2B-Instruct-GGUF"));
        }

        return roots;
    }

    private static IReadOnlyList<string> CreateArguments(
        LlamaCppEngineSettings settings,
        string expectedModelId) =>
    [
        "--model", settings.MainModelPath,
        "--mmproj", settings.ProjectorPath,
        "--host", settings.Host,
        "--port", settings.Port.ToString(CultureInfo.InvariantCulture),
        "--ctx-size", settings.ContextSize.ToString(CultureInfo.InvariantCulture),
        "--n-gpu-layers", settings.GpuLayerCount.ToString(CultureInfo.InvariantCulture),
        "--alias", expectedModelId
    ];

    private static IReadOnlyList<string> ReadModelIds(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var models) ||
            models.ValueKind != JsonValueKind.Array)
        {
            return ["unknown"];
        }

        return models.EnumerateArray()
            .Select(model =>
                model.ValueKind == JsonValueKind.Object &&
                model.TryGetProperty("id", out var id) &&
                id.ValueKind == JsonValueKind.String
                    ? id.GetString()
                    : null)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Take(8)
            .ToArray();
    }

    private static void ValidateSettings(LlamaCppEngineSettings settings)
    {
        if (!string.Equals(settings.Host, "127.0.0.1", StringComparison.Ordinal) ||
            settings.Port is < 1 or > 65535 ||
            settings.ContextSize is < 512 or > 1_048_576 ||
            settings.GpuLayerCount is < -1 or > 4096 ||
            settings.StartupTimeoutSeconds is < 1 or > 900 ||
            settings.VisionRequestTimeoutSeconds is < 30 or > 1800)
        {
            throw new ArgumentException(
                "AI engine settings are invalid. Host must be 127.0.0.1; port, context, GPU layers, startup timeout, and vision request timeout must be within supported ranges.",
                nameof(settings));
        }
    }

    private void CaptureServerOutput(bool isStandardError, string line)
    {
        var message = SanitizeServerOutput(line);
        lock (_diagnosticsSync)
        {
            _diagnostics.Enqueue(message);
            while (_diagnostics.Count > MaximumDiagnosticLines)
            {
                _diagnostics.Dequeue();
            }
        }

        ServerOutput?.Invoke(this, new LlamaCppServerOutputEventArgs(isStandardError, message));
    }

    private static string SanitizeServerOutput(string line)
    {
        var imagePayloadStart = line.IndexOf("data:image/", StringComparison.OrdinalIgnoreCase);
        if (imagePayloadStart >= 0)
        {
            return $"{line[..imagePayloadStart]}[image payload redacted]";
        }

        if (line.Length > MaximumDiagnosticLineLength)
        {
            return "[long server output redacted]";
        }

        return line;
    }

    private string AddRecentDiagnostics(string message)
    {
        var recent = Diagnostics.TakeLast(6);
        var summary = string.Join(Environment.NewLine, recent);
        return string.IsNullOrWhiteSpace(summary)
            ? message
            : $"{message}{Environment.NewLine}Recent llama.cpp output:{Environment.NewLine}{summary}";
    }

    private void SetStatus(LlamaCppEngineStatus status)
    {
        lock (_statusSync)
        {
            _status = status;
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private bool HasAnyConfiguredEnginePath =>
        !string.IsNullOrWhiteSpace(_settings.ExecutablePath) ||
        !string.IsNullOrWhiteSpace(_settings.MainModelPath) ||
        !string.IsNullOrWhiteSpace(_settings.ProjectorPath);

    private bool HasConfiguredEnginePaths =>
        !string.IsNullOrWhiteSpace(_settings.ExecutablePath) &&
        !string.IsNullOrWhiteSpace(_settings.MainModelPath) &&
        !string.IsNullOrWhiteSpace(_settings.ProjectorPath);

    private enum EndpointProbeKind
    {
        Unavailable,
        Loading,
        Ready,
        Incompatible
    }

    private sealed record EndpointProbeResult(
        EndpointProbeKind Kind,
        string? ModelId,
        string? Message);
}
