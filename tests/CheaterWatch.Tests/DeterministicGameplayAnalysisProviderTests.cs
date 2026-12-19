using System.Runtime.InteropServices;
using CheaterWatch.Application;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using StbImageNext;
using StbImageNext.Encoders;

namespace CheaterWatch.Tests;

public sealed class DeterministicGameplayAnalysisProviderTests
{
    private static readonly Guid EvidenceId = Guid.Parse("df88c58b-889e-4262-8a8b-5db44e92ff2e");
    private static readonly Guid SessionId = Guid.Parse("68df9ab7-fcc4-45ed-8a4c-a9caf599f6e1");
    private static readonly DateTimeOffset CapturedAtUtc = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private readonly DeterministicGameplayAnalysisProvider _provider =
        new(new FrameDifferenceEngine());

    [Fact]
    public async Task IdenticalFramesProduceNoVisualEvent()
    {
        await using var session = await CreateSessionAsync();

        Assert.Empty(await session.AnalyzeFrameAsync(CreateFrame(0, 0)));
        Assert.Empty(await session.AnalyzeFrameAsync(CreateFrame(0, 1)));
        Assert.Empty(await session.CompleteAsync());
    }

    [Fact]
    public async Task LocalizedVisualChangeProducesNeutralTimestampedProposal()
    {
        await using var session = await CreateSessionAsync();
        var unchanged = CreateFrame(0, 0);
        var changed = CreateFrame(0, 1, changedPixel: true);

        Assert.Empty(await session.AnalyzeFrameAsync(unchanged));
        Assert.Empty(await session.AnalyzeFrameAsync(changed));

        var proposal = Assert.Single(await session.CompleteAsync());
        Assert.Equal(GameplayObservationCategory.Other, proposal.Category);
        Assert.Null(proposal.ModelConfidence);
        Assert.Equal(TimeSpan.FromSeconds(1), proposal.RecordingOffset);
        Assert.Contains("from 00:00:00 to 00:00:01", proposal.Description);
        Assert.Contains("not a cheating verdict", proposal.Description);
    }

    [Fact]
    public async Task AbruptTransitionIsReportedAsVisualActivity()
    {
        await using var session = await CreateSessionAsync();
        await session.AnalyzeFrameAsync(CreateFrame(0, 0));
        await session.AnalyzeFrameAsync(CreateFrame(255, 1));

        var proposal = Assert.Single(await session.CompleteAsync());
        Assert.Contains("abrupt transition: yes", proposal.Description);
        Assert.Contains("peak normalized difference 0.750", proposal.Description);
    }

    [Fact]
    public async Task SustainedVisualActivityIsDistinguishedInProposal()
    {
        await using var session = await CreateSessionAsync();
        for (var index = 0; index <= 4; index++)
        {
            await session.AnalyzeFrameAsync(CreateFrame((byte)(index * 30), index));
        }

        var proposal = Assert.Single(await session.CompleteAsync());
        Assert.Contains("sustained activity: yes", proposal.Description);
        Assert.Contains("4 frame comparisons", proposal.Description);
    }

    [Fact]
    public async Task QuietPeriodClosesAnEventAndAllowsANewOne()
    {
        await using var session = await CreateSessionAsync();
        var frames = new[]
        {
            CreateFrame(0, 0),
            CreateFrame(255, 1),
            CreateFrame(255, 2),
            CreateFrame(255, 3),
            CreateFrame(255, 4),
            CreateFrame(0, 5)
        };

        var proposals = new List<GameplayObservationProposal>();
        foreach (var frame in frames)
        {
            proposals.AddRange(await session.AnalyzeFrameAsync(frame));
        }

        proposals.AddRange(await session.CompleteAsync());

        Assert.Equal(2, proposals.Count);
        Assert.Equal(TimeSpan.FromSeconds(1), proposals[0].RecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(5), proposals[1].RecordingOffset);
    }

    [Fact]
    public async Task CompleteFlushesFinalEventOnlyOnce()
    {
        await using var session = await CreateSessionAsync();
        await session.AnalyzeFrameAsync(CreateFrame(0, 0));
        await session.AnalyzeFrameAsync(CreateFrame(255, 1));

        var finalProposal = Assert.Single(await session.CompleteAsync());

        Assert.Equal(TimeSpan.FromSeconds(1), finalProposal.RecordingOffset);
        Assert.Empty(await session.CompleteAsync());
        await session.DisposeAsync();
    }

    [Fact]
    public async Task RejectsFramesFromOtherEvidenceOrSession()
    {
        await using var session = await CreateSessionAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            session.AnalyzeFrameAsync(CreateFrame(0, 0) with { EvidenceId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            session.AnalyzeFrameAsync(CreateFrame(0, 0) with { SessionId = Guid.NewGuid() }));
    }

    [Fact]
    public async Task RejectsOutOfOrderFramesAndInvalidTimestamps()
    {
        await using var session = await CreateSessionAsync();
        await session.AnalyzeFrameAsync(CreateFrame(0, 2));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            session.AnalyzeFrameAsync(CreateFrame(0, 1)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            session.AnalyzeFrameAsync(CreateFrame(0, 3, capturedAtUtc: CapturedAtUtc)));

        await session.AnalyzeFrameAsync(CreateFrame(10, 4));
        Assert.Single(await session.CompleteAsync());
    }

    [Fact]
    public async Task CancellationIsHonoredByFrameAnalysisAndFinalization()
    {
        await using var session = await CreateSessionAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.AnalyzeFrameAsync(CreateFrame(0, 0), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.CompleteAsync(cancellation.Token));

        Assert.Empty(await session.AnalyzeFrameAsync(CreateFrame(0, 0)));
    }

    [Fact]
    public async Task ReleasesOldFrameBuffersAndRetainsOnlyTheCurrentFrame()
    {
        await using var session = await CreateSessionAsync();
        var buffers = new List<WeakReference<byte[]>>();
        for (var index = 0; index < 64; index++)
        {
            buffers.Add(await AnalyzeEphemeralFrameAsync(session, index));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.All(buffers.Take(buffers.Count - 1), buffer =>
            Assert.False(buffer.TryGetTarget(out _)));
        Assert.True(buffers[^1].TryGetTarget(out _));
    }

    [Fact]
    public async Task DisposalFlushesPendingSegmentState()
    {
        var session = await CreateSessionAsync();
        await session.AnalyzeFrameAsync(CreateFrame(0, 0));
        await session.AnalyzeFrameAsync(CreateFrame(255, 1));

        await session.DisposeAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.AnalyzeFrameAsync(CreateFrame(0, 2)));
    }

    private Task<IGameplayAnalysisSession> CreateSessionAsync() =>
        _provider.StartAnalysisAsync(new GameplayAnalysisContext(
            new EvidenceRecord(
                EvidenceId,
                "recording.mp4",
                "recording.mp4",
                "test",
                CapturedAtUtc,
                CapturedAtUtc,
                null)
            {
                SessionId = SessionId
            },
            "Roblox",
            TimeSpan.FromMilliseconds(250)));

    private static async Task<WeakReference<byte[]>> AnalyzeEphemeralFrameAsync(
        IGameplayAnalysisSession session,
        int frameNumber)
    {
        var frame = CreateFrame((byte)frameNumber, frameNumber);
        Assert.True(MemoryMarshal.TryGetArray(frame.EncodedImage, out ArraySegment<byte> encodedImage));
        var buffer = Assert.IsType<byte[]>(encodedImage.Array);
        var weakReference = new WeakReference<byte[]>(buffer);
        await session.AnalyzeFrameAsync(frame);
        return weakReference;
    }

    private static GameplayFrame CreateFrame(
        byte intensity,
        int recordingOffsetSeconds,
        bool changedPixel = false,
        DateTimeOffset? capturedAtUtc = null)
    {
        var pixels = new byte[2 * 2 * 4];
        for (var index = 0; index < 4; index++)
        {
            var offset = index * 4;
            var value = changedPixel && index == 0 ? (byte)255 : intensity;
            pixels[offset] = value;
            pixels[offset + 1] = value;
            pixels[offset + 2] = value;
            pixels[offset + 3] = byte.MaxValue;
        }

        var encoded = PngEncoder.EncodeToByteArray(
            pixels,
            2,
            2,
            ColorComponents.RedGreenBlueAlpha);
        var recordingOffset = TimeSpan.FromSeconds(recordingOffsetSeconds);
        return new GameplayFrame(
            EvidenceId,
            SessionId,
            recordingOffset,
            capturedAtUtc ?? CapturedAtUtc.Add(recordingOffset),
            2,
            2,
            "image/png",
            encoded);
    }
}
