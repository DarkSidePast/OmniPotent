using CheaterWatch.Application.Models;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public interface IRecordingCoordinator
{
    event Action<RecordingSnapshot>? StateChanged;

    Task ReconcileAsync(
        IReadOnlyCollection<GameProcessInfo> processes,
        IReadOnlyDictionary<SupportedGame, SessionRecord> activeSessions,
        CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);
}
