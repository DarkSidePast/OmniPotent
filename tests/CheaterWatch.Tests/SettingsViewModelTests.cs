using System.ComponentModel;
using System.Net;
using System.Net.Http;
using CheaterWatch.App.ViewModels;
using CheaterWatch.Application;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Media;
using CheaterWatch.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;

namespace CheaterWatch.Tests;

public sealed class SettingsViewModelTests
{
    [Fact]
    public async Task FreshProfileUsesExistingMonitoringRecordingAndAnalysisDefaults()
    {
        using var temporary = new TemporaryTestDatabase();
        var database = new SqliteDatabase(temporary.DatabasePath);
        await database.InitializeAsync();
        var settingsStore = new SqliteAppSettingsStore(database);

        await using var harness = CreateHarness(settingsStore, settingsStore);
        await harness.ViewModel.LoadAsync();

        Assert.True(harness.ViewModel.HasLoaded);
        Assert.False(harness.ViewModel.StatusIsError);
        Assert.Null(harness.ViewModel.StatusMessage);
        Assert.False(harness.ViewModel.AutoAnalyzeCompletedRecordings);
        Assert.False(harness.ViewModel.EnableGameplayAnalysis);
        Assert.False(harness.ViewModel.MonitorRoblox);
        Assert.False(harness.ViewModel.MonitorRainbowSixSiege);
        Assert.True(harness.ViewModel.RecordRoblox);
        Assert.True(harness.ViewModel.RecordRainbowSixSiege);
        Assert.False(harness.RecordingOptions.AutoAnalyzeCompletedRecordings);
        Assert.False(harness.MonitoringOptions.RobloxEnabled);
        Assert.False(harness.MonitoringOptions.RainbowSixSiegeEnabled);
        Assert.True(harness.RecordingOptions.RobloxEnabled);
        Assert.True(harness.RecordingOptions.RainbowSixSiegeEnabled);
        Assert.Equal(0, harness.ProcessFactory.StartCount);
    }

    [Fact]
    public async Task AutomaticAnalysisSettingPersistsAcrossDatabaseAndViewModelReopening()
    {
        using var temporary = new TemporaryTestDatabase();
        var database = new SqliteDatabase(temporary.DatabasePath);
        await database.InitializeAsync();
        var settingsStore = new SqliteAppSettingsStore(database);

        await using (var firstHarness = CreateHarness(settingsStore, settingsStore))
        {
            await firstHarness.ViewModel.LoadAsync();
            Assert.False(firstHarness.ViewModel.AutoAnalyzeCompletedRecordings);

            var enabledSave = WaitForStatusMessage(firstHarness.ViewModel);
            firstHarness.ViewModel.AutoAnalyzeCompletedRecordings = true;
            Assert.Equal("Preference saved on this device.", await enabledSave.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(firstHarness.RecordingOptions.AutoAnalyzeCompletedRecordings);

            var unrelatedSave = WaitForStatusMessage(firstHarness.ViewModel);
            firstHarness.ViewModel.ShowFullEvidencePaths = true;
            Assert.Equal("Preference saved on this device.", await unrelatedSave.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        var reopenedDatabase = new SqliteDatabase(temporary.DatabasePath);
        await reopenedDatabase.InitializeAsync();
        var reopenedStore = new SqliteAppSettingsStore(reopenedDatabase);
        Assert.True(await reopenedStore.GetBooleanAsync(
            AppSettingKeys.AutoAnalyzeCompletedRecordings,
            defaultValue: false));
        Assert.True(await reopenedStore.GetBooleanAsync(
            AppSettingKeys.ShowFullEvidencePaths,
            defaultValue: false));

        await using (var reopenedHarness = CreateHarness(reopenedStore, reopenedStore))
        {
            await reopenedHarness.ViewModel.LoadAsync();
            Assert.True(reopenedHarness.ViewModel.AutoAnalyzeCompletedRecordings);
            Assert.True(reopenedHarness.ViewModel.ShowFullEvidencePaths);

            var disabledSave = WaitForStatusMessage(reopenedHarness.ViewModel);
            reopenedHarness.ViewModel.AutoAnalyzeCompletedRecordings = false;
            Assert.Equal("Preference saved on this device.", await disabledSave.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        var finalStore = new SqliteAppSettingsStore(new SqliteDatabase(temporary.DatabasePath));
        Assert.False(await finalStore.GetBooleanAsync(
            AppSettingKeys.AutoAnalyzeCompletedRecordings,
            defaultValue: true));

        await using var finalHarness = CreateHarness(finalStore, finalStore);
        await finalHarness.ViewModel.LoadAsync();
        Assert.False(finalHarness.ViewModel.AutoAnalyzeCompletedRecordings);
        Assert.False(finalHarness.RecordingOptions.AutoAnalyzeCompletedRecordings);
    }

    [Fact]
    public async Task FailedPreferenceWriteIsReportedAsAnErrorNotASuccess()
    {
        var settingsStore = new InMemorySettingsStore { FailBooleanWrites = true };
        await using var harness = CreateHarness(settingsStore, settingsStore);
        await harness.ViewModel.LoadAsync();

        var saveMessage = WaitForStatusMessage(harness.ViewModel);
        harness.ViewModel.AutoAnalyzeCompletedRecordings = true;
        var message = await saveMessage.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("The preference could not be saved. Check the local database.", message);
        Assert.True(harness.ViewModel.StatusIsError);
        Assert.DoesNotContain("Preference saved", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsLoadFailureIsSurfacedAndLoadingSettles()
    {
        var settingsStore = new InMemorySettingsStore { FailBooleanReads = true };
        await using var harness = CreateHarness(settingsStore, settingsStore);

        await harness.ViewModel.LoadAsync();

        Assert.True(harness.ViewModel.HasLoaded);
        Assert.True(harness.ViewModel.StatusIsError);
        Assert.Equal("Settings could not be loaded. Changes may not be saved.", harness.ViewModel.StatusMessage);
    }

    private static SettingsViewModelHarness CreateHarness(
        IAppSettingsStore settingsStore,
        IAppSettingsValueStore settingsValueStore)
    {
        var httpClient = new HttpClient(new NoNetworkHandler());
        var visionOptions = new LlamaCppVisionModelOptions();
        var visionClient = new LlamaCppVisionModelClient(httpClient, visionOptions);
        var processFactory = new NoStartProcessFactory();
        var engine = new LlamaCppEngineService(
            settingsValueStore,
            processFactory,
            httpClient,
            visionClient,
            visionOptions);
        var monitoringOptions = new GameMonitoringOptions();
        var recordingOptions = new RecordingOptions();
        var gameplayAnalysisOptions = new GameplayAnalysisOptions();
        var analysisServices = new FakeAnalysisServices();
        var viewModel = new SettingsViewModel(
            settingsStore,
            settingsValueStore,
            monitoringOptions,
            recordingOptions,
            gameplayAnalysisOptions,
            analysisServices,
            analysisServices,
            engine,
            NullLogger<SettingsViewModel>.Instance);
        return new SettingsViewModelHarness(
            viewModel,
            engine,
            httpClient,
            processFactory,
            monitoringOptions,
            recordingOptions);
    }

    private static Task<string> WaitForStatusMessage(SettingsViewModel viewModel)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler? handler = null;
        handler = (_, eventArgs) =>
        {
            if (eventArgs.PropertyName == nameof(viewModel.StatusMessage) &&
                viewModel.StatusMessage is { } message)
            {
                viewModel.PropertyChanged -= handler;
                completion.TrySetResult(message);
            }
        };
        viewModel.PropertyChanged += handler;
        return completion.Task;
    }

    private sealed class SettingsViewModelHarness(
        SettingsViewModel viewModel,
        LlamaCppEngineService engine,
        HttpClient httpClient,
        NoStartProcessFactory processFactory,
        GameMonitoringOptions monitoringOptions,
        RecordingOptions recordingOptions) : IAsyncDisposable
    {
        public SettingsViewModel ViewModel { get; } = viewModel;
        public NoStartProcessFactory ProcessFactory { get; } = processFactory;
        public GameMonitoringOptions MonitoringOptions { get; } = monitoringOptions;
        public RecordingOptions RecordingOptions { get; } = recordingOptions;

        public async ValueTask DisposeAsync()
        {
            await engine.DisposeAsync();
            httpClient.Dispose();
        }
    }

    private sealed class InMemorySettingsStore : IAppSettingsStore, IAppSettingsValueStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public bool FailBooleanReads { get; init; }
        public bool FailBooleanWrites { get; init; }

        public Task<bool> GetBooleanAsync(
            string key,
            bool defaultValue,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailBooleanReads)
            {
                throw new IOException("Synthetic settings read failure.");
            }

            if (!_values.TryGetValue(key, out var value))
            {
                return Task.FromResult(defaultValue);
            }

            if (!bool.TryParse(value, out var result))
            {
                throw new InvalidDataException($"The test setting '{key}' is not a boolean.");
            }

            return Task.FromResult(result);
        }

        public Task SetBooleanAsync(
            string key,
            bool value,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailBooleanWrites)
            {
                throw new IOException("Synthetic settings write failure.");
            }

            _values[key] = value.ToString();
            return Task.CompletedTask;
        }

        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values.TryGetValue(key, out var value);
            return Task.FromResult(value);
        }

        public Task SetValueAsync(
            string key,
            string value,
            CancellationToken cancellationToken = default)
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

    private sealed class FakeAnalysisServices : IGameplayAnalysisService, IGameplayAnalysisProviderSelector
    {
        private readonly IReadOnlyList<GameplayAnalysisProviderDescriptor> _providers =
        [
            new(
                GameplayAnalysisProviderIds.SmolVlm2,
                GameplayAnalysisProviderIds.SmolVlm2Model,
                "Local vision test provider",
                true,
                false,
                "Unavailable in unit tests."),
            new(
                GameplayAnalysisProviderIds.PixelDiffV1,
                "pixel-diff-test",
                "Deterministic test provider",
                false,
                true,
                null)
        ];

        public event EventHandler? SelectionChanged;

        public string SelectedProviderId { get; private set; } = GameplayAnalysisProviderIds.PixelDiffV1;

        public IReadOnlyList<GameplayAnalysisProviderDescriptor> GetProviders() => _providers;

        public void SelectProvider(string providerId)
        {
            if (!_providers.Any(provider => provider.ProviderId == providerId))
            {
                throw new ArgumentException("The test provider is not registered.", nameof(providerId));
            }

            if (SelectedProviderId == providerId)
            {
                return;
            }

            SelectedProviderId = providerId;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        public GameplayAnalysisCapability GetCapability() =>
            new(false, true, "Synthetic test capability.", SelectedProviderId, "synthetic-model");

        public Task<GameplayAnalysisResult> AnalyzeEvidenceAsync(
            EvidenceRecord evidence,
            IProgress<GameplayAnalysisProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Analysis is not invoked by settings tests.");
    }

    private sealed class NoStartProcessFactory : ILlamaCppServerProcessFactory
    {
        public int StartCount { get; private set; }

        public ILlamaCppServerProcess Start(
            string executablePath,
            IReadOnlyList<string> arguments,
            Action<string> standardOutput,
            Action<string> standardError)
        {
            StartCount++;
            throw new InvalidOperationException("The local vision process must not start in settings tests.");
        }
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(
                new InvalidOperationException("Network access is disabled in settings tests."));
    }

}
