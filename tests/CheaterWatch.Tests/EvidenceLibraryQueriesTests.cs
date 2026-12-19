using CheaterWatch.Application;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Persistence;

namespace CheaterWatch.Tests;

public sealed class EvidenceLibraryQueriesTests
{
    [Fact]
    public async Task EvidenceQueriesFilterAndPageInSqlAndLoadSessionObservations()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var sessionRepository = new SqliteSessionRepository(database);
            var evidenceRepository = new SqliteEvidenceRepository(database);
            var observationRepository = new SqliteVisualObservationRepository(database);
            var startedAt = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
            var session = new SessionRecord(
                Guid.NewGuid(),
                "Roblox",
                "RIVALS-42",
                startedAt,
                startedAt.AddHours(1))
            {
                DetectionSource = SessionDetectionSources.WindowsProcessMonitoring
            };
            await sessionRepository.AddAsync(session);

            var recording = new EvidenceRecord(
                Guid.NewGuid(),
                "rivals-match.mp4",
                @"C:\evidence\rivals-match.mp4",
                EvidenceSources.AutomaticGameWindowRecording,
                startedAt.AddMinutes(2),
                startedAt.AddDays(1),
                "100% literal capture")
            {
                SessionId = session.Id,
                Sha256 = new string('A', 64),
                FileSizeBytes = 123456,
                DurationSeconds = 36.5
            };
            var screenshot = new EvidenceRecord(
                Guid.NewGuid(),
                "round-end.PNG",
                @"C:\evidence\round-end.PNG",
                "Manual entry",
                startedAt.AddMinutes(5),
                startedAt.AddDays(2),
                "Round-end screenshot")
            {
                SessionId = session.Id
            };
            var document = new EvidenceRecord(
                Guid.NewGuid(),
                "notes.txt",
                @"C:\evidence\notes.txt",
                "Manual entry",
                startedAt,
                startedAt.AddDays(3),
                "Review notes");
            await evidenceRepository.AddAsync(recording);
            await evidenceRepository.AddAsync(screenshot);
            await evidenceRepository.AddAsync(document);

            var analysisRun = new GameplayAnalysisRun(
                Guid.NewGuid(),
                recording.Id,
                session.Id,
                recording.Sha256!,
                "local-test",
                "fixture-model",
                GameplayAnalysisStatus.Running,
                startedAt.AddDays(4),
                null,
                null);
            await observationRepository.TryStartAnalysisAsync(analysisRun);
            var observations = Enumerable.Range(0, 51)
                .Select(index => new GameplayObservation(
                    Guid.NewGuid(),
                    analysisRun.Id,
                    recording.Id,
                    session.Id,
                    recording.FileName,
                    TimeSpan.FromSeconds(index),
                    startedAt.AddMinutes(3).AddSeconds(index),
                    GameplayObservationCategory.Other,
                    $"Persisted observation {index} for human review",
                    0.6,
                    analysisRun.ProviderId,
                    analysisRun.ModelId,
                    GameplayAnalysisStatus.Running,
                    ObservationReviewStatus.NeedsReview))
                .ToArray();
            await observationRepository.AddObservationsAsync(observations);

            var queries = new EvidenceLibraryQueries(
                evidenceRepository,
                sessionRepository,
                observationRepository,
                new MemorySettingsStore());
            var page = await queries.GetPageAsync(
                new EvidencePageQuery(null, EvidenceFileType.All, null, 2, 0));
            var secondPage = await queries.GetPageAsync(
                new EvidencePageQuery(null, EvidenceFileType.All, null, 2, 2));
            var videoPage = await queries.GetPageAsync(
                new EvidencePageQuery(null, EvidenceFileType.Video, null, 25, 0));
            var imagePage = await queries.GetPageAsync(
                new EvidencePageQuery(null, EvidenceFileType.Image, null, 25, 0));
            var otherPage = await queries.GetPageAsync(
                new EvidencePageQuery(null, EvidenceFileType.Other, null, 25, 0));
            var sessionPage = await queries.GetPageAsync(
                new EvidencePageQuery(null, EvidenceFileType.All, session.Id, 25, 0));
            var literalSearchPage = await queries.GetPageAsync(
                new EvidencePageQuery("100%", EvidenceFileType.All, null, 25, 0));

            Assert.Equal(3, page.Page.TotalCount);
            Assert.Equal(
                new[] { document.Id, screenshot.Id },
                page.Page.Entries.Select(item => item.Evidence.Id));
            Assert.Equal(new[] { recording.Id }, secondPage.Page.Entries.Select(item => item.Evidence.Id));
            Assert.Equal(new[] { recording.Id }, videoPage.Page.Entries.Select(item => item.Evidence.Id));
            Assert.Equal(new[] { screenshot.Id }, imagePage.Page.Entries.Select(item => item.Evidence.Id));
            Assert.Equal(new[] { document.Id }, otherPage.Page.Entries.Select(item => item.Evidence.Id));
            Assert.Equal(2, sessionPage.Page.TotalCount);
            Assert.Equal(new[] { recording.Id }, literalSearchPage.Page.Entries.Select(item => item.Evidence.Id));
            Assert.Contains(page.SessionFilters, option => option.SessionId == session.Id);

            var recordingEntry = Assert.Single(videoPage.Page.Entries);
            Assert.Equal(session.Id, recordingEntry.Session?.Id);
            Assert.Equal("Roblox", recordingEntry.Session?.Game);
            Assert.Equal(51, recordingEntry.ObservationCount);
            Assert.False(page.ShowFullPaths);

            var details = await queries.GetDetailsAsync(recordingEntry);

            Assert.Equal(session.Id, details.Entry.Session?.Id);
            Assert.Equal(TimeSpan.FromMinutes(2), details.SessionOffset);
            Assert.Equal(50, details.Observations.Count);
            Assert.All(details.Observations, item => Assert.Equal(recording.Id, item.EvidenceId));
            Assert.All(details.Observations, item => Assert.Equal(session.Id, item.SessionId));
            Assert.True(details.HasMoreObservations);

            var unassociatedDetails = await queries.GetDetailsAsync(Assert.Single(otherPage.Page.Entries));
            Assert.Null(unassociatedDetails.Entry.Session);
            Assert.Null(unassociatedDetails.SessionOffset);
            Assert.Empty(unassociatedDetails.Observations);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task EvidencePageRejectsInvalidFiltersAndUnboundedLimits()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var repository = new SqliteEvidenceRepository(database);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                repository.GetPageAsync(new EvidencePageQuery(null, EvidenceFileType.All, null, 101, 0)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                repository.GetPageAsync(new EvidencePageQuery(null, EvidenceFileType.All, null, 25, -1)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                repository.GetPageAsync(new EvidencePageQuery(null, (EvidenceFileType)99, null, 25, 0)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                repository.GetPageAsync(new EvidencePageQuery(null, EvidenceFileType.All, Guid.Empty, 25, 0)));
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

    private sealed class MemorySettingsStore : IAppSettingsStore
    {
        public Task<bool> GetBooleanAsync(
            string key,
            bool defaultValue,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(defaultValue);

        public Task SetBooleanAsync(
            string key,
            bool value,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
