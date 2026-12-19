using CheaterWatch.Core.Models;

namespace CheaterWatch.Application.Models;

public sealed record EvidenceSessionFilterOption(Guid? SessionId, string Label);

public sealed record EvidenceLibraryPage(
    EvidencePage Page,
    IReadOnlyList<EvidenceSessionFilterOption> SessionFilters,
    bool ShowFullPaths);

public sealed record EvidenceDetails(
    EvidencePageEntry Entry,
    IReadOnlyList<GameplayObservation> Observations,
    TimeSpan? SessionOffset,
    bool HasMoreObservations);
