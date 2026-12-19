namespace CheaterWatch.Core.Models;

public sealed record WorkspaceOverview(
    long EvidenceCount,
    long SessionCount,
    long ObservationCount)
{
    public long ActiveClaimCount { get; init; }
}
