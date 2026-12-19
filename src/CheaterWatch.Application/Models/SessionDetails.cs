using System.Globalization;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application.Models;

public sealed record SessionTimelineEntry(
    DateTimeOffset TimestampUtc,
    string Title,
    string Description,
    Guid? EvidenceId = null);

public sealed record SessionDetails(
    SessionHistoryEntry Entry,
    IReadOnlyList<EvidenceRecord> Evidence,
    IReadOnlyList<GameplayObservation> Observations,
    IReadOnlyList<SessionTimelineEntry> Timeline,
    string DurationText,
    bool HasMoreEvidence,
    bool HasMoreObservations);
