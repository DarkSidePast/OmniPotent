using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Tests;

public sealed class GameFrameSampleStreamTests
{
    [Fact]
    public async Task SlowReaderReceivesNewestPendingFrame()
    {
        var stream = new GameFrameSampleStream();
        var first = CreateSample(1);
        var latest = CreateSample(2);

        Assert.True(stream.TryPublish(first));
        Assert.True(stream.TryPublish(latest));
        Assert.True(stream.TryComplete());

        var samples = new List<GameFrameSample>();
        await foreach (var sample in stream.ReadFramesAsync())
        {
            samples.Add(sample);
        }

        Assert.Equal(new[] { latest }, samples);
    }

    [Fact]
    public async Task CancellingReaderDoesNotStopPublishing()
    {
        var stream = new GameFrameSampleStream();
        using var cancellation = new CancellationTokenSource();
        var reader = stream.ReadFramesAsync(cancellation.Token).GetAsyncEnumerator();
        var pendingRead = reader.MoveNextAsync().AsTask();

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingRead);
        await reader.DisposeAsync();

        var sample = CreateSample(1);
        Assert.True(stream.TryPublish(sample));
        Assert.True(stream.TryComplete());

        var samples = new List<GameFrameSample>();
        await foreach (var frame in stream.ReadFramesAsync())
        {
            samples.Add(frame);
        }

        Assert.Equal(sample, Assert.Single(samples));
    }

    private static GameFrameSample CreateSample(int frameNumber) =>
        new(DateTimeOffset.UnixEpoch, frameNumber, 1, 1, 4, new byte[4]);
}
