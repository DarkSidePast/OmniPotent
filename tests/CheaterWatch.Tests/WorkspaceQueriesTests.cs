using CheaterWatch.Application;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Tests;

public sealed class WorkspaceQueriesTests
{
    [Fact]
    public async Task GetDashboardAsyncReturnsRecentRecordsAndKeepsCurrentSession()
    {
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var sessions = Enumerable.Range(0, 5)
            .Select(index => new SessionRecord(
                Guid.NewGuid(),
                "Roblox",
                null,
                now.AddDays(-index),
                now.AddDays(-index).AddHours(1)))
            .Append(new SessionRecord(
                Guid.NewGuid(),
                "Rainbow Six Siege",
                null,
                now.AddDays(-20),
                null))
            .ToArray();
        var evidence = Enumerable.Range(0, 7)
            .Select(index => new EvidenceRecord(
                Guid.NewGuid(),
                $"evidence-{index}.mp4",
                $"evidence-{index}.mp4",
                "Recording",
                now.AddDays(-index),
                now.AddDays(-index),
                null))
            .ToArray();
        var observations = Enumerable.Range(0, 7)
            .Select(index => new GameplayObservation(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                null,
                $"evidence-{index}.mp4",
                TimeSpan.FromSeconds(index),
                now.AddDays(-index),
                GameplayObservationCategory.Other,
                $"Observation {index}",
                null,
                "provider",
                "model",
                GameplayAnalysisStatus.Completed,
                ObservationReviewStatus.NeedsReview))
            .ToArray();
        var queries = CreateQueries(
            new WorkspaceOverview(evidence.Length, sessions.Length, observations.Length),
            evidence,
            sessions,
            observations);

        var dashboard = await queries.GetDashboardAsync();

        Assert.Equal(evidence.Length, dashboard.Overview.EvidenceCount);
        Assert.Equal(sessions.Length, dashboard.Overview.SessionCount);
        Assert.Equal(observations.Length, dashboard.Overview.ObservationCount);
        Assert.Equal(sessions.Single(session => session.EndedAtUtc is null), dashboard.CurrentSession);
        Assert.Equal(5, dashboard.RecentSessions.Count);
        Assert.Equal(5, dashboard.RecentEvidence.Count);
        Assert.Equal(5, dashboard.RecentObservations.Count);
        Assert.Equal(
            sessions.Where(session => session.EndedAtUtc is not null)
                .OrderByDescending(session => session.StartedAtUtc)
                .Take(5)
                .Select(session => session.Id),
            dashboard.RecentSessions.Select(session => session.Id));
        Assert.Equal(
            evidence.OrderByDescending(item => item.AddedAtUtc).Take(5).Select(item => item.Id),
            dashboard.RecentEvidence.Select(item => item.Id));
        Assert.Equal(
            observations.OrderByDescending(item => item.ObservedAtUtc).Take(5).Select(item => item.Id),
            dashboard.RecentObservations.Select(item => item.Id));
    }

    [Fact]
    public async Task GetDashboardAsyncReturnsEmptyRecentListsForAnEmptyWorkspace()
    {
        var dashboard = await CreateQueries(
            new WorkspaceOverview(0, 0, 0),
            [],
            [],
            []).GetDashboardAsync();

        Assert.Null(dashboard.CurrentSession);
        Assert.Empty(dashboard.RecentSessions);
        Assert.Empty(dashboard.RecentEvidence);
        Assert.Empty(dashboard.RecentObservations);
    }

    private static WorkspaceQueries CreateQueries(
        WorkspaceOverview overview,
        IReadOnlyList<EvidenceRecord> evidence,
        IReadOnlyList<SessionRecord> sessions,
        IReadOnlyList<GameplayObservation> observations) =>
        new(
            new MemoryEvidenceRepository(evidence),
            new MemorySettingsStore(),
            new MemoryWorkspaceRepository(overview),
            new MemorySessionRepository(sessions),
            new MemoryObservationRepository(observations));

    private sealed class MemoryWorkspaceRepository(WorkspaceOverview overview) : IWorkspaceRepository
    {
        public Task<WorkspaceOverview> GetOverviewAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(overview);
    }

    private sealed class MemoryEvidenceRepository(IReadOnlyList<EvidenceRecord> records) : IEvidenceRepository
    {
        public Task<IReadOnlyList<EvidenceRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Dashboard queries must not load all evidence.");

        public Task<IReadOnlyList<EvidenceRecord>> GetRecentAsync(
            int limit,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EvidenceRecord>>(records
                .OrderByDescending(item => item.AddedAtUtc)
                .ThenBy(item => item.Id)
                .Take(limit)
                .ToArray());

        public Task AddAsync(EvidenceRecord evidence, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class MemorySessionRepository(IReadOnlyList<SessionRecord> records) : ISessionRepository
    {
        public Task<IReadOnlyList<SessionRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Dashboard queries must not load all sessions.");

        public Task<IReadOnlyList<SessionRecord>> GetOpenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SessionRecord>>(
                records.Where(session => session.EndedAtUtc is null).ToArray());

        public Task<IReadOnlyList<SessionRecord>> GetRecentWithCurrentAsync(
            int limit,
            CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            var ordered = records
                .OrderByDescending(item => item.StartedAtUtc)
                .ThenBy(item => item.Id)
                .ToArray();
            return Task.FromResult<IReadOnlyList<SessionRecord>>(ordered
                .Take(limit)
                .Concat(ordered.Where(session => session.EndedAtUtc is null).Take(1))
                .DistinctBy(session => session.Id)
                .OrderByDescending(session => session.StartedAtUtc)
                .ThenBy(session => session.Id)
                .ToArray());
        }

        public Task AddAsync(SessionRecord session, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<bool> EndAsync(
            Guid sessionId,
            DateTimeOffset endedAtUtc,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class MemoryObservationRepository(
        IReadOnlyList<GameplayObservation> records) : IVisualObservationRepository
    {
        public Task<Guid?> TryStartAnalysisAsync(
            GameplayAnalysisRun analysisRun,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task AddObservationsAsync(
            IReadOnlyCollection<GameplayObservation> observations,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task CompleteAnalysisAsync(
            Guid analysisRunId,
            DateTimeOffset completedAtUtc,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task FailAnalysisAsync(
            Guid analysisRunId,
            DateTimeOffset completedAtUtc,
            string error,
            bool cancelled,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<GameplayObservation>> GetAllAsync(
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Dashboard queries must not load all observations.");

        public Task<IReadOnlyList<GameplayObservation>> GetRecentAsync(
            int limit,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GameplayObservation>>(records
                .OrderByDescending(item => item.ObservedAtUtc)
                .ThenBy(item => item.Id)
                .Take(limit)
                .ToArray());

        public Task SetReviewStatusAsync(
            Guid observationId,
            ObservationReviewStatus reviewStatus,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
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
