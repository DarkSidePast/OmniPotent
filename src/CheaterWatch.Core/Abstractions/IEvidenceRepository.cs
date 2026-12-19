using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

public interface IEvidenceRepository
{
    Task<IReadOnlyList<EvidenceRecord>> GetAllAsync(CancellationToken cancellationToken = default);

    async Task<EvidencePage> GetPageAsync(
        EvidencePageQuery query,
        CancellationToken cancellationToken = default)
    {
        // shortcut: compatibility fallback materializes all records; use the SQLite override for growing stores.
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "Page size must be between 1 and 100.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(query.Offset);
        if (!Enum.IsDefined(query.FileType) || query.SessionId == Guid.Empty)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "The evidence filter is invalid.");
        }

        var records = await GetAllAsync(cancellationToken).ConfigureAwait(false);
        var search = query.SearchText?.Trim();
        var matching = records
            .Where(item => query.FileType == EvidenceFileType.All ||
                           EvidenceFileTypes.FromFileName(item.FileName) == query.FileType)
            .Where(item => query.SessionId is null || item.SessionId == query.SessionId)
            .Where(item => string.IsNullOrEmpty(search) ||
                           item.Id.ToString("D").Contains(search, StringComparison.OrdinalIgnoreCase) ||
                           item.FileName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                           item.Source.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                           item.Description?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
                           item.SessionId?.ToString("D").Contains(search, StringComparison.OrdinalIgnoreCase) == true)
            .OrderByDescending(item => item.AddedAtUtc)
            .ThenBy(item => item.Id)
            .ToArray();
        var entries = matching
            .Skip(query.Offset)
            .Take(query.Limit)
            .Select(item => new EvidencePageEntry(item, null, 0))
            .ToArray();
        return new EvidencePage(entries, matching.LongLength);
    }

    async Task<IReadOnlyList<EvidenceRecord>> GetRecentAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        // shortcut: compatibility fallback materializes existing stores; override for growing repositories.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return (await GetAllAsync(cancellationToken).ConfigureAwait(false))
            .OrderByDescending(evidence => evidence.AddedAtUtc)
            .ThenBy(evidence => evidence.Id)
            .Take(limit)
            .ToArray();
    }

    async Task<IReadOnlyList<EvidenceRecord>> GetBySessionIdAsync(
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
            .Where(evidence => evidence.SessionId == sessionId)
            .OrderByDescending(evidence => evidence.AddedAtUtc)
            .ThenBy(evidence => evidence.Id)
            .Take(limit)
            .ToArray();
    }

    Task AddAsync(EvidenceRecord evidence, CancellationToken cancellationToken = default);
}
