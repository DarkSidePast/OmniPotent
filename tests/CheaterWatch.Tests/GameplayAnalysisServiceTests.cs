using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using CheaterWatch.Application;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Media;

namespace CheaterWatch.Tests;

public sealed class GameplayAnalysisServiceTests
{
    [Fact]
    public async Task UnavailableProviderAndExtractorAreReportedWithoutCreatingFindings()
    {
        var extractor = new FakeFrameExtractionService { IsAvailable = false };
        var repository = new InMemoryObservationRepository();
        var service = new GameplayAnalysisService(
            extractor,
            [],
            new FakeSessionRepository(),
            repository,
            new GameplayAnalysisOptions { Enabled = true });

        var capability = service.GetCapability();
        var result = await service.AnalyzeEvidenceAsync(new EvidenceRecord(
            Guid.NewGuid(),
            "recording.mp4",
            "missing.mp4",
            "test",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null));

        Assert.False(capability.IsAvailable);
        Assert.Contains("No analysis provider is registered.", capability.Message);
        Assert.Contains("decoder unavailable", capability.Message);
        Assert.Null(result.Status);
        Assert.Empty(repository.Observations);
        Assert.Null(repository.StartedRun);
    }

    [Fact]
    public async Task AnalysisPreservesFrameTimestampSessionAndProviderProvenance()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var evidence = evidenceFile.CreateEvidence();
        var extractor = new FakeFrameExtractionService();
        var provider = new FakeAnalysisProvider();
        var repository = new InMemoryObservationRepository();
        var service = CreateService(extractor, provider, repository);

        var progress = new List<GameplayAnalysisProgress>();
        var result = await service.AnalyzeEvidenceAsync(evidence, new InlineProgress<GameplayAnalysisProgress>(
            progress.Add));

        var observation = Assert.Single(repository.Observations);
        Assert.Equal(GameplayAnalysisStatus.Completed, result.Status);
        Assert.Equal(GameplayAnalysisStatus.Completed, repository.CompletedStatus);
        Assert.Equal(evidence.Id, observation.EvidenceId);
        Assert.Equal(evidence.SessionId, observation.SessionId);
        Assert.Equal(TimeSpan.FromSeconds(15), observation.RecordingOffset);
        Assert.Equal(evidence.CapturedAtUtc.AddSeconds(15), observation.ObservedAtUtc);
        Assert.Equal("test-provider", observation.ProviderId);
        Assert.Equal("test-model", observation.ModelId);
        Assert.Equal(0.7, observation.ModelConfidence);
        Assert.Equal(ObservationReviewStatus.NeedsReview, observation.ReviewStatus);
        Assert.Single(progress);
    }

    [Fact]
    public async Task ForwardsProviderBatchProgressAlongsideExtractedFrameProgress()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var evidence = evidenceFile.CreateEvidence();
        var provider = new FakeAnalysisProvider { ReportBatchProgress = true };
        var service = CreateService(
            new FakeFrameExtractionService(),
            provider,
            new InMemoryObservationRepository());
        var progress = new List<GameplayAnalysisProgress>();

        await service.AnalyzeEvidenceAsync(
            evidence,
            new InlineProgress<GameplayAnalysisProgress>(progress.Add));

        Assert.Contains(progress, item =>
            item.CompletedVisionBatches == 1 &&
            item.TotalVisionBatches == 2 &&
            item.FramesProcessed == 1 &&
            item.LastRecordingOffset == TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task FinalizedProviderProposalsArePersistedAtTheirRecordingOffset()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var evidence = evidenceFile.CreateEvidence();
        var provider = new FakeAnalysisProvider
        {
            Proposals = [],
            FinalProposals =
            [
                new GameplayObservationProposal(
                    GameplayObservationCategory.Other,
                    "Finalized visual event",
                    null,
                    TimeSpan.FromSeconds(7))
            ]
        };
        var repository = new InMemoryObservationRepository();
        var service = CreateService(new FakeFrameExtractionService(), provider, repository);

        var result = await service.AnalyzeEvidenceAsync(evidence);

        var observation = Assert.Single(repository.Observations);
        Assert.Equal(1, result.ObservationCount);
        Assert.Equal(TimeSpan.FromSeconds(7), observation.RecordingOffset);
        Assert.Equal(evidence.CapturedAtUtc.AddSeconds(7), observation.ObservedAtUtc);
        Assert.Equal(evidence.Id, observation.EvidenceId);
        Assert.Equal(evidence.SessionId, observation.SessionId);
    }

    [Fact]
    public async Task ExistingAnalysisIsNotSubmittedTwice()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var extractor = new FakeFrameExtractionService();
        var provider = new FakeAnalysisProvider();
        var repository = new InMemoryObservationRepository { AllowStart = false };
        var service = CreateService(extractor, provider, repository);

        var result = await service.AnalyzeEvidenceAsync(evidenceFile.CreateEvidence());

        Assert.Null(result.Status);
        Assert.Equal(0, provider.CallCount);
        Assert.Empty(repository.Observations);
    }

    [Fact]
    public async Task UnsupportedGameSessionIsRejectedBeforeFrameExtraction()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var extractor = new FakeFrameExtractionService();
        var provider = new FakeAnalysisProvider();
        var repository = new InMemoryObservationRepository();
        var service = CreateService(
            extractor,
            provider,
            repository,
            new FakeSessionRepository("Unsupported"));

        var result = await service.AnalyzeEvidenceAsync(evidenceFile.CreateEvidence());

        Assert.Null(result.Status);
        Assert.Contains("only for evidence linked to a Roblox or Rainbow Six Siege session", result.Message);
        Assert.Equal(0, provider.CallCount);
        Assert.Null(repository.StartedRun);
    }

    [Fact]
    public async Task RetryUsesTheExistingPersistedRunId()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var existingRunId = Guid.NewGuid();
        var repository = new InMemoryObservationRepository { ReturnedRunId = existingRunId };
        var service = CreateService(new FakeFrameExtractionService(), new FakeAnalysisProvider(), repository);

        var result = await service.AnalyzeEvidenceAsync(evidenceFile.CreateEvidence());

        Assert.Equal(existingRunId, result.AnalysisRunId);
        Assert.All(repository.Observations, observation => Assert.Equal(existingRunId, observation.AnalysisRunId));
        Assert.Equal(existingRunId, repository.CompletedRunId);
    }

    [Fact]
    public async Task ProviderFailureIsRecordedAndPropagated()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var provider = new FakeAnalysisProvider { Failure = new IOException("provider failed") };
        var repository = new InMemoryObservationRepository();
        var service = CreateService(new FakeFrameExtractionService(), provider, repository);

        await Assert.ThrowsAsync<IOException>(() => service.AnalyzeEvidenceAsync(evidenceFile.CreateEvidence()));

        Assert.Equal(GameplayAnalysisStatus.Failed, repository.FailureStatus);
        Assert.Equal("provider failed", repository.FailureMessage);
    }

    [Fact]
    public async Task MalformedProviderConfidenceFailsTheAnalysis()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var provider = new FakeAnalysisProvider
        {
            Proposals = [new GameplayObservationProposal(
                GameplayObservationCategory.Other,
                "Untrusted response",
                1.1)]
        };
        var repository = new InMemoryObservationRepository();
        var service = CreateService(new FakeFrameExtractionService(), provider, repository);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.AnalyzeEvidenceAsync(evidenceFile.CreateEvidence()));

        Assert.Equal(GameplayAnalysisStatus.Failed, repository.FailureStatus);
        Assert.Empty(repository.Observations);
    }

    [Fact]
    public async Task CancellationMarksTheAnalysisCancelled()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        using var cancellation = new CancellationTokenSource();
        var extractor = new FakeFrameExtractionService { WaitForCancellation = true };
        var repository = new InMemoryObservationRepository();
        var service = CreateService(extractor, new FakeAnalysisProvider(), repository);

        var analysis = service.AnalyzeEvidenceAsync(evidenceFile.CreateEvidence(), cancellationToken: cancellation.Token);
        await extractor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => analysis);
        Assert.Equal(GameplayAnalysisStatus.Cancelled, repository.FailureStatus);
    }

    [Fact]
    public async Task EvidenceHashMismatchPreventsAnalysis()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var evidence = evidenceFile.CreateEvidence();
        await File.AppendAllTextAsync(evidence.FilePath, "modified");
        var repository = new InMemoryObservationRepository();
        var provider = new FakeAnalysisProvider();
        var service = CreateService(new FakeFrameExtractionService(), provider, repository);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.AnalyzeEvidenceAsync(evidence));

        Assert.Null(repository.StartedRun);
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public void MissingFfmpegIsReportedAsAnUnavailableExtractor()
    {
        var extractor = new FfmpegFrameExtractionService(
            Path.Combine(Path.GetTempPath(), $"missing-ffmpeg-{Guid.NewGuid():N}.exe"));

        Assert.False(extractor.IsAvailable);
        Assert.Contains("FFmpeg was not found", extractor.UnavailableReason);
    }

    [Fact]
    public void ProviderCatalogExposesSmolVlm2AndPixelDiffAsDifferentProviderTypes()
    {
        var service = CreateProviderSelectionService(
            new VisionGameplayAnalysisProvider(
                new UnavailableVisionModelClient(),
                new FrameDifferenceEngine(),
                modelId: () => GameplayAnalysisProviderIds.SmolVlm2Model,
                engineIsReady: () => false),
            new DeterministicGameplayAnalysisProvider(new FrameDifferenceEngine()));

        var providers = service.GetProviders();
        var smol = Assert.Single(providers, provider => provider.ProviderId == GameplayAnalysisProviderIds.SmolVlm2);
        var pixel = Assert.Single(providers, provider => provider.ProviderId == GameplayAnalysisProviderIds.PixelDiffV1);

        Assert.Equal(GameplayAnalysisProviderIds.SmolVlm2Model, smol.ModelId);
        Assert.Equal("SmolVLM2 (local vision AI)", smol.DisplayName);
        Assert.True(smol.IsAi);
        Assert.False(smol.IsAvailable);
        Assert.Equal("Pixel Diff V1 (deterministic; not an AI model)", pixel.DisplayName);
        Assert.False(pixel.IsAi);
        Assert.True(pixel.IsAvailable);
    }

    [Fact]
    public async Task SelectedUnavailableSmolVlm2IsNotSilentlyReplacedByPixelDiff()
    {
        using var evidenceFile = new TemporaryEvidenceFile();
        var vision = new VisionGameplayAnalysisProvider(
            new UnavailableVisionModelClient(),
            new FrameDifferenceEngine(),
            modelId: () => GameplayAnalysisProviderIds.SmolVlm2Model,
            engineIsReady: () => false);
        var repository = new InMemoryObservationRepository();
        var service = CreateProviderSelectionService(
            repository,
            vision,
            new DeterministicGameplayAnalysisProvider(new FrameDifferenceEngine()));
        service.SelectProvider(GameplayAnalysisProviderIds.SmolVlm2);

        var capability = service.GetCapability();
        var result = await service.AnalyzeEvidenceAsync(evidenceFile.CreateEvidence());

        Assert.False(capability.IsAvailable);
        Assert.Equal(GameplayAnalysisProviderIds.SmolVlm2, capability.ProviderId);
        Assert.Equal(GameplayAnalysisProviderIds.SmolVlm2Model, capability.ModelId);
        Assert.Contains("SmolVLM2", capability.Message);
        Assert.Null(result.Status);
        Assert.Null(result.AnalysisRunId);
        Assert.Null(repository.StartedRun);
    }

    [Fact]
    public void SelectedReadySmolVlm2IsTheProviderReportedByCapability()
    {
        var service = CreateProviderSelectionService(
            new VisionGameplayAnalysisProvider(
                new AvailableVisionModelClient(),
                new FrameDifferenceEngine(),
                modelId: () => GameplayAnalysisProviderIds.SmolVlm2Model,
                engineIsReady: () => true),
            new DeterministicGameplayAnalysisProvider(new FrameDifferenceEngine()));
        service.SelectProvider(GameplayAnalysisProviderIds.SmolVlm2);

        var capability = service.GetCapability();

        Assert.True(capability.IsAvailable);
        Assert.Equal(GameplayAnalysisProviderIds.SmolVlm2, capability.ProviderId);
        Assert.Equal(GameplayAnalysisProviderIds.SmolVlm2Model, capability.ModelId);
        Assert.Contains("SmolVLM2", capability.Message);
    }

    [Fact]
    public void ProviderSelectionRejectsUnregisteredIdsAndNotifiesChanges()
    {
        var service = CreateProviderSelectionService(
            new VisionGameplayAnalysisProvider(
                new UnavailableVisionModelClient(),
                new FrameDifferenceEngine(),
                engineIsReady: () => false),
            new DeterministicGameplayAnalysisProvider(new FrameDifferenceEngine()));
        var selectionChanged = 0;
        service.SelectionChanged += (_, _) => selectionChanged++;

        Assert.Throws<ArgumentException>(() => service.SelectProvider("missing-provider"));
        service.SelectProvider(GameplayAnalysisProviderIds.SmolVlm2);

        Assert.Equal(GameplayAnalysisProviderIds.SmolVlm2, service.SelectedProviderId);
        Assert.Equal(1, selectionChanged);
    }

    private static GameplayAnalysisService CreateService(
        IFrameExtractionService extractor,
        IGameplayAnalysisProvider provider,
        IVisualObservationRepository repository,
        FakeSessionRepository? sessionRepository = null) =>
        new(
            extractor,
            [provider],
            sessionRepository ?? new FakeSessionRepository(),
            repository,
            new GameplayAnalysisOptions
            {
                Enabled = true,
                SelectedProviderId = provider.ProviderId,
                FrameSampleInterval = TimeSpan.FromSeconds(10)
            });

    private static GameplayAnalysisService CreateProviderSelectionService(
        params IGameplayAnalysisProvider[] providers) =>
        CreateProviderSelectionService(new InMemoryObservationRepository(), providers);

    private static GameplayAnalysisService CreateProviderSelectionService(
        IVisualObservationRepository repository,
        params IGameplayAnalysisProvider[] providers) =>
        new(
            new FakeFrameExtractionService(),
            providers,
            new FakeSessionRepository(),
            repository,
            new GameplayAnalysisOptions
            {
                Enabled = true,
                SelectedProviderId = GameplayAnalysisProviderIds.PixelDiffV1
            });

    private sealed class FakeFrameExtractionService : IFrameExtractionService
    {
        public bool IsAvailable { get; init; } = true;
        public string? UnavailableReason => IsAvailable ? null : "decoder unavailable";
        public bool WaitForCancellation { get; init; }
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<GameplayFrame> ExtractFramesAsync(
            EvidenceRecord evidence,
            TimeSpan sampleInterval,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            if (WaitForCancellation)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                yield break;
            }

            var offset = TimeSpan.FromSeconds(15);
            yield return new GameplayFrame(
                evidence.Id,
                evidence.SessionId,
                offset,
                evidence.CapturedAtUtc + offset,
                640,
                360,
                "image/png",
                new byte[] { 1, 2, 3 });
        }
    }

    private sealed class FakeAnalysisProvider : IGameplayAnalysisProvider
    {
        public string ProviderId => "test-provider";
        public string ModelId => "test-model";
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public Exception? Failure { get; init; }
        public int CallCount { get; private set; }
        public bool ReportBatchProgress { get; init; }
        private IProgress<GameplayAnalysisProgress>? Progress { get; set; }
        public IReadOnlyList<GameplayObservationProposal> FinalProposals { get; init; } = [];
        public IReadOnlyList<GameplayObservationProposal> Proposals { get; init; } =
        [
            new GameplayObservationProposal(
                GameplayObservationCategory.UnusualVisualPattern,
                "Provider-reported visual pattern",
                0.7)
        ];

        public Task<IGameplayAnalysisSession> StartAnalysisAsync(
            GameplayAnalysisContext context,
            CancellationToken cancellationToken = default)
        {
            Progress = context.Progress;
            return Task.FromResult<IGameplayAnalysisSession>(new FakeAnalysisSession(this));
        }

        private Task<IReadOnlyList<GameplayObservationProposal>> AnalyzeFrameAsync(
            GameplayFrame frame,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            if (Failure is not null)
            {
                throw Failure;
            }

            if (ReportBatchProgress)
            {
                Progress?.Report(new GameplayAnalysisProgress(
                    0,
                    frame.RecordingOffset,
                    1,
                    2,
                    1,
                    2));
            }

            return Task.FromResult(Proposals);
        }

        private sealed class FakeAnalysisSession(FakeAnalysisProvider provider) : IGameplayAnalysisSession
        {
            public Task<IReadOnlyList<GameplayObservationProposal>> AnalyzeFrameAsync(
                GameplayFrame frame,
                CancellationToken cancellationToken = default) =>
                provider.AnalyzeFrameAsync(frame, cancellationToken);

            public Task<IReadOnlyList<GameplayObservationProposal>> CompleteAsync(
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(provider.FinalProposals);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class UnavailableVisionModelClient : IVisionModelClient
    {
        public bool IsAvailable => false;
        public string? UnavailableReason => "The managed vision engine is not ready.";

        public Task RefreshAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<VisionModelResponse> AnalyzeFramesAsync(
            VisionModelRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The unavailable vision client must not receive inference requests.");
    }

    private sealed class AvailableVisionModelClient : IVisionModelClient
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;

        public Task RefreshAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<VisionModelResponse> AnalyzeFramesAsync(
            VisionModelRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new VisionModelResponse([]));
    }

    private sealed class FakeSessionRepository(string game = "Roblox") : ISessionRepository
    {
        public Task<IReadOnlyList<SessionRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SessionRecord>>(
            [
                new SessionRecord(
                    Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    game,
                    null,
                    DateTimeOffset.UtcNow,
                    null)
            ]);

        public Task<IReadOnlyList<SessionRecord>> GetOpenAsync(CancellationToken cancellationToken = default) =>
            GetAllAsync(cancellationToken);

        public Task AddAsync(SessionRecord session, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<bool> EndAsync(
            Guid sessionId,
            DateTimeOffset endedAtUtc,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class InMemoryObservationRepository : IVisualObservationRepository
    {
        public bool AllowStart { get; init; } = true;
        public Guid? ReturnedRunId { get; init; }
        public GameplayAnalysisRun? StartedRun { get; private set; }
        public Guid? CompletedRunId { get; private set; }
        public GameplayAnalysisStatus? CompletedStatus { get; private set; }
        public GameplayAnalysisStatus? FailureStatus { get; private set; }
        public string? FailureMessage { get; private set; }
        public List<GameplayObservation> Observations { get; } = [];

        public Task<Guid?> TryStartAnalysisAsync(
            GameplayAnalysisRun analysisRun,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (AllowStart)
            {
                StartedRun = analysisRun;
            }

            return Task.FromResult<Guid?>(AllowStart ? ReturnedRunId ?? analysisRun.Id : null);
        }

        public Task AddObservationsAsync(
            IReadOnlyCollection<GameplayObservation> observations,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Observations.AddRange(observations);
            return Task.CompletedTask;
        }

        public Task CompleteAnalysisAsync(
            Guid analysisRunId,
            DateTimeOffset completedAtUtc,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CompletedStatus = GameplayAnalysisStatus.Completed;
            CompletedRunId = analysisRunId;
            return Task.CompletedTask;
        }

        public Task FailAnalysisAsync(
            Guid analysisRunId,
            DateTimeOffset completedAtUtc,
            string error,
            bool cancelled,
            CancellationToken cancellationToken = default)
        {
            FailureStatus = cancelled ? GameplayAnalysisStatus.Cancelled : GameplayAnalysisStatus.Failed;
            FailureMessage = error;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<GameplayObservation>> GetAllAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GameplayObservation>>(Observations.ToArray());

        public Task SetReviewStatusAsync(
            Guid observationId,
            ObservationReviewStatus reviewStatus,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class TemporaryEvidenceFile : IDisposable
    {
        private readonly byte[] _contents = [1, 2, 3];

        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"gameplay-analysis-{Guid.NewGuid():N}.mp4");

        public TemporaryEvidenceFile() => File.WriteAllBytes(Path, _contents);

        public EvidenceRecord CreateEvidence() =>
            CreateEvidence(Path, _contents);

        public void Dispose()
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }

        private static EvidenceRecord CreateEvidence(string path, byte[] contents)
        {
            var capturedAtUtc = DateTimeOffset.UtcNow;
            return new EvidenceRecord(
                Guid.NewGuid(),
                System.IO.Path.GetFileName(path),
                path,
                "test recording",
                capturedAtUtc,
                capturedAtUtc,
                null)
            {
                SessionId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Sha256 = Convert.ToHexString(SHA256.HashData(contents)),
                FileSizeBytes = contents.Length
            };
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
