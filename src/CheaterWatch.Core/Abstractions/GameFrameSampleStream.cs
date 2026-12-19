using System.Threading.Channels;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

/// <summary>
/// A bounded stream that retains only the newest pending sample when its reader falls behind.
/// </summary>
public sealed class GameFrameSampleStream : IGameFrameSampleSource
{
    private readonly Channel<GameFrameSample> _samples = Channel.CreateBounded<GameFrameSample>(
        new BoundedChannelOptions(1)
        {
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    public bool TryPublish(GameFrameSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        return _samples.Writer.TryWrite(sample);
    }

    public bool TryComplete(Exception? exception = null) => _samples.Writer.TryComplete(exception);

    public IAsyncEnumerable<GameFrameSample> ReadFramesAsync(CancellationToken cancellationToken = default) =>
        _samples.Reader.ReadAllAsync(cancellationToken);
}
