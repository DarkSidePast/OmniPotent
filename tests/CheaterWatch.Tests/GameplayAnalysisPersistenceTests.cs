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
