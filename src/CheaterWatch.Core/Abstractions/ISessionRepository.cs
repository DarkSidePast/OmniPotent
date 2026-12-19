using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

public interface ISessionRepository
{
    Task<IReadOnlyList<SessionRecord>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SessionRecord>> GetOpenAsync(CancellationToken cancellationToken = default);

    async Task<IReadOnlyList<SessionRecord>> GetRecentWithCurrentAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        // shortcut: compatibility fallback materializes existing stores; override for growing repositories.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var sessions = await GetAllAsync(cancellationToken).ConfigureAwait(false);
        var recent = sessions
            .OrderByDescending(session => session.StartedAtUtc)
            .ThenBy(session => session.Id)
            .Take(limit)
            .ToList();
        if (sessions
            .Where(session => session.EndedAtUtc is null)
            .OrderByDescending(session => session.StartedAtUtc)
            .ThenBy(session => session.Id)
            .FirstOrDefault() is { } current &&
            recent.All(session => session.Id != current.Id))
        {
            recent.Add(current);
        }

        return recent
            .OrderByDescending(session => session.StartedAtUtc)
            .ThenBy(session => session.Id)
            .ToArray();
    }

    Task AddAsync(SessionRecord session, CancellationToken cancellationToken = default);

    Task<bool> EndAsync(
        Guid sessionId,
        DateTimeOffset endedAtUtc,
        CancellationToken cancellationToken = default);
}
