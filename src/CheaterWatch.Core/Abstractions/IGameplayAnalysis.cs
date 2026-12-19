using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

public interface IFrameExtractionService
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }

    IAsyncEnumerable<GameplayFrame> ExtractFramesAsync(
        EvidenceRecord evidence,
        TimeSpan sampleInterval,
        CancellationToken cancellationToken = default);
}

public interface IGameplayAnalysisProvider
{
    string ProviderId { get; }
    string ModelId { get; }
    bool IsAvailable { get; }
    string? UnavailableReason { get; }

    Task<IGameplayAnalysisSession> StartAnalysisAsync(
        GameplayAnalysisContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps temporal analysis state scoped to one evidence item; implementations must retain only bounded frame history.
/// </summary>
public interface IGameplayAnalysisSession : IAsyncDisposable
{
    Task<IReadOnlyList<GameplayObservationProposal>> AnalyzeFrameAsync(
        GameplayFrame frame,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GameplayObservationProposal>> CompleteAsync(
        CancellationToken cancellationToken = default);
}

public interface IVisualObservationRepository
{
    Task<Guid?> TryStartAnalysisAsync(
        GameplayAnalysisRun analysisRun,
        CancellationToken cancellationToken = default);

    Task AddObservationsAsync(
        IReadOnlyCollection<GameplayObservation> observations,
        CancellationToken cancellationToken = default);

    Task CompleteAnalysisAsync(
        Guid analysisRunId,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken = default);

    Task FailAnalysisAsync(
        Guid analysisRunId,
        DateTimeOffset completedAtUtc,
        string error,
        bool cancelled,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GameplayObservation>> GetAllAsync(
        CancellationToken cancellationToken = default);

    async Task<IReadOnlyList<GameplayObservation>> GetRecentAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        // shortcut: compatibility fallback materializes existing stores; override for growing repositories.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return (await GetAllAsync(cancellationToken).ConfigureAwait(false))
            .OrderByDescending(observation => observation.ObservedAtUtc)
            .ThenBy(observation => observation.Id)
            .Take(limit)
            .ToArray();
    }

    async Task<IReadOnlyList<GameplayObservation>> GetBySessionIdAsync(
        Guid sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        // shortcut: compatibility fallback materializes existing stores; override for growing repositories.
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("A session ID is required.", nameof(sessionId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return (await GetAllAsync(cancellationToken).ConfigureAwait(false))
            .Where(observation => observation.SessionId == sessionId)
            .OrderByDescending(observation => observation.ObservedAtUtc)
            .ThenBy(observation => observation.Id)
            .Take(limit)
            .ToArray();
    }

    async Task<IReadOnlyList<GameplayObservation>> GetByEvidenceIdAsync(
        Guid evidenceId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        // shortcut: compatibility fallback materializes all observations; SQLite overrides for growing stores.
        if (evidenceId == Guid.Empty)
        {
            throw new ArgumentException("An evidence ID is required.", nameof(evidenceId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return (await GetAllAsync(cancellationToken).ConfigureAwait(false))
            .Where(observation => observation.EvidenceId == evidenceId)
            .OrderByDescending(observation => observation.ObservedAtUtc)
            .ThenBy(observation => observation.Id)
            .Take(limit)
            .ToArray();
    }

    Task SetReviewStatusAsync(
        Guid observationId,
        ObservationReviewStatus reviewStatus,
        CancellationToken cancellationToken = default);
}

public interface IGameplayAnalysisService
{
    GameplayAnalysisCapability GetCapability();

    Task<GameplayAnalysisResult> AnalyzeEvidenceAsync(
        EvidenceRecord evidence,
        IProgress<GameplayAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
