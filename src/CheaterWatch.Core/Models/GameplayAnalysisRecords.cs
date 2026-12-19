namespace CheaterWatch.Core.Models;

public enum GameplayAnalysisStatus
{
    Running,
    Completed,
    Failed,
    Cancelled
}

public enum GameplayObservationCategory
{
    UnusualVisualPattern,
    PotentialTrackingBehavior,
    CameraMovement,
    RepeatedVisualPattern,
    ContextualInconsistency,
    Other
}

public enum ObservationReviewStatus
{
    NeedsReview,
    Confirmed,
    Dismissed,
    InsufficientEvidence,
    Contradicted
}

public sealed record GameplayFrame(
    Guid EvidenceId,
    Guid? SessionId,
    TimeSpan RecordingOffset,
    DateTimeOffset CapturedAtUtc,
    int Width,
    int Height,
    string MediaType,
    ReadOnlyMemory<byte> EncodedImage);

public sealed record GameplayObservationProposal(
    GameplayObservationCategory Category,
    string Description,
    double? ModelConfidence,
    TimeSpan? RecordingOffset = null);

public sealed record GameplayAnalysisContext(
    EvidenceRecord Evidence,
    string Game,
    TimeSpan FrameSampleInterval)
{
    public IProgress<GameplayAnalysisProgress>? Progress { get; init; }
}

public sealed record GameplayAnalysisRun(
    Guid Id,
    Guid EvidenceId,
    Guid? SessionId,
    string EvidenceSha256,
    string ProviderId,
    string ModelId,
    GameplayAnalysisStatus Status,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string? Error)
{
    public bool IsAiProvider { get; init; }
}

public sealed record GameplayObservation(
    Guid Id,
    Guid AnalysisRunId,
    Guid EvidenceId,
    Guid? SessionId,
    string EvidenceFileName,
    TimeSpan RecordingOffset,
    DateTimeOffset ObservedAtUtc,
    GameplayObservationCategory Category,
    string Description,
    double? ModelConfidence,
    string ProviderId,
    string ModelId,
    GameplayAnalysisStatus AnalysisStatus,
    ObservationReviewStatus ReviewStatus)
{
    public DateTimeOffset? ReviewStatusChangedAtUtc { get; init; }
    public bool IsAiProvider { get; init; }
}

public sealed record GameplayAnalysisMetrics(
    long TotalClaims,
    long EvidenceSupportedClaims,
    long UserDismissedClaims,
    long ClaimsLackingSufficientEvidence,
    long ContradictedClaims,
    long ClaimsAwaitingReview,
    long ClaimsWithIntegrityMetadata,
    double? AverageReportedConfidence,
    long HighConfidenceUnconfirmedClaims,
    long HighConfidenceAdverseReviews,
    long DuplicateConclusionGroups,
    long RepeatedUnsupportedConclusionGroups)
{
    public long ReviewedClaims =>
        EvidenceSupportedClaims + UserDismissedClaims +
        ClaimsLackingSufficientEvidence + ContradictedClaims;

    public double? HumanConfirmationShare =>
        ReviewedClaims == 0 ? null : (double)EvidenceSupportedClaims / ReviewedClaims;

    public double? UserDismissalShare =>
        ReviewedClaims == 0 ? null : (double)UserDismissedClaims / ReviewedClaims;
}

public sealed record GameplayAnalysisProgress(
    int FramesProcessed,
    TimeSpan LastRecordingOffset,
    int CompletedVisionBatches = 0,
    int? TotalVisionBatches = null,
    int? CurrentVisionBatchNumber = null,
    int? CurrentVisionBatchCount = null,
    VisionModelRequestProgress? CurrentVisionRequest = null,
    VisionModelRequestMetrics? LastVisionRequest = null);

public sealed record GameplayAnalysisCapability(
    bool IsEnabled,
    bool IsAvailable,
    string Message,
    string? ProviderId,
    string? ModelId);

public sealed record GameplayAnalysisResult(
    GameplayAnalysisStatus? Status,
    string Message,
    Guid? AnalysisRunId,
    int ObservationCount);
