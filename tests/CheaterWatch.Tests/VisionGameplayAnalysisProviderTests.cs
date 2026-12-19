using CheaterWatch.Application;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using StbImageNext;
using StbImageNext.Encoders;

namespace CheaterWatch.Tests;

public sealed class VisionGameplayAnalysisProviderTests
{
    private static readonly Guid EvidenceId = Guid.Parse("df88c58b-889e-4262-8a8b-5db44e92ff2e");
    private static readonly Guid SessionId = Guid.Parse("68df9ab7-fcc4-45ed-8a4c-a9caf599f6e1");
    private static readonly DateTimeOffset CapturedAtUtc = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    [Fact]
    public async Task TransmitsSelectedImagesAndMapsEventToEvidenceTimestamp()
    {
        var client = new FakeVisionModelClient
        {
            Response = new VisionModelResponse(
            [
                new VisionModelEvent(
                    "A character moves across the screen.",
                    nameof(GameplayObservationCategory.CameraMovement),
                    0,
                    0,
                    "The visible character shifts position.",
                    0.8,
                    "The camera viewpoint is partly obstructed.")
            ])
        };
        await using var session = await CreateProvider(client).StartAnalysisAsync(CreateContext());
        var frame = CreateFrame(120, 4);

        var proposal = Assert.Single(await session.AnalyzeFrameAsync(frame));

        var request = Assert.Single(client.Requests);
        var submittedFrame = Assert.Single(request.Frames);
        Assert.Equal(frame.EvidenceId, request.EvidenceId);
        Assert.Equal(frame.SessionId, request.SessionId);
        Assert.Equal(frame.EncodedImage.ToArray(), submittedFrame.EncodedImage.ToArray());
        Assert.Equal(frame.RecordingOffset, proposal.RecordingOffset);
        Assert.Equal(GameplayObservationCategory.CameraMovement, proposal.Category);
        Assert.Equal(0.8, proposal.ModelConfidence);
        Assert.Contains("UTC 2026-01-01T00:00:04.0000000", proposal.Description);
        Assert.Contains("partly obstructed", proposal.Description);
    }

    [Fact]
    public void UsesTheCurrentlyDiscoveredModelIdForPersistence()
    {
        var currentModelId = "model-from-v1-models";
        var provider = new VisionGameplayAnalysisProvider(
            new FakeVisionModelClient(),
            new FrameDifferenceEngine(),
            modelId: () => currentModelId);

        Assert.Equal("llama.cpp-local-vision", provider.ProviderId);
        Assert.Equal("model-from-v1-models", provider.ModelId);

        currentModelId = "updated-model-id";
        Assert.Equal("updated-model-id", provider.ModelId);
    }

    [Fact]
    public void IsUnavailableUntilTheManagedEngineIsReady()
    {
        var engineReady = false;
        var provider = new VisionGameplayAnalysisProvider(
            new FakeVisionModelClient(),
            new FrameDifferenceEngine(),
            engineIsReady: () => engineReady);

        Assert.False(provider.IsAvailable);
        engineReady = true;
        Assert.True(provider.IsAvailable);
    }

    [Fact]
    public async Task SelectionUsesAtMostThreeRecentFramesForTemporalContext()
    {
        var client = new FakeVisionModelClient();
        var progress = new RecordingProgress<GameplayAnalysisProgress>();
        await using var session = await CreateProvider(client).StartAnalysisAsync(
            CreateContext() with { Progress = progress });
        await session.AnalyzeFrameAsync(CreateFrame(0, 0));
        await session.AnalyzeFrameAsync(CreateFrame(0, 1));
        await session.AnalyzeFrameAsync(CreateFrame(0, 2));
        await session.AnalyzeFrameAsync(CreateFrame(0, 3));
        await session.AnalyzeFrameAsync(CreateFrame(255, 4));

        Assert.Equal(3, client.Requests.Count);
        Assert.Single(client.Requests[0].Frames);
        Assert.All(client.Requests.Skip(1), request => Assert.InRange(request.Frames.Count, 1, 2));
        Assert.Equal(
            new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4) },
            client.Requests.Skip(1).SelectMany(request => request.Frames).Select(frame => frame.RecordingOffset));
        Assert.All(client.Requests.Skip(1), request =>
        {
            Assert.Equal(EvidenceId, request.EvidenceId);
            Assert.Equal(SessionId, request.SessionId);
        });

        await session.CompleteAsync();

        Assert.Equal(3, progress.Values[^1].CompletedVisionBatches);
        Assert.Equal(3, progress.Values[^1].TotalVisionBatches);
    }

    [Fact]
    public async Task ResizesImagesAndPreservesEvidenceSessionAndTimestampMetadata()
    {
        var client = new FakeVisionModelClient();
        var provider = new VisionGameplayAnalysisProvider(
            client,
            new FrameDifferenceEngine(),
            new GameplayFrameSelectorOptions { MaximumVisionImageDimension = 128 });
        await using var session = await provider.StartAnalysisAsync(CreateContext());
        var sourceFrame = CreateFrame(25, 0, 256, 128);

        await session.AnalyzeFrameAsync(sourceFrame);

        var submittedFrame = Assert.Single(Assert.Single(client.Requests).Frames);
        Assert.Equal(128, submittedFrame.Width);
        Assert.Equal(64, submittedFrame.Height);
        Assert.Equal(256, submittedFrame.OriginalWidth);
        Assert.Equal(128, submittedFrame.OriginalHeight);
        Assert.Equal(sourceFrame.EvidenceId, submittedFrame.EvidenceId);
        Assert.Equal(sourceFrame.SessionId, submittedFrame.SessionId);
        Assert.Equal(sourceFrame.RecordingOffset, submittedFrame.RecordingOffset);
        Assert.Equal(sourceFrame.CapturedAtUtc, submittedFrame.CapturedAtUtc);
        Assert.NotEqual(sourceFrame.EncodedImage.ToArray(), submittedFrame.EncodedImage.ToArray());
    }

    [Fact]
    public async Task CompleteAnalyzesAndReturnsTheFinalUnselectedContext()
    {
        var client = new FakeVisionModelClient
        {
            Responses = new Queue<VisionModelResponse>(
            [
                new VisionModelResponse([]),
                new VisionModelResponse(
                [
                    new VisionModelEvent(
                        "A static scene is visible.",
                        nameof(GameplayObservationCategory.Other),
                        0,
                        1,
                        "The scene remains visually unchanged.",
                        0.6,
                        "No player action can be inferred.")
                ])
            ])
        };
        await using var session = await CreateProvider(client).StartAnalysisAsync(CreateContext());
        await session.AnalyzeFrameAsync(CreateFrame(0, 0));
        await session.AnalyzeFrameAsync(CreateFrame(0, 1));

        var proposal = Assert.Single(await session.CompleteAsync());

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(TimeSpan.Zero, proposal.RecordingOffset);
        Assert.Contains("to 00:00:01", proposal.Description);
        Assert.Empty(await session.CompleteAsync());
    }

    [Fact]
    public async Task RejectsInvalidFrameReferencesAndMissingVisibleEvidence()
    {
        var client = new FakeVisionModelClient
        {
            Response = new VisionModelResponse(
            [
                new VisionModelEvent(
                    "Unfounded event",
                    nameof(GameplayObservationCategory.Other),
                    0,
                    2,
                    "",
                    0.5,
                    "")
            ])
        };
        await using var session = await CreateProvider(client).StartAnalysisAsync(CreateContext());

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            session.AnalyzeFrameAsync(CreateFrame(0, 0)));
    }

    [Fact]
    public async Task RejectsFramesFromAnotherEvidenceSessionOrOutOfOrder()
    {
        await using var evidenceSession = await CreateProvider(new FakeVisionModelClient())
            .StartAnalysisAsync(CreateContext());
        await evidenceSession.AnalyzeFrameAsync(CreateFrame(0, 2));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            evidenceSession.AnalyzeFrameAsync(CreateFrame(0, 3) with { EvidenceId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            evidenceSession.AnalyzeFrameAsync(CreateFrame(0, 3) with { SessionId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            evidenceSession.AnalyzeFrameAsync(CreateFrame(0, 1)));
    }

    [Fact]
    public async Task CancellationIsPassedThroughToTheVisionClient()
    {
        var client = new FakeVisionModelClient { WaitForCancellation = true };
        await using var session = await CreateProvider(client).StartAnalysisAsync(CreateContext());
        using var cancellation = new CancellationTokenSource();

        var analysis = session.AnalyzeFrameAsync(CreateFrame(0, 0), cancellation.Token);
        await client.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => analysis);
    }

    [Fact]
    public async Task SeparateSessionsRemainAssociatedWithTheirOwnEvidenceAndSessionIds()
    {
        var client = new FakeVisionModelClient();
        var provider = CreateProvider(client);
        await using var firstSession = await provider.StartAnalysisAsync(CreateContext());
        var secondContext = CreateContext() with
        {
            Evidence = CreateContext().Evidence with
            {
                Id = Guid.NewGuid(),
                SessionId = Guid.NewGuid()
            }
        };
        await using var secondSession = await provider.StartAnalysisAsync(secondContext);

        await firstSession.AnalyzeFrameAsync(CreateFrame(0, 0));
        var secondEvidence = secondContext.Evidence;
        await secondSession.AnalyzeFrameAsync(CreateFrame(0, 0) with
        {
            EvidenceId = secondEvidence.Id,
            SessionId = secondEvidence.SessionId
        });

        Assert.Equal(EvidenceId, client.Requests[0].EvidenceId);
        Assert.Equal(SessionId, client.Requests[0].SessionId);
        Assert.Equal(secondEvidence.Id, client.Requests[1].EvidenceId);
        Assert.Equal(secondEvidence.SessionId, client.Requests[1].SessionId);
    }

    private static VisionGameplayAnalysisProvider CreateProvider(FakeVisionModelClient client) =>
        new(client, new FrameDifferenceEngine());

    private static GameplayAnalysisContext CreateContext() =>
        new(
            new EvidenceRecord(
                EvidenceId,
                "recording.mp4",
                "recording.mp4",
                "test recording",
                CapturedAtUtc,
                CapturedAtUtc,
                null)
            {
                SessionId = SessionId
            },
            "Roblox",
            TimeSpan.FromMilliseconds(250));

    private static GameplayFrame CreateFrame(byte intensity, int second, int width = 2, int height = 2)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (var index = 0; index < width * height; index++)
        {
            var pixelOffset = index * 4;
            pixels[pixelOffset] = intensity;
            pixels[pixelOffset + 1] = intensity;
            pixels[pixelOffset + 2] = intensity;
            pixels[pixelOffset + 3] = byte.MaxValue;
        }

        var image = PngEncoder.EncodeToByteArray(
            pixels,
            width,
            height,
            ColorComponents.RedGreenBlueAlpha);
        var offset = TimeSpan.FromSeconds(second);
        return new GameplayFrame(
            EvidenceId,
            SessionId,
            offset,
            CapturedAtUtc.Add(offset),
            width,
            height,
            "image/png",
            image);
    }

    private sealed class FakeVisionModelClient : IVisionModelClient
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public VisionModelResponse Response { get; init; } = new([]);
        public Queue<VisionModelResponse>? Responses { get; init; }
        public bool WaitForCancellation { get; init; }
        public TaskCompletionSource RequestStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<VisionModelRequest> Requests { get; } = [];

        public Task RefreshAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async Task<VisionModelResponse> AnalyzeFramesAsync(
            VisionModelRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            RequestStarted.TrySetResult();
            if (WaitForCancellation)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return Responses is { Count: > 0 } ? Responses.Dequeue() : Response;
        }

    }

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];

        public void Report(T value) => Values.Add(value);
    }
}
