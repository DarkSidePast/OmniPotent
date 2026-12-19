using CheaterWatch.Application;
using CheaterWatch.Core.Models;
using StbImageNext;
using StbImageNext.Encoders;

namespace CheaterWatch.Tests;

public sealed class GameplayFrameSelectorTests
{
    private static readonly Guid EvidenceId = Guid.Parse("df88c58b-889e-4262-8a8b-5db44e92ff2e");
    private static readonly Guid SessionId = Guid.Parse("68df9ab7-fcc4-45ed-8a4c-a9caf599f6e1");
    private static readonly DateTimeOffset CapturedAtUtc = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    [Fact]
    public void SelectsFramesFromTemporalAndPixelChangeMetrics()
    {
        var selector = CreateSelector();

        var first = selector.AddFrame(CreateFrame(0, 0));
        Assert.NotNull(first);
        Assert.Single(first.Frames);

        Assert.Null(selector.AddFrame(CreateFrame(0, 1)));
        var changed = selector.AddFrame(CreateFrame(255, 2));

        Assert.NotNull(changed);
        Assert.Equal(3, changed.Frames.Count);
        Assert.Equal(TimeSpan.FromSeconds(2), changed.Frames[^1].RecordingOffset);
    }

    [Fact]
    public void ContextHistoryAndPeriodicSelectionRemainBounded()
    {
        var selector = CreateSelector();
        selector.AddFrame(CreateFrame(0, 0));
        for (var second = 1; second < 5; second++)
        {
            Assert.Null(selector.AddFrame(CreateFrame(0, second)));
        }

        var selection = selector.AddFrame(CreateFrame(0, 5));

        Assert.NotNull(selection);
        Assert.Equal(3, selection.Frames.Count);
        Assert.Equal(
            new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5) },
            selection.Frames.Select(frame => frame.RecordingOffset));
    }

    [Fact]
    public void CompletionFlushesTheLatestUnselectedFramesOnlyOnce()
    {
        var selector = CreateSelector();
        selector.AddFrame(CreateFrame(0, 0));
        selector.AddFrame(CreateFrame(0, 1));

        var finalSelection = selector.Complete();

        Assert.NotNull(finalSelection);
        Assert.Equal(2, finalSelection.Frames.Count);
        Assert.Equal(TimeSpan.FromSeconds(1), finalSelection.Frames[^1].RecordingOffset);
        Assert.Null(selector.Complete());
        Assert.Throws<InvalidOperationException>(() => selector.AddFrame(CreateFrame(0, 2)));
    }

    [Fact]
    public void RejectsEvidenceSessionAndTimestampDiscontinuities()
    {
        var evidenceSelector = CreateSelector();
        evidenceSelector.AddFrame(CreateFrame(0, 0));
        Assert.Throws<InvalidDataException>(() =>
            evidenceSelector.AddFrame(CreateFrame(0, 1) with { EvidenceId = Guid.NewGuid() }));

        var sessionSelector = CreateSelector();
        sessionSelector.AddFrame(CreateFrame(0, 0));
        Assert.Throws<InvalidDataException>(() =>
            sessionSelector.AddFrame(CreateFrame(0, 1) with { SessionId = Guid.NewGuid() }));

        var orderSelector = CreateSelector();
        orderSelector.AddFrame(CreateFrame(0, 2));
        Assert.Throws<InvalidDataException>(() => orderSelector.AddFrame(CreateFrame(0, 1)));
    }

    private static GameplayFrameSelector CreateSelector() =>
        new(new FrameDifferenceEngine());

    private static GameplayFrame CreateFrame(byte intensity, int second)
    {
        var pixels = new byte[16];
        for (var index = 0; index < 4; index++)
        {
            var pixelOffset = index * 4;
            pixels[pixelOffset] = intensity;
            pixels[pixelOffset + 1] = intensity;
            pixels[pixelOffset + 2] = intensity;
            pixels[pixelOffset + 3] = byte.MaxValue;
        }

        var image = PngEncoder.EncodeToByteArray(
            pixels,
            2,
            2,
            ColorComponents.RedGreenBlueAlpha);
        var offset = TimeSpan.FromSeconds(second);
        return new GameplayFrame(
            EvidenceId,
            SessionId,
            offset,
            CapturedAtUtc.Add(offset),
            2,
            2,
            "image/png",
            image);
    }
}
