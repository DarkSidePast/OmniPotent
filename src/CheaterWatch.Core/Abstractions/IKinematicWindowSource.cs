using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

public interface IKinematicWindowSource
{
    IAsyncEnumerable<KinematicWindow> ReadWindowsAsync(CancellationToken cancellationToken = default);
}
