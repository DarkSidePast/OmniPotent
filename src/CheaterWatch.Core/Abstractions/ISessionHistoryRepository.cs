using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

public interface ISessionHistoryRepository
{
    Task<SessionHistoryPage> GetPageAsync(
        SessionHistoryQuery query,
        CancellationToken cancellationToken = default);
}
