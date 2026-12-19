namespace CheaterWatch.Core.Models;

public enum EvidenceFileType
{
    All,
    Image,
    Video,
    Other
}

public sealed record EvidencePageQuery(
    string? SearchText,
    EvidenceFileType FileType,
    Guid? SessionId,
    int Limit,
    int Offset);

public sealed record EvidencePageEntry(
    EvidenceRecord Evidence,
    SessionRecord? Session,
    long ObservationCount)
{
    public EvidenceFileType FileType => EvidenceFileTypes.FromFileName(Evidence.FileName);
}

public sealed record EvidencePage(
    IReadOnlyList<EvidencePageEntry> Entries,
    long TotalCount);

public static class EvidenceFileTypes
{
    public static EvidenceFileType FromFileName(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        if (ImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return EvidenceFileType.Image;
        }

        return VideoExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)
            ? EvidenceFileType.Video
            : EvidenceFileType.Other;
    }

    public static bool IsPreviewImage(string fileName) =>
        ImageExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);

    public static bool IsPreviewVideo(string fileName) =>
        string.Equals(Path.GetExtension(fileName), ".mp4", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] ImageExtensions =
        [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff"];

    private static readonly string[] VideoExtensions =
        [".mp4", ".wmv", ".avi", ".mov", ".mkv"];
}
