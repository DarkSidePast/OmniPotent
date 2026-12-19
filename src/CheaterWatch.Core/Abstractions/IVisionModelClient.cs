using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

public interface IVisionModelClient
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }

    Task RefreshAvailabilityAsync(CancellationToken cancellationToken = default);

    Task<VisionModelResponse> AnalyzeFramesAsync(
        VisionModelRequest request,
        CancellationToken cancellationToken = default);

    Task<VisionModelResponse> AnalyzeFramesAsync(
        VisionModelRequest request,
        IProgress<VisionModelRequestProgress>? progress,
        CancellationToken cancellationToken = default) =>
        AnalyzeFramesAsync(request, cancellationToken);
}
