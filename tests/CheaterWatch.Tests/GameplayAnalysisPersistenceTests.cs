using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Persistence;

namespace CheaterWatch.Tests;

public sealed class GameplayAnalysisPersistenceTests
{
    [Fact]
    public async Task RecentAnalysisQueryReturnsOnlyNewestObservations()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var session = new SessionRecord(
                Guid.NewGuid(),
                "Roblox",
                null,
                DateTimeOffset.UtcNow,
                null);
            await new SqliteSessionRepository(database).AddAsync(session);
            var evidence = new EvidenceRecord(
                Guid.NewGuid(),
                "session.mp4",
                @"C:\evidence\session.mp4",
                "Recording",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                null)
            {
                SessionId = session.Id,
                Sha256 = new string('B', 64)
            };
            await new SqliteEvidenceRepository(database).AddAsync(evidence);

            var repository = new SqliteVisualObservationRepository(database);
            var analysisRun = new GameplayAnalysisRun(
                Guid.NewGuid(),
                evidence.Id,
                session.Id,
                evidence.Sha256,
                "local-test",
                "fixture-model",
                GameplayAnalysisStatus.Running,
                DateTimeOffset.UtcNow,
                null,
                null);
            await repository.TryStartAnalysisAsync(analysisRun);

            var observations = Enumerable.Range(0, 5)
                .Select(index => new GameplayObservation(
                    Guid.NewGuid(),
                    analysisRun.Id,
                    evidence.Id,
                    session.Id,
                    evidence.FileName,
                    TimeSpan.FromSeconds(index),
                    evidence.CapturedAtUtc.AddSeconds(index),
                    GameplayObservationCategory.Other,
                    $"Observation {index}",
                    null,
                    analysisRun.ProviderId,
                    analysisRun.ModelId,
                    GameplayAnalysisStatus.Running,
                    ObservationReviewStatus.NeedsReview))
                .ToArray();
            await repository.AddObservationsAsync(observations);

            var recent = await repository.GetRecentAsync(2);

            Assert.Equal(
                observations.TakeLast(2).Reverse().Select(item => item.Id),
                recent.Select(item => item.Id));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => repository.GetRecentAsync(0));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task AnalysisFindingsPersistWithProvenanceAndCannotBeDuplicated()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var session = new SessionRecord(
                Guid.NewGuid(),
                "Roblox",
                null,
                DateTimeOffset.UtcNow,
                null);
            await new SqliteSessionRepository(database).AddAsync(session);
            var evidence = new EvidenceRecord(
                Guid.NewGuid(),
                "session.mp4",
                @"C:\evidence\session.mp4",
                "Automatic game-window recording",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                null)
            {
                SessionId = session.Id,
                Sha256 = new string('A', 64),
                FileSizeBytes = 123
            };
            await new SqliteEvidenceRepository(database).AddAsync(evidence);

            var repository = new SqliteVisualObservationRepository(database);
            var analysisRun = new GameplayAnalysisRun(
                Guid.NewGuid(),
                evidence.Id,
                session.Id,
                evidence.Sha256,
                "local-test",
                "fixture-model",
                GameplayAnalysisStatus.Running,
                DateTimeOffset.UtcNow,
                null,
                null);
            Assert.Equal(analysisRun.Id, await repository.TryStartAnalysisAsync(analysisRun));
            Assert.Null(await repository.TryStartAnalysisAsync(analysisRun with { Id = Guid.NewGuid() }));

            var observation = new GameplayObservation(
                Guid.NewGuid(),
                analysisRun.Id,
                evidence.Id,
                session.Id,
                evidence.FileName,
                TimeSpan.FromSeconds(42),
                evidence.CapturedAtUtc.AddSeconds(42),
                GameplayObservationCategory.CameraMovement,
                "Provider-reported camera movement",
                0.82,
                analysisRun.ProviderId,
                analysisRun.ModelId,
                GameplayAnalysisStatus.Running,
                ObservationReviewStatus.NeedsReview);
            await repository.AddObservationsAsync([observation]);
            await repository.FailAnalysisAsync(
                analysisRun.Id,
                DateTimeOffset.UtcNow,
                "transient provider failure",
                cancelled: false);
            Assert.Equal(
                analysisRun.Id,
                await repository.TryStartAnalysisAsync(analysisRun with { Id = Guid.NewGuid() }));
            await repository.AddObservationsAsync([observation with { Id = Guid.NewGuid() }]);
            await repository.CompleteAnalysisAsync(analysisRun.Id, DateTimeOffset.UtcNow);

            var saved = Assert.Single(await repository.GetAllAsync());
            Assert.Equal(evidence.Id, saved.EvidenceId);
            Assert.Equal(session.Id, saved.SessionId);
            Assert.Equal(evidence.FileName, saved.EvidenceFileName);
            Assert.Equal(TimeSpan.FromSeconds(42), saved.RecordingOffset);
            Assert.Equal(evidence.CapturedAtUtc.AddSeconds(42), saved.ObservedAtUtc);
            Assert.Equal(0.82, saved.ModelConfidence);
            Assert.Equal(analysisRun.ProviderId, saved.ProviderId);
            Assert.Equal(analysisRun.ModelId, saved.ModelId);
            Assert.Equal(GameplayAnalysisStatus.Completed, saved.AnalysisStatus);
            Assert.Equal(ObservationReviewStatus.NeedsReview, saved.ReviewStatus);

            await repository.SetReviewStatusAsync(saved.Id, ObservationReviewStatus.Confirmed);

            var reviewed = Assert.Single(await repository.GetAllAsync());
            Assert.Equal(ObservationReviewStatus.Confirmed, reviewed.ReviewStatus);
            Assert.Null(await repository.TryStartAnalysisAsync(analysisRun with { Id = Guid.NewGuid() }));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task ReviewOutcomesPersistFilterActiveClaimsAndSuppressDismissedReanalysis()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var session = new SessionRecord(
                Guid.NewGuid(),
                "Roblox",
                null,
                DateTimeOffset.UtcNow,
                null);
            await new SqliteSessionRepository(database).AddAsync(session);
            var evidence = new EvidenceRecord(
                Guid.NewGuid(),
                "session.mp4",
                @"C:\evidence\session.mp4",
                "Local recording",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                null)
            {
                SessionId = session.Id,
                Sha256 = new string('C', 64),
                FileSizeBytes = 512
            };
            var evidenceRepository = new SqliteEvidenceRepository(database);
            await evidenceRepository.AddAsync(evidence);

            var repository = new SqliteVisualObservationRepository(database);
            var firstRun = new GameplayAnalysisRun(
                Guid.NewGuid(),
                evidence.Id,
                session.Id,
                evidence.Sha256,
                "local-test",
                "fixture-model",
                GameplayAnalysisStatus.Running,
                DateTimeOffset.UtcNow,
                null,
                null)
            {
                IsAiProvider = true
            };
            await repository.TryStartAnalysisAsync(firstRun);
            var findings = new[]
            {
                CreateObservation(firstRun, evidence, 10, "Unusual aim movement", 0.95),
                CreateObservation(firstRun, evidence, 12, "Separate camera movement", 0.85)
            };
            await repository.AddObservationsAsync(findings);
            await repository.SetReviewStatusAsync(findings[0].Id, ObservationReviewStatus.Dismissed);

            var reopenedRepository = new SqliteVisualObservationRepository(new SqliteDatabase(path));
            var historical = await reopenedRepository.GetAllAsync();
            var dismissed = Assert.Single(historical, item => item.Id == findings[0].Id);
            Assert.Equal(ObservationReviewStatus.Dismissed, dismissed.ReviewStatus);
            Assert.NotNull(dismissed.ReviewStatusChangedAtUtc);
            Assert.Single(await reopenedRepository.GetActiveAsync());
            Assert.Single(await reopenedRepository.GetActiveByEvidenceIdAsync(evidence.Id, 10));
            var recentOutcome = Assert.Single(await reopenedRepository.GetRecentReviewedAiAsync(25));
            Assert.Equal(findings[0].Id, recentOutcome.Id);
            Assert.Single(await evidenceRepository.GetAllAsync());
            var overview = await new SqliteWorkspaceRepository(database).GetOverviewAsync();
            Assert.Equal(2, overview.ObservationCount);
            Assert.Equal(1, overview.ActiveClaimCount);

            var secondRun = firstRun with
            {
                Id = Guid.NewGuid(),
                ProviderId = "local-test-reanalysis",
                ModelId = "fixture-model-v2"
            };
            await reopenedRepository.TryStartAnalysisAsync(secondRun);
            await reopenedRepository.AddObservationsAsync(
            [
                CreateObservation(secondRun, evidence, 10, "Potential aim irregularity", 0.99)
            ]);

            var deterministicRun = firstRun with
            {
                Id = Guid.NewGuid(),
                ProviderId = "local-deterministic",
                ModelId = "pixel-diff",
                IsAiProvider = false
            };
            await reopenedRepository.TryStartAnalysisAsync(deterministicRun);
            await reopenedRepository.AddObservationsAsync(
            [
                CreateObservation(deterministicRun, evidence, 16, "Pixel difference", 0.99)
            ]);

            Assert.Equal(3, (await reopenedRepository.GetAllAsync()).Count);
            var metrics = await reopenedRepository.GetMetricsAsync();
            Assert.Equal(2, metrics.TotalClaims);
            Assert.Equal(1, metrics.UserDismissedClaims);
            Assert.Equal(1, metrics.ClaimsAwaitingReview);
            Assert.Equal(2, metrics.ClaimsWithIntegrityMetadata);
            Assert.Equal(0.9, metrics.AverageReportedConfidence!.Value, 5);
            Assert.Equal(1, metrics.HighConfidenceUnconfirmedClaims);
            Assert.Equal(1, metrics.HighConfidenceAdverseReviews);
            Assert.Equal(0, metrics.DuplicateConclusionGroups);
            Assert.Equal(0, metrics.RepeatedUnsupportedConclusionGroups);
            Assert.Equal(0, metrics.HumanConfirmationShare!.Value);
            Assert.Equal(1, metrics.UserDismissalShare!.Value);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task DismissingDuringReanalysisReviewsAlreadyPersistedMatchingFindings()
    {
        var path = CreateDatabasePath();
        try
        {
            var fixture = await CreateReanalysisFixtureAsync(path);
            var reanalysisFinding = CreateObservation(
                fixture.ReanalysisRun,
                fixture.Evidence,
                10,
                "Potential aim irregularity",
                0.99);
            await fixture.Repository.AddObservationsAsync([reanalysisFinding]);

            await fixture.Repository.SetReviewStatusAsync(
                fixture.OriginalFinding.Id,
                ObservationReviewStatus.Dismissed);
            await fixture.Repository.CompleteAnalysisAsync(
                fixture.ReanalysisRun.Id,
                DateTimeOffset.UtcNow);

            var allFindings = await fixture.Repository.GetAllAsync();
            Assert.Equal(2, allFindings.Count);
            Assert.All(allFindings, finding =>
                Assert.Equal(ObservationReviewStatus.Dismissed, finding.ReviewStatus));
            Assert.All(allFindings, finding => Assert.NotNull(finding.ReviewStatusChangedAtUtc));
            Assert.Single(allFindings.Select(finding => finding.ReviewStatusChangedAtUtc).Distinct());
            Assert.All(allFindings, finding =>
            {
                Assert.Equal(fixture.Evidence.Id, finding.EvidenceId);
                Assert.Equal(fixture.Session.Id, finding.SessionId);
                Assert.Equal(GameplayAnalysisStatus.Completed, finding.AnalysisStatus);
            });
            Assert.Empty(await fixture.Repository.GetActiveAsync());
            Assert.Empty(await fixture.Repository.GetActiveByEvidenceIdAsync(fixture.Evidence.Id, 25));
            Assert.Equal(2, (await fixture.Repository.GetRecentReviewedAiAsync(25)).Count);

            var savedEvidence = Assert.Single(await new SqliteEvidenceRepository(fixture.Database).GetAllAsync());
            Assert.Equal(fixture.Evidence.Id, savedEvidence.Id);
            Assert.Equal(fixture.Evidence.FilePath, savedEvidence.FilePath);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task ConcurrentReviewAndReanalysisInsertLeaveNoMatchingActiveFinding()
    {
        var path = CreateDatabasePath();
        try
        {
            var fixture = await CreateReanalysisFixtureAsync(path);
            var reanalysisFinding = CreateObservation(
                fixture.ReanalysisRun,
                fixture.Evidence,
                10,
                "Concurrent reanalysis finding",
                0.99);
            using var start = new Barrier(2);

            var insertTask = Task.Run(async () =>
            {
                start.SignalAndWait();
                await fixture.Repository.AddObservationsAsync([reanalysisFinding]);
            });
            var reviewTask = Task.Run(async () =>
            {
                start.SignalAndWait();
                await fixture.Repository.SetReviewStatusAsync(
                    fixture.OriginalFinding.Id,
                    ObservationReviewStatus.Dismissed);
            });
            await Task.WhenAll(insertTask, reviewTask);
            await fixture.Repository.CompleteAnalysisAsync(
                fixture.ReanalysisRun.Id,
                DateTimeOffset.UtcNow);

            var allFindings = await fixture.Repository.GetAllAsync();
            Assert.InRange(allFindings.Count, 1, 2);
            Assert.Contains(allFindings, finding => finding.Id == fixture.OriginalFinding.Id);
            Assert.All(allFindings, finding =>
                Assert.Equal(ObservationReviewStatus.Dismissed, finding.ReviewStatus));
            Assert.Empty(await fixture.Repository.GetActiveAsync());
            Assert.All(allFindings, finding =>
            {
                Assert.Equal(fixture.Evidence.Id, finding.EvidenceId);
                Assert.Equal(fixture.Session.Id, finding.SessionId);
                Assert.NotNull(finding.ReviewStatusChangedAtUtc);
            });
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    private static async Task<ReanalysisFixture> CreateReanalysisFixtureAsync(string path)
    {
        var database = new SqliteDatabase(path);
        await database.InitializeAsync();
        var session = new SessionRecord(
            Guid.NewGuid(),
            "Roblox",
            null,
            DateTimeOffset.UtcNow,
            null);
        await new SqliteSessionRepository(database).AddAsync(session);
        var evidence = new EvidenceRecord(
            Guid.NewGuid(),
            "session.mp4",
            @"C:\evidence\session.mp4",
            "Local recording",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null)
        {
            SessionId = session.Id,
            Sha256 = new string('D', 64),
            FileSizeBytes = 512
        };
        await new SqliteEvidenceRepository(database).AddAsync(evidence);

        var repository = new SqliteVisualObservationRepository(database);
        var originalRun = new GameplayAnalysisRun(
            Guid.NewGuid(),
            evidence.Id,
            session.Id,
            evidence.Sha256,
            "local-initial-analysis",
            "fixture-model",
            GameplayAnalysisStatus.Running,
            DateTimeOffset.UtcNow,
            null,
            null)
        {
            IsAiProvider = true
        };
        Assert.Equal(originalRun.Id, await repository.TryStartAnalysisAsync(originalRun));
        var originalFinding = CreateObservation(
            originalRun,
            evidence,
            10,
            "Unusual aim movement",
            0.95);
        await repository.AddObservationsAsync([originalFinding]);
        await repository.CompleteAnalysisAsync(originalRun.Id, DateTimeOffset.UtcNow);

        var reanalysisRun = originalRun with
        {
            Id = Guid.NewGuid(),
            ProviderId = "local-reanalysis",
            ModelId = "fixture-model-v2"
        };
        Assert.Equal(reanalysisRun.Id, await repository.TryStartAnalysisAsync(reanalysisRun));

        return new ReanalysisFixture(database, session, evidence, repository, reanalysisRun, originalFinding);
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

    private sealed record ReanalysisFixture(
        SqliteDatabase Database,
        SessionRecord Session,
        EvidenceRecord Evidence,
        SqliteVisualObservationRepository Repository,
        GameplayAnalysisRun ReanalysisRun,
        GameplayObservation OriginalFinding);

    private static string CreateDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"gameplay-analysis-{Guid.NewGuid():N}.db");

    private static void DeleteDatabase(string path)
    {
        foreach (var file in new[] { path, $"{path}-shm", $"{path}-wal" })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }
}
