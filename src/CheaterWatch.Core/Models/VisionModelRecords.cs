namespace CheaterWatch.Core.Models;

public sealed record VisionModelFrame(
    Guid EvidenceId,
    Guid SessionId,
    TimeSpan RecordingOffset,
    DateTimeOffset CapturedAtUtc,
    string MediaType,
    ReadOnlyMemory<byte> EncodedImage)
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int OriginalWidth { get; init; }
    public int OriginalHeight { get; init; }
}

public sealed record VisionModelRequest(
    Guid EvidenceId,
    Guid SessionId,
    string Game,
    IReadOnlyList<VisionModelFrame> Frames);

public sealed record VisionModelEvent(
    string? Description,
    string? Category,
    int StartFrameIndex,
    int EndFrameIndex,
    string? VisibleEvidence,
    double Confidence,
    string? UncertaintyNotes);

public sealed record VisionModelImageMetrics(
    int OriginalWidth,
    int OriginalHeight,
    int Width,
    int Height,
    int EncodedBytes);

public sealed record VisionModelRequestProgress(
    int Attempt,
    int MaximumAttempts,
    long RequestPayloadBytes,
    IReadOnlyList<VisionModelImageMetrics> Images,
    TimeSpan Elapsed);

public sealed record VisionModelRequestMetrics(
    IReadOnlyList<VisionModelImageMetrics> Images,
    long RequestPayloadBytes,
    TimeSpan RequestDuration,
    TimeSpan? ModelInferenceDuration,
    TimeSpan? TokenGenerationDuration,
    int? PromptTokens,
    int? GeneratedTokens,
    int Attempts);

public sealed record VisionModelResponse(
    IReadOnlyList<VisionModelEvent>? Events,
    VisionModelRequestMetrics? Metrics = null);

public sealed class VisionModelRequestTimeoutException(
    string message,
    VisionModelRequestMetrics metrics) : TimeoutException(message)
{
    public VisionModelRequestMetrics Metrics { get; } = metrics;
}
