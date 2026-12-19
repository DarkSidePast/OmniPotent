using System.Net;
using System.Text;
using System.Text.Json;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Media;
using StbImageNext;
using StbImageNext.Encoders;

namespace CheaterWatch.Tests;

public sealed class LlamaCppEngineServiceTests
{
    [Fact]
    public async Task StartsWithExpectedArgumentsWaitsForModelAndCapturesOutputAsynchronously()
    {
        var callCount = 0;
        await using var fixture = new Fixture((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/models", StringComparison.Ordinal) &&
                Interlocked.Increment(ref callCount) == 1)
            {
                throw new HttpRequestException("not started");
            }

            return Task.FromResult(CreateModelsResponse(Fixture.ExpectedModelId));
        });
        var outputs = new List<LlamaCppServerOutputEventArgs>();
        var outputsReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Service.ServerOutput += (_, output) =>
        {
            lock (outputs)
            {
                outputs.Add(output);
                if (outputs.Count == 2)
                {
                    outputsReceived.TrySetResult();
                }
            }
        };
        fixture.ProcessFactory.OnStart = (serverProcess, standardOutput, standardError) =>
        {
            _ = Task.Run(() => standardOutput("model loaded"));
            _ = Task.Run(() => standardError("data:image/png;base64,private-image"));
        };

        var started = await fixture.Service.StartAsync();

        Assert.True(started, fixture.Service.Status.Message);
        Assert.True(fixture.Service.Status.IsReady);
        Assert.True(fixture.Service.Status.OwnsProcess);
        Assert.Equal(Fixture.ExpectedModelId, fixture.Service.Status.ModelId);
        Assert.Equal(fixture.ExecutablePath, fixture.ProcessFactory.ExecutablePath);
        Assert.Equal(
            new[]
            {
                "--model", fixture.ModelPath,
                "--mmproj", fixture.ProjectorPath,
                "--host", "127.0.0.1",
                "--port", "9330",
                "--ctx-size", "4096",
                "--n-gpu-layers", "-1",
                "--alias", Fixture.ExpectedModelId
            },
            fixture.ProcessFactory.Arguments);

        await outputsReceived.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lock (outputs)
        {
            Assert.Contains(outputs, output => !output.IsStandardError && output.Message == "model loaded");
            Assert.Contains(outputs, output =>
                output.IsStandardError &&
                output.Message == "[image payload redacted]");
        }

        Assert.Equal(Fixture.ExpectedModelId, fixture.VisionClient.LoadedModelId);
    }

    [Fact]
    public async Task ReusesCompatibleExistingServerWithoutTakingOwnership()
    {
        await using var fixture = new Fixture((_, _) =>
            Task.FromResult(CreateModelsResponse(Fixture.ExpectedModelId)));

        Assert.Equal("Not configured", fixture.Service.VisionAvailabilityState);
        Assert.True(await fixture.Service.StartAsync());
        Assert.True(fixture.Service.Status.IsReady);
        Assert.Equal("Ready", fixture.Service.VisionAvailabilityState);
        Assert.False(fixture.Service.Status.OwnsProcess);
        Assert.Equal(0, fixture.ProcessFactory.StartCount);

        await fixture.Service.StopAsync();

        Assert.Equal(0, fixture.ProcessFactory.Process.KillCount);
        Assert.False(fixture.Service.Status.IsReady);
        Assert.Equal("Engine stopped", fixture.Service.VisionAvailabilityState);
    }

    [Fact]
    public async Task ReusesServerThatReportsTheLoadedModelAsAnAbsolutePath()
    {
        var modelId = string.Empty;
        await using var fixture = new Fixture((_, _) =>
            Task.FromResult(CreateModelsResponse(modelId)));
        modelId = fixture.ModelPath;

        Assert.True(await fixture.Service.StartAsync());

        Assert.True(fixture.Service.Status.IsReady);
        Assert.Equal(fixture.ModelPath, fixture.Service.Status.ModelId);
        Assert.False(fixture.Service.Status.OwnsProcess);
    }

    [Fact]
    public async Task PersistsAndAppliesConfigurableVisionRequestTimeout()
    {
        await using var fixture = new Fixture((_, _) =>
            Task.FromResult(CreateModelsResponse(Fixture.ExpectedModelId)));
        var settings = fixture.Settings with { VisionRequestTimeoutSeconds = 900 };

        Assert.True(await fixture.Service.ApplySettingsAndStartAsync(settings));

        Assert.Equal(TimeSpan.FromSeconds(900), fixture.VisionOptions.RequestTimeout);
        Assert.Equal(
            "900",
            await fixture.SettingsStore.GetValueAsync(AppSettingKeys.LlamaVisionRequestTimeoutSeconds));
    }

    [Fact]
    public async Task ImageInferenceFailureFaultsVisionAvailability()
    {
        await using var fixture = new Fixture((request, _) =>
            Task.FromResult(request.Method == HttpMethod.Get
                ? CreateModelsResponse(Fixture.ExpectedModelId)
                : new HttpResponseMessage(HttpStatusCode.BadRequest)));
        Assert.True(await fixture.Service.StartAsync());
        var capturedAtUtc = DateTimeOffset.UtcNow;
        var evidenceId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var request = new VisionModelRequest(
            evidenceId,
            sessionId,
            "Roblox",
            [
                new VisionModelFrame(
                    evidenceId,
                    sessionId,
                    TimeSpan.Zero,
                    capturedAtUtc,
                    "image/png",
                    PngEncoder.EncodeToByteArray(
                        [0, 0, 0, byte.MaxValue],
                        1,
                        1,
                        ColorComponents.RedGreenBlueAlpha))
            ]);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            fixture.VisionClient.AnalyzeFramesAsync(request));

        Assert.False(fixture.VisionClient.IsAvailable);
        Assert.Equal(LlamaCppEngineState.Failed, fixture.Service.Status.State);
        Assert.Equal("Faulted", fixture.Service.VisionAvailabilityState);
    }

    [Fact]
    public async Task ReportsModelMismatchWithoutStartingOrTerminatingAProcess()
    {
        await using var fixture = new Fixture((_, _) =>
            Task.FromResult(CreateModelsResponse("different-model.gguf")));

        Assert.False(await fixture.Service.StartAsync());

        Assert.Equal(LlamaCppEngineState.Failed, fixture.Service.Status.State);
        Assert.Equal("Faulted", fixture.Service.VisionAvailabilityState);
        Assert.Contains("not the expected model", fixture.Service.Status.Message);
        Assert.Equal(0, fixture.ProcessFactory.StartCount);
    }

    [Fact]
    public async Task TimesOutWhenTheServerNeverReportsTheExpectedModel()
    {
        var callCount = 0;
        await using var fixture = new Fixture((request, _) =>
            Interlocked.Increment(ref callCount) == 1
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("not started"))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        await fixture.SettingsStore.SetValueAsync(AppSettingKeys.LlamaStartupTimeoutSeconds, "1");

        Assert.False(await fixture.Service.StartAsync());

        Assert.Equal(LlamaCppEngineState.Failed, fixture.Service.Status.State);
        Assert.Contains("did not become ready within 1 seconds", fixture.Service.Status.Message);
        Assert.Equal(1, fixture.ProcessFactory.Process.KillCount);
        Assert.True(fixture.ProcessFactory.Process.IsDisposed);
    }

    [Fact]
    public async Task ReportsProcessExitDuringStartup()
    {
        var callCount = 0;
        await using var fixture = new Fixture((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/models", StringComparison.Ordinal))
            {
                return Interlocked.Increment(ref callCount) == 1
                    ? Task.FromException<HttpResponseMessage>(new HttpRequestException("not started"))
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(CreateModelsResponse(Fixture.ExpectedModelId));
        });
        fixture.ProcessFactory.OnStart = (process, _, _) => process.Exit(17);

        Assert.False(await fixture.Service.StartAsync());

        Assert.Equal(LlamaCppEngineState.Failed, fixture.Service.Status.State);
        Assert.Contains("exited with code 17", fixture.Service.Status.Message);
        Assert.True(fixture.ProcessFactory.Process.IsDisposed);
    }

    [Fact]
    public async Task CancellationStopsStartupAndCleansUpOwnedProcess()
    {
        var callCount = 0;
        var readinessStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture(async (request, cancellationToken) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                throw new HttpRequestException("not started");
            }

            readinessStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return CreateModelsResponse(Fixture.ExpectedModelId);
        });
        using var cancellation = new CancellationTokenSource();

        var start = fixture.Service.StartAsync(cancellation.Token);
        await readinessStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Starting", fixture.Service.VisionAvailabilityState);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.Equal(LlamaCppEngineState.Stopped, fixture.Service.Status.State);
        Assert.Equal(1, fixture.ProcessFactory.Process.KillCount);
        Assert.True(fixture.ProcessFactory.Process.IsDisposed);
    }

    [Fact]
    public async Task GracefulShutdownAvoidsFallbackKillAndCanBeRepeated()
    {
        await using var fixture = new Fixture(CreateOwnedServerResponse());
        fixture.ProcessFactory.Process.CloseSucceeds = true;

        Assert.True(await fixture.Service.StartAsync());
        await fixture.Service.StopAsync();
        await fixture.Service.StopAsync();

        Assert.Equal(1, fixture.ProcessFactory.Process.CloseCount);
        Assert.Equal(0, fixture.ProcessFactory.Process.KillCount);
        Assert.True(fixture.ProcessFactory.Process.IsDisposed);
        Assert.Equal(LlamaCppEngineState.Stopped, fixture.Service.Status.State);
    }

    [Fact]
    public async Task FallsBackToBoundedProcessTreeTerminationWhenGracefulCloseFails()
    {
        await using var fixture = new Fixture(CreateOwnedServerResponse());

        Assert.True(await fixture.Service.StartAsync());
        await fixture.Service.StopAsync();

        Assert.Equal(1, fixture.ProcessFactory.Process.CloseCount);
        Assert.Equal(1, fixture.ProcessFactory.Process.KillCount);
        Assert.True(fixture.ProcessFactory.Process.IsDisposed);
    }

    [Fact]
    public async Task RepeatedStartDoesNotLaunchDuplicateServer()
    {
        await using var fixture = new Fixture(CreateOwnedServerResponse());

        Assert.True(await fixture.Service.StartAsync());
        Assert.True(await fixture.Service.StartAsync());

        Assert.Equal(1, fixture.ProcessFactory.StartCount);
    }

    [Fact]
    public async Task DisposalStopsAndDisposesOwnedProcessButNotInjectedHttpClient()
    {
        var fixture = new Fixture(CreateOwnedServerResponse());
        Assert.True(await fixture.Service.StartAsync());
        var client = fixture.HttpClient;

        await fixture.Service.DisposeAsync();

        Assert.True(fixture.ProcessFactory.Process.IsDisposed);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("http://127.0.0.1:9330/v1/models")).StatusCode);
        await fixture.DisposeAsync();
    }

    [Fact]
    public async Task RejectsNonLoopbackConfiguration()
    {
        await using var fixture = new Fixture((_, _) =>
            Task.FromResult(CreateModelsResponse(Fixture.ExpectedModelId)));

        Assert.False(await fixture.Service.ApplySettingsAndStartAsync(
            fixture.Settings with { Host = "0.0.0.0" }));
        Assert.Contains("Host must be 127.0.0.1", fixture.Service.Status.Message);
        Assert.Equal(0, fixture.ProcessFactory.StartCount);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>
        CreateOwnedServerResponse()
    {
        var callCount = 0;
        return (_, _) => Interlocked.Increment(ref callCount) == 1
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("not started"))
            : Task.FromResult(CreateModelsResponse(Fixture.ExpectedModelId));
    }

    private static HttpResponseMessage CreateModelsResponse(string modelId) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { data = new[] { new { id = modelId } } }),
                Encoding.UTF8,
                "application/json")
        };

    private sealed class Fixture : IAsyncDisposable
    {
        public const string ExpectedModelId = "SmolVLM2-2.2B-Instruct-Q4_K_M.gguf";
        private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

        public Fixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        {
            _send = send;
            Directory.CreateDirectory(_root);
            ExecutablePath = Path.Combine(_root, "llama-server.exe");
            ModelPath = Path.Combine(_root, ExpectedModelId);
            ProjectorPath = Path.Combine(_root, "mmproj-SmolVLM2-2.2B-Instruct-Q8_0.gguf");
            File.WriteAllBytes(ExecutablePath, []);
            File.WriteAllBytes(ModelPath, []);
            File.WriteAllBytes(ProjectorPath, []);
            Settings = new LlamaCppEngineSettings
            {
                ExecutablePath = ExecutablePath,
                MainModelPath = ModelPath,
                ProjectorPath = ProjectorPath,
                StartupTimeoutSeconds = 3
            };
            ProcessFactory = new FakeProcessFactory();
            HttpClient = new HttpClient(new StubHandler((request, token) => _send(request, token)))
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            VisionOptions = new LlamaCppVisionModelOptions();
            VisionClient = new LlamaCppVisionModelClient(HttpClient, VisionOptions);
            SettingsStore = new MemorySettingsStore(new Dictionary<string, string>
            {
                [AppSettingKeys.LlamaServerExecutablePath] = Settings.ExecutablePath,
                [AppSettingKeys.LlamaMainModelPath] = Settings.MainModelPath,
                [AppSettingKeys.LlamaProjectorPath] = Settings.ProjectorPath,
                [AppSettingKeys.LlamaHost] = Settings.Host,
                [AppSettingKeys.LlamaPort] = Settings.Port.ToString(),
                [AppSettingKeys.LlamaContextSize] = Settings.ContextSize.ToString(),
                [AppSettingKeys.LlamaGpuLayerCount] = Settings.GpuLayerCount.ToString(),
                [AppSettingKeys.LlamaStartupTimeoutSeconds] = Settings.StartupTimeoutSeconds.ToString()
            });
            Service = new LlamaCppEngineService(
                SettingsStore,
                ProcessFactory,
                HttpClient,
                VisionClient,
                VisionOptions);
        }

        public string ExecutablePath { get; }
        public string ModelPath { get; }
        public string ProjectorPath { get; }
        public LlamaCppEngineSettings Settings { get; set; }
        public FakeProcessFactory ProcessFactory { get; }
        public MemorySettingsStore SettingsStore { get; }
        public HttpClient HttpClient { get; }
        public LlamaCppVisionModelOptions VisionOptions { get; }
        public LlamaCppVisionModelClient VisionClient { get; }
        public LlamaCppEngineService Service { get; }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            HttpClient.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeProcessFactory : ILlamaCppServerProcessFactory
    {
        private Action<string>? _standardOutput;
        private Action<string>? _standardError;

        public FakeServerProcess Process { get; } = new();
        public int StartCount { get; private set; }
        public string? ExecutablePath { get; private set; }
        public IReadOnlyList<string> Arguments { get; private set; } = [];
        public Action<FakeServerProcess, Action<string>, Action<string>>? OnStart { get; set; }

        public ILlamaCppServerProcess Start(
            string executablePath,
            IReadOnlyList<string> arguments,
            Action<string> standardOutput,
            Action<string> standardError)
        {
            StartCount++;
            ExecutablePath = executablePath;
            Arguments = arguments.ToArray();
            _standardOutput = standardOutput;
            _standardError = standardError;
            OnStart?.Invoke(Process, standardOutput, standardError);
            return Process;
        }

        public void EmitOutput(string line) => _standardOutput?.Invoke(line);
        public void EmitError(string line) => _standardError?.Invoke(line);
    }

    private sealed class FakeServerProcess : ILlamaCppServerProcess
    {
        private readonly TaskCompletionSource _exited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 1;
        public bool HasExited => _exited.Task.IsCompleted;
        public int? ExitCode { get; private set; }
        public int CloseCount { get; private set; }
        public int KillCount { get; private set; }
        public bool CloseSucceeds { get; set; }
        public bool IsDisposed { get; private set; }

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
            _exited.Task.WaitAsync(cancellationToken);

        public bool TryCloseMainWindow()
        {
            CloseCount++;
            if (CloseSucceeds)
            {
                Exit(0);
            }

            return CloseSucceeds;
        }

        public void KillEntireProcessTree()
        {
            KillCount++;
            Exit(9);
        }

        public void Exit(int exitCode)
        {
            ExitCode = exitCode;
            _exited.TrySetResult();
        }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MemorySettingsStore : IAppSettingsValueStore
    {
        private readonly Dictionary<string, string> _values;

        public MemorySettingsStore(Dictionary<string, string>? values = null) =>
            _values = values ?? new Dictionary<string, string>();

        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);
        }

        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task SetValuesAsync(
            IReadOnlyDictionary<string, string> values,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (key, value) in values)
            {
                _values[key] = value;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
