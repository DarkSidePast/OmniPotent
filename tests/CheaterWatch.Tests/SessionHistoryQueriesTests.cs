using CheaterWatch.Application;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Persistence;

namespace CheaterWatch.Tests;

public sealed class SessionHistoryQueriesTests
{
    [Fact]
    public async Task HistoryQueriesFilterAndPageInSqlAndDetailsPreserveLinkedTimeline()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var sessions = new SqliteSessionRepository(database);
            var evidenceRepository = new SqliteEvidenceRepository(database);
            var observationRepository = new SqliteVisualObservationRepository(database);
            var startedAt = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
            var recordedSession = new SessionRecord(
                Guid.NewGuid(),
                "Roblox",
                "RIVALS-100%",
                startedAt,
                startedAt.AddHours(1))
            {
                DetectionSource = SessionDetectionSources.WindowsProcessMonitoring
            };
            var activeSession = new SessionRecord(
                Guid.NewGuid(),
                "Roblox",
                null,
                startedAt.AddHours(2),
                null);
            var otherGameSession = new SessionRecord(
                Guid.NewGuid(),
                "Rainbow Six Siege",
                null,
                startedAt.AddHours(-1),
                startedAt.AddMinutes(-30))
            {
                DetectionSource = SessionDetectionSources.WindowsProcessMonitoring
            };
            await sessions.AddAsync(recordedSession);
            await sessions.AddAsync(activeSession);
            await sessions.AddAsync(otherGameSession);

            var evidence = new EvidenceRecord(
                Guid.NewGuid(),
                "rivals-match.mp4",
                @"C:\evidence\rivals-match.mp4",
                EvidenceSources.AutomaticGameWindowRecording,
                startedAt.AddMinutes(15),
                startedAt.AddDays(1),
                "Finalized RIVALS recording")
            {
                SessionId = recordedSession.Id,
                Sha256 = new string('A', 64)
            };
            await evidenceRepository.AddAsync(evidence);

            var run = new GameplayAnalysisRun(
                Guid.NewGuid(),
                evidence.Id,
                recordedSession.Id,
                evidence.Sha256!,
                "local-test",
                "fixture-model",
                GameplayAnalysisStatus.Running,
                startedAt.AddDays(2),
                null,
                null);
            await observationRepository.TryStartAnalysisAsync(run);
            var observation = new GameplayObservation(
                Guid.NewGuid(),
                run.Id,
                evidence.Id,
                recordedSession.Id,
                evidence.FileName,
                TimeSpan.FromSeconds(18),
                startedAt.AddMinutes(18),
                GameplayObservationCategory.Other,
                "A visible event persisted for review",
                null,
                run.ProviderId,
                run.ModelId,
                GameplayAnalysisStatus.Running,
                ObservationReviewStatus.NeedsReview);
            await observationRepository.AddObservationsAsync([observation]);

            var queries = new SessionHistoryQueries(sessions, evidenceRepository, observationRepository);
            var firstPage = await queries.GetPageAsync(
                new SessionHistoryQuery(null, null, SessionHistoryStatusFilter.All, 2, 0));
            var secondPage = await queries.GetPageAsync(
                new SessionHistoryQuery(null, null, SessionHistoryStatusFilter.All, 2, 2));
            var recordedPage = await queries.GetPageAsync(
                new SessionHistoryQuery(null, null, SessionHistoryStatusFilter.Recorded, 25, 0));
            var robloxPage = await queries.GetPageAsync(
                new SessionHistoryQuery(null, "Roblox", SessionHistoryStatusFilter.All, 25, 0));
            var literalSearchPage = await queries.GetPageAsync(
                new SessionHistoryQuery("100%", null, SessionHistoryStatusFilter.All, 25, 0));

            Assert.Equal(3, firstPage.TotalCount);
            Assert.Equal(
                new[] { activeSession.Id, recordedSession.Id },
                firstPage.Entries.Select(item => item.Session.Id));
            Assert.Equal(new[] { otherGameSession.Id }, secondPage.Entries.Select(item => item.Session.Id));
            var recordedEntry = Assert.Single(recordedPage.Entries);
            Assert.Equal(recordedSession.Id, recordedEntry.Session.Id);
            Assert.Equal(1, recordedEntry.EvidenceCount);
            Assert.Equal(1, recordedEntry.RecordingCount);
            Assert.Equal(1, recordedEntry.ObservationCount);
            Assert.Equal(2, robloxPage.TotalCount);
            Assert.Equal(new[] { recordedSession.Id }, literalSearchPage.Entries.Select(item => item.Session.Id));

            var details = await queries.GetDetailsAsync(recordedEntry);

            Assert.Equal(recordedSession.Id, details.Entry.Session.Id);
            Assert.Equal(new[] { evidence.Id }, details.Evidence.Select(item => item.Id));
            Assert.Equal(new[] { observation.Id }, details.Observations.Select(item => item.Id));
            Assert.False(details.HasMoreEvidence);
            Assert.False(details.HasMoreObservations);
            Assert.Equal(
                ["Session started", "Evidence recorded", "Gameplay observation", "Session ended"],
                details.Timeline.Select(item => item.Title));
            Assert.Equal(evidence.Id, details.Timeline[1].EvidenceId);
            Assert.Equal(evidence.Id, details.Observations[0].EvidenceId);
            Assert.Equal(recordedSession.Id, details.Observations[0].SessionId);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task HistoryQueryRejectsUnboundedOrInvalidRequests()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var repository = new SqliteSessionRepository(database);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                repository.GetPageAsync(new SessionHistoryQuery(null, null, SessionHistoryStatusFilter.All, 101, 0)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                repository.GetPageAsync(new SessionHistoryQuery(null, null, SessionHistoryStatusFilter.All, 25, -1)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                repository.GetPageAsync(new SessionHistoryQuery(null, null, (SessionHistoryStatusFilter)99, 25, 0)));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    private static string CreateDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"cheaterwatch-{Guid.NewGuid():N}.db");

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
