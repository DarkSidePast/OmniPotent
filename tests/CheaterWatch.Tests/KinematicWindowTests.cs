using CheaterWatch.Core.Models;

namespace CheaterWatch.Tests;

public sealed class KinematicWindowTests
{
    [Fact]
    public void ConstructorAcceptsExactlyTwentyNineFrames()
    {
        var window = new KinematicWindow(
            Guid.NewGuid(),
            Enumerable.Range(0, KinematicWindow.RequiredFrameCount).Select(CreateFrame));

        Assert.Equal(KinematicWindow.RequiredFrameCount, window.Frames.Count);
    }

    [Fact]
    public void ConstructorRejectsIncompleteWindow()
    {
        var frames = Enumerable.Range(0, KinematicWindow.RequiredFrameCount - 1).Select(CreateFrame);

        Assert.Throws<ArgumentException>(() => new KinematicWindow(Guid.NewGuid(), frames));
    }

    [Fact]
    public void ConstructorRejectsEmptyRecordingId()
    {
        var frames = Enumerable.Range(0, KinematicWindow.RequiredFrameCount).Select(CreateFrame);

        Assert.Throws<ArgumentException>(() => new KinematicWindow(Guid.Empty, frames));
    }

    private static KinematicFrame CreateFrame(int index) =>
        new(
            DateTimeOffset.UnixEpoch.AddMilliseconds(index),
            TimeSpan.FromMilliseconds(index),
            index,
            index,
            index + 1,
            index + 1,
            "test-coordinate-space",
            "test-source");
}
