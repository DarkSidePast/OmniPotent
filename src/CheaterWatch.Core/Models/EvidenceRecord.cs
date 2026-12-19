namespace CheaterWatch.Core.Models;

public sealed record EvidenceRecord(
    Guid Id,
    string FileName,
    string FilePath,
    string Source,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset AddedAtUtc,
    string? Description)
{
    public Guid? SessionId { get; init; }
    public string? Sha256 { get; init; }
    public long? FileSizeBytes { get; init; }
    public double? DurationSeconds { get; init; }
    public bool HasSession => SessionId.HasValue;
    public bool HasSha256 => !string.IsNullOrEmpty(Sha256);
}
