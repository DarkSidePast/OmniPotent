namespace CheaterWatch.Core.Models;

public enum SessionHistoryStatusFilter
{
    All,
    Active,
    Completed,
    Monitored,
    Recorded
}

public sealed record SessionHistoryQuery(
    string? SearchText,
    string? Game,
    SessionHistoryStatusFilter Status,
    int Limit,
    int Offset);

public sealed record SessionHistoryEntry(
    SessionRecord Session,
    long EvidenceCount,
    long RecordingCount,
    long ObservationCount)
{
    public bool IsActive => Session.EndedAtUtc is null;
    public bool IsMonitored => Session.DetectionSource != SessionDetectionSources.Manual;
    public bool IsRecorded => RecordingCount > 0;
}

public sealed record SessionHistoryPage(
    IReadOnlyList<SessionHistoryEntry> Entries,
    long TotalCount);

public static class SessionDetectionSources
{
    public const string Manual = "Manual";
    public const string WindowsProcessMonitoring = "Windows process monitoring";
}

public static class EvidenceSources
{
    public const string AutomaticGameWindowRecording = "Automatic game-window recording";
}
