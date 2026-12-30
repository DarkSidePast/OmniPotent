using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using CheaterWatch.Application;
using CheaterWatch.App.Services;
using CheaterWatch.App.ViewModels;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Infrastructure.Persistence;
using CheaterWatch.Infrastructure.Media;
using CheaterWatch.Integrations.Roblox;
using CheaterWatch.Integrations.Siege;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WpfApplication = System.Windows.Application;

namespace CheaterWatch.App;

public partial class App : WpfApplication
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ILogger<App>? logger = null;

        try
        {
            var dataDirectory = GetDataDirectory();
            var databasePath = Path.Combine(dataDirectory, "cheaterwatch.db");

            _host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => RegisterServices(services, databasePath))
                .Build();

            logger = _host.Services.GetRequiredService<ILogger<App>>();
            _ = _host.Services.GetRequiredService<RecordingStatus>();
            await _host.Services.GetRequiredService<SqliteDatabase>().InitializeAsync();
            await _host.Services.GetRequiredService<SettingsViewModel>().LoadAsync();
            await _host.StartAsync();

            MainWindow = _host.Services.GetRequiredService<MainWindow>();
            MainWindow.Show();
            var providerSelector = _host.Services.GetRequiredService<IGameplayAnalysisProviderSelector>();
            var selectedProvider = providerSelector.GetProviders()
                .FirstOrDefault(provider => provider.ProviderId == providerSelector.SelectedProviderId);
            if (selectedProvider?.IsAi is true)
            {
                var engine = _host.Services.GetRequiredService<LlamaCppEngineService>();
                if (!await engine.StartAsync())
                {
                    logger.LogError("The local vision engine did not start: {EngineStatus}", engine.Status.Message);
                }
            }

            logger.LogInformation("OmniPotent started with local database at {DatabasePath}", databasePath);
        }
        catch (Exception exception)
        {
            logger?.LogCritical(exception, "OmniPotent failed during startup");
            MessageBox.Show(
                $"OmniPotent could not start.{Environment.NewLine}{Environment.NewLine}{exception.Message}",
                "OmniPotent startup error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            var logger = _host.Services.GetRequiredService<ILogger<App>>();
            try
            {
                await _host.Services.GetRequiredService<SettingsViewModel>().FlushPendingSaveAsync();
                await _host.Services.GetRequiredService<LlamaCppEngineService>().StopAsync();
                await _host.StopAsync(TimeSpan.FromMinutes(2));
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "OmniPotent encountered an error during shutdown");
            }
            finally
            {
                try
                {
                    _host.Dispose();
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "OmniPotent failed to dispose application services");
                }
            }
        }

        base.OnExit(e);
    }

    private static void RegisterServices(IServiceCollection services, string databasePath)
    {
        RegisterPersistenceServices(services, databasePath);
        RegisterApplicationServices(services);
        RegisterMonitoringServices(services);
        RegisterPresentationServices(services);
        services.AddHostedService<GameProcessMonitor>();
    }

    private static void RegisterPersistenceServices(IServiceCollection services, string databasePath)
    {
        services.AddSingleton(new SqliteDatabase(databasePath));
        services.AddSingleton<IEvidenceRepository, SqliteEvidenceRepository>();
        services.AddSingleton<IWorkspaceRepository, SqliteWorkspaceRepository>();
        services.AddSingleton<SqliteAppSettingsStore>();
        services.AddSingleton<IAppSettingsStore>(provider =>
            provider.GetRequiredService<SqliteAppSettingsStore>());
        services.AddSingleton<IAppSettingsValueStore>(provider =>
            provider.GetRequiredService<SqliteAppSettingsStore>());
        services.AddSingleton<SqliteSessionRepository>();
        services.AddSingleton<ISessionRepository>(provider =>
            provider.GetRequiredService<SqliteSessionRepository>());
        services.AddSingleton<ISessionHistoryRepository>(provider =>
            provider.GetRequiredService<SqliteSessionRepository>());
        services.AddSingleton<IVisualObservationRepository, SqliteVisualObservationRepository>();
    }

    private static void RegisterApplicationServices(IServiceCollection services)
    {
        services.AddSingleton<WorkspaceQueries>();
        services.AddSingleton<EvidenceLibraryQueries>();
        services.AddSingleton<SessionHistoryQueries>();
        services.AddSingleton<GameMonitoringOptions>();
        services.AddSingleton<RecordingOptions>();
        services.AddSingleton<GameplayAnalysisOptions>();
        services.AddSingleton(new LlamaCppVisionModelOptions
        {
            ModelName = GameplayAnalysisProviderIds.SmolVlm2Model
        });
        services.AddSingleton<HttpClient>(_ => new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
        services.AddSingleton<LocalChatClient>();
        services.AddSingleton<LlamaCppVisionModelClient>();
        services.AddSingleton<IVisionModelClient>(provider =>
            provider.GetRequiredService<LlamaCppVisionModelClient>());
        services.AddSingleton<ILlamaCppServerProcessFactory, SystemLlamaCppServerProcessFactory>();
        services.AddSingleton<LlamaCppEngineService>(provider =>
        {
            var engine = new LlamaCppEngineService(
                provider.GetRequiredService<IAppSettingsValueStore>(),
                provider.GetRequiredService<ILlamaCppServerProcessFactory>(),
                provider.GetRequiredService<HttpClient>(),
                provider.GetRequiredService<LlamaCppVisionModelClient>(),
                provider.GetRequiredService<LlamaCppVisionModelOptions>());
            var logger = provider.GetRequiredService<ILogger<LlamaCppEngineService>>();
            engine.ServerOutput += (_, output) =>
            {
                if (output.IsStandardError)
                {
                    logger.LogWarning("llama.cpp: {ServerOutput}", output.Message);
                }
                else
                {
                    logger.LogInformation("llama.cpp: {ServerOutput}", output.Message);
                }
            };
            return engine;
        });
        services.AddSingleton<IFrameDifferenceEngine, FrameDifferenceEngine>();
        services.AddSingleton<GameplayFrameSelectorOptions>();
        services.AddSingleton<IGameplayAnalysisProvider>(provider =>
            new VisionGameplayAnalysisProvider(
                provider.GetRequiredService<IVisionModelClient>(),
                provider.GetRequiredService<IFrameDifferenceEngine>(),
                provider.GetRequiredService<GameplayFrameSelectorOptions>(),
                () => Path.GetFileName(
                          provider.GetRequiredService<LlamaCppVisionModelClient>().LoadedModelId) ??
                      GameplayAnalysisProviderIds.SmolVlm2Model,
                () => provider.GetRequiredService<LlamaCppEngineService>().Status.IsReady));
        services.AddSingleton<IGameplayAnalysisProvider, DeterministicGameplayAnalysisProvider>();
        services.AddSingleton<IFrameExtractionService>(_ => new FfmpegFrameExtractionService());
        services.AddSingleton<GameplayAnalysisService>();
        services.AddSingleton<IGameplayAnalysisService>(provider =>
            provider.GetRequiredService<GameplayAnalysisService>());
        services.AddSingleton<IGameplayAnalysisProviderSelector>(provider =>
            provider.GetRequiredService<GameplayAnalysisService>());
        services.AddSingleton<GameSessionTracker>();
        services.AddSingleton<IGameCaptureProvider, ScreenRecorderCaptureProvider>();
        services.AddSingleton<IRecordingCoordinator>(provider =>
            new RecordingCoordinator(
                provider.GetRequiredService<IGameCaptureProvider>(),
                provider.GetRequiredService<IEvidenceRepository>(),
                provider.GetRequiredService<RecordingOptions>(),
                Path.Combine(
                    GetDataDirectory(),
                    "Evidence",
                    "Recordings"),
                provider.GetRequiredService<IGameplayAnalysisService>()));
    }

    private static void RegisterMonitoringServices(IServiceCollection services)
    {
        services.AddSingleton(_ => new GameMonitorStatus(Dispatcher.CurrentDispatcher));
        services.AddSingleton(provider => new RecordingStatus(
            Dispatcher.CurrentDispatcher,
            provider.GetRequiredService<IRecordingCoordinator>(),
            provider.GetRequiredService<ILogger<RecordingStatus>>()));
        services.AddSingleton<IGameProcessClassifier, RobloxProcessClassifier>();
        services.AddSingleton<IGameProcessClassifier, SiegeProcessClassifier>();
    }

    private static void RegisterPresentationServices(IServiceCollection services)
    {
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<EvidenceViewModel>();
        services.AddSingleton<SessionsViewModel>();
        services.AddSingleton<GameMonitorViewModel>();
        services.AddSingleton<GameplayAnalysisViewModel>();
        services.AddSingleton<AiAnalysisViewModel>();
        services.AddSingleton<LocalChatViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();
    }

    private static string GetDataDirectory()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable("OMNIPOTENT_DATA_DIR");
        return string.IsNullOrWhiteSpace(overrideDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CheaterWatch")
            : Path.GetFullPath(overrideDirectory);
    }
}

