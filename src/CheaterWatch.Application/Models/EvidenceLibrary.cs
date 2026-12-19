using CheaterWatch.Core.Models;

namespace CheaterWatch.Application.Models;

public sealed record EvidenceLibrary(
    IReadOnlyList<EvidenceRecord> Records,
    bool ShowFullPaths);
