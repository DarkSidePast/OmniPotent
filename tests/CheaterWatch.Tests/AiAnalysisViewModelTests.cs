using CheaterWatch.App.ViewModels;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CheaterWatch.Tests;

public sealed class AiAnalysisViewModelTests
{
    [Fact]
    public async Task LoadUsesPersistedAiOutcomesAndRefreshesWithoutDuplicatingHistory()
    {
        using var temporary = new TemporaryTestDatabase();
        var database = new SqliteDatabase(temporary.DatabasePath);
        await database.InitializeAsync();

        var capturedAtUtc = DateTimeOffset.UtcNow;
        var session = new SessionRecord(Guid.NewGuid(), "Test game", null, capturedAtUtc, null);
        await new SqliteSessionRepository(database).AddAsync(session);
        var evidence = new EvidenceRecord(
            Guid.NewGuid(),
            "synthetic-session.mp4",
            temporary.GetPath("synthetic-session.mp4"),
            "Synthetic test evidence",
            capturedAtUtc,
            capturedAtUtc,
            "Synthetic evidence for AI analysis view-model tests")
        {
            SessionId = session.Id,
            Sha256 = new string('A', 64),
            FileSizeBytes = 512
        };
        await new SqliteEvidenceRepository(database).AddAsync(evidence);

        var repository = new SqliteVisualObservationRepository(database);
        var aiRun = await AddRunAsync(repository, evidence, session, "test-ai", "fixture-ai", isAi: true);
        var reviewCases = new[]
        {
            (ObservationReviewStatus.Confirmed, 0.1, "Confirmed synthetic finding"),
            (ObservationReviewStatus.Dismissed, 0.95, "Dismissed synthetic finding"),
            (ObservationReviewStatus.InsufficientEvidence, 0.5, "Insufficient synthetic finding"),
            (ObservationReviewStatus.Contradicted, 0.7, "Contradicted synthetic finding"),
            (ObservationReviewStatus.NeedsReview, 0.9, "Pending synthetic finding")
        };
        var findings = reviewCases
            .Select((item, index) => CreateObservation(
                aiRun,
                evidence,
                index,
                item.Item3,
                item.Item2))
            .ToArray();
        await repository.AddObservationsAsync(findings);
        for (var index = 0; index < findings.Length; index++)
        {
            if (reviewCases[index].Item1 != ObservationReviewStatus.NeedsReview)
            {
                await repository.SetReviewStatusAsync(findings[index].Id, reviewCases[index].Item1);
            }
        }

        await repository.CompleteAnalysisAsync(aiRun.Id, DateTimeOffset.UtcNow);

        var deterministicRun = await AddRunAsync(
            repository,
            evidence,
            session,
            "test-deterministic",
            "fixture-diff",
            isAi: false);
        await repository.AddObservationsAsync(
        [
            CreateObservation(deterministicRun, evidence, 10, "Deterministic high-confidence finding", 0.99)
        ]);
        await repository.CompleteAnalysisAsync(deterministicRun.Id, DateTimeOffset.UtcNow);

        var reopenedRepository = new SqliteVisualObservationRepository(new SqliteDatabase(temporary.DatabasePath));
        var viewModel = CreateViewModel(reopenedRepository);
        await viewModel.LoadAsync();

        Assert.True(viewModel.HasLoaded);
        Assert.False(viewModel.HasError);
        Assert.False(viewModel.IsLoading);
        Assert.True(viewModel.HasClaims);
        Assert.Equal(5L, viewModel.Metrics.TotalClaims);
        Assert.Equal(1L, viewModel.Metrics.EvidenceSupportedClaims);
        Assert.Equal(1L, viewModel.Metrics.UserDismissedClaims);
        Assert.Equal(1L, viewModel.Metrics.ClaimsLackingSufficientEvidence);
        Assert.Equal(1L, viewModel.Metrics.ContradictedClaims);
        Assert.Equal(1L, viewModel.Metrics.ClaimsAwaitingReview);
        Assert.Equal(5L, viewModel.Metrics.ClaimsWithIntegrityMetadata);
        Assert.Equal(0.63, viewModel.Metrics.AverageReportedConfidence!.Value, 5);
        Assert.Equal(2L, viewModel.Metrics.HighConfidenceUnconfirmedClaims);
        Assert.Equal(1L, viewModel.Metrics.HighConfidenceAdverseReviews);
        Assert.Equal(0L, viewModel.Metrics.DuplicateConclusionGroups);
        Assert.Equal(0L, viewModel.Metrics.RepeatedUnsupportedConclusionGroups);
        Assert.Contains("not evidence strength", viewModel.AverageConfidenceText);
        Assert.Contains("not model accuracy", viewModel.HumanConfirmationText);
        Assert.Contains("dismissal alone does not prove a false positive", viewModel.UserDismissalText);
        Assert.Equal(4, viewModel.RecentOutcomes.Count);
        Assert.Contains(
            viewModel.RecentOutcomes,
            observation => observation.ReviewStatus == ObservationReviewStatus.Dismissed);
        Assert.Contains(
            viewModel.RecentOutcomes,
            observation => observation.ReviewStatus == ObservationReviewStatus.InsufficientEvidence);
        Assert.Contains(
            viewModel.RecentOutcomes,
            observation => observation.ReviewStatus == ObservationReviewStatus.Contradicted);
        Assert.Contains(
            viewModel.RecentOutcomes,
            observation => observation.ReviewStatus == ObservationReviewStatus.Confirmed);
        Assert.All(viewModel.RecentOutcomes, observation => Assert.True(observation.IsAiProvider));
        Assert.All(viewModel.RecentOutcomes, observation => Assert.NotNull(observation.ReviewStatusChangedAtUtc));

        var pendingFinding = Assert.Single(findings, finding =>
            finding.Description == "Pending synthetic finding");
        await reopenedRepository.SetReviewStatusAsync(
            pendingFinding.Id,
            ObservationReviewStatus.Confirmed);
        await viewModel.LoadAsync();

        Assert.Equal(2L, viewModel.Metrics.EvidenceSupportedClaims);
        Assert.Equal(0L, viewModel.Metrics.ClaimsAwaitingReview);
        Assert.Equal(5, viewModel.RecentOutcomes.Count);
        Assert.Equal(
            viewModel.RecentOutcomes.Count,
            viewModel.RecentOutcomes.Select(observation => observation.Id).Distinct().Count());
    }

    [Fact]
    public async Task EmptyDatabaseShowsNoClaimsOrFabricatedPercentages()
    {
        using var temporary = new TemporaryTestDatabase();
        var database = new SqliteDatabase(temporary.DatabasePath);
        await database.InitializeAsync();

        var viewModel = CreateViewModel(new SqliteVisualObservationRepository(database));
        await viewModel.LoadAsync();

        Assert.True(viewModel.HasLoaded);
        Assert.False(viewModel.HasClaims);
        Assert.False(viewModel.HasRecentOutcomes);
        Assert.Equal(0L, viewModel.Metrics.TotalClaims);
        Assert.Null(viewModel.Metrics.AverageReportedConfidence);
        Assert.Contains("No model confidence values", viewModel.AverageConfidenceText);
        Assert.Contains("Reliability unavailable", viewModel.HumanConfirmationText);
        Assert.Contains("No reviewed outcomes", viewModel.UserDismissalText);
        Assert.DoesNotContain("%", viewModel.HumanConfirmationText);
        Assert.DoesNotContain("%", viewModel.UserDismissalText);
    }

    [Fact]
    public async Task QueryFailureSetsErrorAndAllowsLaterSuccessfulLoad()
    {
        var repository = new FakeVisualObservationRepository
        {
            MetricsQuery = _ => Task.FromException<GameplayAnalysisMetrics>(
                new InvalidOperationException("Synthetic query failure")),
            RecentQuery = _ => Task.FromResult<IReadOnlyList<GameplayObservation>>([])
        };
        var viewModel = CreateViewModel(repository);

        await viewModel.LoadAsync();

        Assert.True(viewModel.HasError);
        Assert.False(viewModel.HasLoaded);
        Assert.False(viewModel.IsLoading);
        Assert.Equal(
            "AI analysis metrics could not be loaded from the local database.",
            viewModel.ErrorMessage);

        repository.MetricsQuery = _ => Task.FromResult(EmptyMetrics);
        repository.RecentQuery = _ => Task.FromResult<IReadOnlyList<GameplayObservation>>([]);
        await viewModel.LoadAsync();

        Assert.False(viewModel.HasError);
        Assert.True(viewModel.HasLoaded);
        Assert.False(viewModel.IsLoading);
    }

    [Fact]
    public async Task ConcurrentLoadsDoNotDuplicateQueriesAndRefreshReplacesHistory()
    {
        var metricsGate = new TaskCompletionSource<GameplayAnalysisMetrics>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outcomesGate = new TaskCompletionSource<IReadOnlyList<GameplayObservation>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = new FakeVisualObservationRepository
        {
            MetricsQuery = _ => metricsGate.Task,
            RecentQuery = _ => outcomesGate.Task
        };
        var viewModel = CreateViewModel(repository);
        var firstLoad = viewModel.LoadAsync();

        Assert.True(viewModel.IsLoading);
        await viewModel.LoadAsync();
        Assert.Equal(1, repository.MetricsQueryCount);
        Assert.Equal(1, repository.RecentQueryCount);

        metricsGate.SetResult(EmptyMetrics with { TotalClaims = 1 });
        outcomesGate.SetResult([CreateReviewedObservation("First outcome")]);
        await firstLoad;
        Assert.False(viewModel.IsLoading);
        Assert.Single(viewModel.RecentOutcomes);

        repository.MetricsQuery = _ => Task.FromResult(EmptyMetrics with { TotalClaims = 2 });
        repository.RecentQuery = _ => Task.FromResult<IReadOnlyList<GameplayObservation>>(
        [
            CreateReviewedObservation("First outcome"),
            CreateReviewedObservation("Second outcome")
        ]);
        await viewModel.LoadAsync();

        Assert.Equal(2L, viewModel.Metrics.TotalClaims);
        Assert.Equal(2, viewModel.RecentOutcomes.Count);
        Assert.Equal(
            viewModel.RecentOutcomes.Count,
            viewModel.RecentOutcomes.Select(observation => observation.Id).Distinct().Count());
        Assert.Equal(2, repository.MetricsQueryCount);
        Assert.Equal(2, repository.RecentQueryCount);
    }

    private static AiAnalysisViewModel CreateViewModel(IVisualObservationRepository repository) =>
        new(repository, new TestApplicationLifetime(), NullLogger<AiAnalysisViewModel>.Instance);

    private static async Task<GameplayAnalysisRun> AddRunAsync(
        SqliteVisualObservationRepository repository,
        EvidenceRecord evidence,
        SessionRecord session,
        string providerId,
        string modelId,
        bool isAi)
    {
        var run = new GameplayAnalysisRun(
            Guid.NewGuid(),
            evidence.Id,
            session.Id,
            evidence.Sha256!,
            providerId,
            modelId,
            GameplayAnalysisStatus.Running,
            DateTimeOffset.UtcNow,
            null,
            null)
        {
            IsAiProvider = isAi
        };
        await repository.TryStartAnalysisAsync(run);
        return run;
    }

    private static GameplayObservation CreateObservation(
        GameplayAnalysisRun run,
        EvidenceRecord evidence,
        int offsetSeconds,
        string description,
        double confidence) =>
        new(
            Guid.NewGuid(),
            run.Id,
            evidence.Id,
            run.SessionId,
            evidence.FileName,
            TimeSpan.FromSeconds(offsetSeconds),
            evidence.CapturedAtUtc.AddSeconds(offsetSeconds),
            GameplayObservationCategory.PotentialTrackingBehavior,
            description,
            confidence,
            run.ProviderId,
            run.ModelId,
            GameplayAnalysisStatus.Running,
            ObservationReviewStatus.NeedsReview)
        {
            IsAiProvider = run.IsAiProvider
        };

    private static GameplayObservation CreateReviewedObservation(string description) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            null,
            "synthetic.mp4",
            TimeSpan.Zero,
            DateTimeOffset.UtcNow,
            GameplayObservationCategory.Other,
            description,
            0.5,
            "synthetic-ai",
            "synthetic-model",
            GameplayAnalysisStatus.Completed,
            ObservationReviewStatus.Dismissed)
        {
            IsAiProvider = true,
            ReviewStatusChangedAtUtc = DateTimeOffset.UtcNow
        };

    private static GameplayAnalysisMetrics EmptyMetrics =>
        new(0, 0, 0, 0, 0, 0, 0, null, 0, 0, 0, 0);

    private sealed class TestApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    private sealed class FakeVisualObservationRepository : IVisualObservationRepository
    {
        public Func<CancellationToken, Task<GameplayAnalysisMetrics>> MetricsQuery { get; set; } =
            _ => Task.FromResult(EmptyMetrics);

        public Func<CancellationToken, Task<IReadOnlyList<GameplayObservation>>> RecentQuery { get; set; } =
            _ => Task.FromResult<IReadOnlyList<GameplayObservation>>([]);

        public int MetricsQueryCount { get; private set; }
        public int RecentQueryCount { get; private set; }

        public Task<Guid?> TryStartAnalysisAsync(
            GameplayAnalysisRun analysisRun,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task AddObservationsAsync(
            IReadOnlyCollection<GameplayObservation> observations,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CompleteAnalysisAsync(
            Guid analysisRunId,
            DateTimeOffset completedAtUtc,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task FailAnalysisAsync(
            Guid analysisRunId,
            DateTimeOffset completedAtUtc,
            string error,
            bool cancelled,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<GameplayObservation>> GetAllAsync(
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<GameplayAnalysisMetrics> GetMetricsAsync(CancellationToken cancellationToken = default)
        {
            MetricsQueryCount++;
            return MetricsQuery(cancellationToken);
        }

        public Task<IReadOnlyList<GameplayObservation>> GetRecentReviewedAiAsync(
            int limit,
            CancellationToken cancellationToken = default)
        {
            RecentQueryCount++;
            return RecentQuery(cancellationToken);
        }

        public Task SetReviewStatusAsync(
            Guid observationId,
            ObservationReviewStatus reviewStatus,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
