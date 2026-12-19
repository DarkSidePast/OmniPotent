using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

/// <summary>
/// Provides an independently cancellable stream of owned samples from an active capture session.
/// Cancelling the reader does not stop the capture.
/// </summary>
public interface IGameFrameSampleSource
{
    IAsyncEnumerable<GameFrameSample> ReadFramesAsync(CancellationToken cancellationToken = default);
}
