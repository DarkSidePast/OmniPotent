using CheaterWatch.Core.Models;

namespace CheaterWatch.Application.Models;

public sealed record WorkspaceDashboard(
    WorkspaceOverview Overview,
    SessionRecord? CurrentSession,
    IReadOnlyList<SessionRecord> RecentSessions,
    IReadOnlyList<EvidenceRecord> RecentEvidence,
    IReadOnlyList<GameplayObservation> RecentObservations);
