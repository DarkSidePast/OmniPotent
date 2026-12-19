using System.Security.Cryptography;
using CheaterWatch.Application;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Tests;

public sealed class RecordingCoordinatorTests
{
    [Fact]
    public async Task ReconcileStartsOnceAndFinalizesHashedEvidenceForTheSession()
    {
        using var directory = new TemporaryDirectory();
        var provider = new FakeCaptureProvider();
        var repository = new InMemoryEvidenceRepository();
        var coordinator = new RecordingCoordinator(provider, repository, new RecordingOptions(), directory.Path);
        var session = CreateSession(SupportedGame.Roblox);
        var sessions = new Dictionary<SupportedGame, SessionRecord> { [SupportedGame.Roblox] = session };
        var processes = new[] { CreateProcess(SupportedGame.Roblox) };

        await coordinator.ReconcileAsync(processes, sessions);
        await coordinator.ReconcileAsync(processes, sessions);
        await coordinator.ReconcileAsync([], new Dictionary<SupportedGame, SessionRecord>());

        var evidence = Assert.Single(repository.Records);
        Assert.Equal(session.Id, evidence.SessionId);
        Assert.Equal("Automatic game-window recording", evidence.Source);
        Assert.Equal(EncodingHash(FakeCaptureProvider.VideoBytes), evidence.Sha256);
        Assert.Equal(FakeCaptureProvider.VideoBytes.Length, evidence.FileSizeBytes);
        Assert.True(File.Exists(evidence.FilePath));
        Assert.Equal(1, provider.StartCount);
        Assert.Equal(1, provider.StopCount);
    }

    [Fact]
    public async Task DisabledRecordingDoesNotStartCaptureAndManualStopDoesNotRestartIt()
    {
        using var directory = new TemporaryDirectory();
        var provider = new FakeCaptureProvider();
        var repository = new InMemoryEvidenceRepository();
        var options = new RecordingOptions { RobloxEnabled = false };
        var coordinator = new RecordingCoordinator(provider, repository, options, directory.Path);
        var session = CreateSession(SupportedGame.Roblox);
        var sessions = new Dictionary<SupportedGame, SessionRecord> { [SupportedGame.Roblox] = session };
        var processes = new[] { CreateProcess(SupportedGame.Roblox) };

        await coordinator.ReconcileAsync(processes, sessions);
        Assert.Equal(0, provider.StartCount);

        options.RobloxEnabled = true;
        await coordinator.ReconcileAsync(processes, sessions);
        await coordinator.StopAsync();
        await coordinator.ReconcileAsync(processes, sessions);

        Assert.Equal(1, provider.StartCount);
        Assert.Equal(1, provider.StopCount);
    }

    [Fact]
    public async Task SupportedGamesCanRecordIndependentlyAndShutdownFinalizesBoth()
    {
        using var directory = new TemporaryDirectory();
        var provider = new FakeCaptureProvider();
        var repository = new InMemoryEvidenceRepository();
        var coordinator = new RecordingCoordinator(provider, repository, new RecordingOptions(), directory.Path);
        var roblox = CreateSession(SupportedGame.Roblox);
        var siege = CreateSession(SupportedGame.RainbowSixSiege);
        var sessions = new Dictionary<SupportedGame, SessionRecord>
        {
            [SupportedGame.Roblox] = roblox,
            [SupportedGame.RainbowSixSiege] = siege
        };
        var processes = new[]
        {
            CreateProcess(SupportedGame.Roblox),
            CreateProcess(SupportedGame.RainbowSixSiege)
        };

        await coordinator.ReconcileAsync(processes, sessions);
        await coordinator.StopAsync();

        Assert.Equal(2, provider.StartCount);
        Assert.Equal(2, provider.StopCount);
        Assert.Equal(
            new Guid?[] { roblox.Id, siege.Id }.Order(),
            repository.Records.Select(record => record.SessionId).Order());
    }

    [Fact]
    public async Task OptedInAutomaticAnalysisRunsAfterLocalRecordingIsSaved()
    {
        using var directory = new TemporaryDirectory();
        var repository = new InMemoryEvidenceRepository();
        var analysisService = new FakeGameplayAnalysisService();
        var coordinator = new RecordingCoordinator(
            new FakeCaptureProvider(),
            repository,
            new RecordingOptions { AutoAnalyzeCompletedRecordings = true },
            directory.Path,
            analysisService);
        var session = CreateSession(SupportedGame.Roblox);
        var snapshots = new List<RecordingSnapshot>();
        coordinator.StateChanged += snapshots.Add;

        await coordinator.ReconcileAsync(
            [CreateProcess(SupportedGame.Roblox)],
            new Dictionary<SupportedGame, SessionRecord> { [SupportedGame.Roblox] = session });
        await coordinator.StopAsync();

        var savedEvidence = Assert.Single(repository.Records);
        Assert.Equal(savedEvidence.Id, Assert.Single(analysisService.AnalyzedEvidence).Id);
        Assert.True(File.Exists(savedEvidence.FilePath));
        Assert.Equal(RecordingState.Stopped, snapshots[^1].State);
        Assert.Null(snapshots[^1].Error);
    }

    [Fact]
    public async Task AutomaticAnalysisFailureKeepsTheFinalizedRecordingAndEvidence()
    {
        using var directory = new TemporaryDirectory();
        var repository = new InMemoryEvidenceRepository();
        var coordinator = new RecordingCoordinator(
            new FakeCaptureProvider(),
            repository,
            new RecordingOptions { AutoAnalyzeCompletedRecordings = true },
            directory.Path,
            new FakeGameplayAnalysisService(new InvalidOperationException("local engine unavailable")));
        var session = CreateSession(SupportedGame.Roblox);
        var snapshots = new List<RecordingSnapshot>();
        coordinator.StateChanged += snapshots.Add;

        await coordinator.ReconcileAsync(
            [CreateProcess(SupportedGame.Roblox)],
            new Dictionary<SupportedGame, SessionRecord> { [SupportedGame.Roblox] = session });
        await coordinator.StopAsync();

        var evidence = Assert.Single(repository.Records);
        Assert.True(File.Exists(evidence.FilePath));
        Assert.Equal(RecordingState.Stopped, snapshots[^1].State);
        Assert.Contains("auto-analysis failed", snapshots[^1].Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CaptureStartAndFinalizationFailuresAreReportedWithoutEvidence()
    {
        using var directory = new TemporaryDirectory();
        var session = CreateSession(SupportedGame.Roblox);
        var sessions = new Dictionary<SupportedGame, SessionRecord> { [SupportedGame.Roblox] = session };
        var process = new[] { CreateProcess(SupportedGame.Roblox) };
        var startFailureProvider = new FakeCaptureProvider { FailStart = true };
        var startFailure = new RecordingCoordinator(
            startFailureProvider,
            new InMemoryEvidenceRepository(),
            new RecordingOptions(),
            directory.Path);
        var states = new List<RecordingSnapshot>();
        startFailure.StateChanged += snapshot => states.Add(snapshot);

        await startFailure.ReconcileAsync(process, sessions);
        await startFailure.ReconcileAsync(process, sessions);
        Assert.Equal(1, startFailureProvider.StartCount);
        Assert.Equal(RecordingState.Failed, states[^1].State);

        var failedFinalizationProvider = new FakeCaptureProvider { FailFinalize = true };
        var failedFinalizationRepository = new InMemoryEvidenceRepository();
        var failedFinalization = new RecordingCoordinator(
            failedFinalizationProvider,
            failedFinalizationRepository,
            new RecordingOptions(),
            directory.Path);
        states.Clear();
        failedFinalization.StateChanged += snapshot => states.Add(snapshot);

        await failedFinalization.ReconcileAsync(process, sessions);
        await failedFinalization.ReconcileAsync([], new Dictionary<SupportedGame, SessionRecord>());

        Assert.Equal(RecordingState.Failed, states[^1].State);
        Assert.Empty(failedFinalizationRepository.Records);
        Assert.Empty(Directory.GetFiles(directory.Path));

        var invalidVideoProvider = new FakeCaptureProvider { InvalidVideo = true };
        var invalidVideoRepository = new InMemoryEvidenceRepository();
        var invalidVideoCoordinator = new RecordingCoordinator(
            invalidVideoProvider,
            invalidVideoRepository,
            new RecordingOptions(),
            directory.Path);
        states.Clear();
        invalidVideoCoordinator.StateChanged += snapshot => states.Add(snapshot);
        await invalidVideoCoordinator.ReconcileAsync(process, sessions);
        await invalidVideoCoordinator.ReconcileAsync([], new Dictionary<SupportedGame, SessionRecord>());

        Assert.Equal(RecordingState.Failed, states[^1].State);
        Assert.Empty(invalidVideoRepository.Records);
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    private static SessionRecord CreateSession(SupportedGame game) => new(
        Guid.NewGuid(),
        game == SupportedGame.Roblox ? "Roblox" : "Rainbow Six Siege",
        null,
        DateTimeOffset.UtcNow,
        null);

    private static GameProcessInfo CreateProcess(SupportedGame game) =>
        new(game, 100, DateTimeOffset.UtcNow) { MainWindowHandle = new IntPtr(123) };

    private static string EncodingHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private sealed class InMemoryEvidenceRepository : IEvidenceRepository
    {
        public List<EvidenceRecord> Records { get; } = [];

        public Task<IReadOnlyList<EvidenceRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EvidenceRecord>>(Records.ToArray());

        public Task AddAsync(EvidenceRecord evidence, CancellationToken cancellationToken = default)
        {
            Records.Add(evidence);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCaptureProvider : IGameCaptureProvider
    {
        public static byte[] VideoBytes { get; } =
        [
            0, 0, 0, 16, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 2, 0,
            0, 0, 0, 8, 109, 111, 111, 118,
            0, 0, 0, 12, 109, 100, 97, 116, 1, 2, 3, 4
        ];
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public bool FailStart { get; init; }
        public bool FailFinalize { get; init; }
        public bool InvalidVideo { get; init; }

        public Task<IGameCaptureSession> StartAsync(
            IntPtr windowHandle,
            string outputPath,
            CancellationToken cancellationToken = default)
        {
            StartCount++;
            if (FailStart)
            {
                throw new IOException("Capture initialization failed.");
            }

            return Task.FromResult<IGameCaptureSession>(new FakeCaptureSession(
                outputPath,
                () => StopCount++,
                FailFinalize,
                InvalidVideo));
        }
    }

    private sealed class FakeGameplayAnalysisService(Exception? failure = null) : IGameplayAnalysisService
    {
        public List<EvidenceRecord> AnalyzedEvidence { get; } = [];

        public GameplayAnalysisCapability GetCapability() =>
            new(true, true, "Ready", "local-test", "fixture-model");

        public Task<GameplayAnalysisResult> AnalyzeEvidenceAsync(
            EvidenceRecord evidence,
            IProgress<GameplayAnalysisProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            AnalyzedEvidence.Add(evidence);
            if (failure is not null)
            {
                throw failure;
            }

            return Task.FromResult(new GameplayAnalysisResult(
                GameplayAnalysisStatus.Completed,
                "Analysis complete",
                Guid.NewGuid(),
                1));
        }
    }

    private sealed class FakeCaptureSession(
        string outputPath,
        Action stopped,
        bool failFinalize,
        bool invalidVideo) : IGameCaptureSession
    {
        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            stopped();
            if (failFinalize)
            {
                throw new IOException("Capture finalization failed.");
            }

            return File.WriteAllBytesAsync(
                outputPath,
                invalidVideo ? [1, 2, 3] : FakeCaptureProvider.VideoBytes,
                cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "CheaterWatch-Tests",
            Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
