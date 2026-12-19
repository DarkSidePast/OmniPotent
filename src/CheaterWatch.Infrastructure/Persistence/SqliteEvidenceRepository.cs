using System.Globalization;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using Microsoft.Data.Sqlite;

namespace CheaterWatch.Infrastructure.Persistence;

public sealed class SqliteEvidenceRepository(SqliteDatabase database) : IEvidenceRepository
{
    public async Task<IReadOnlyList<EvidenceRecord>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, FileName, FilePath, Source, CapturedAtUtc, AddedAtUtc, Description,
                   SessionId, Sha256, FileSizeBytes, DurationSeconds
            FROM EvidenceRecords
            ORDER BY AddedAtUtc DESC, Id;
            """;

        return await ReadEvidenceAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EvidenceRecord>> GetRecentAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, FileName, FilePath, Source, CapturedAtUtc, AddedAtUtc, Description,
                   SessionId, Sha256, FileSizeBytes, DurationSeconds
            FROM EvidenceRecords
            ORDER BY AddedAtUtc DESC, Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadEvidenceAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<EvidencePage> GetPageAsync(
        EvidencePageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "Page size must be between 1 and 100.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(query.Offset);
        if (!Enum.IsDefined(query.FileType) || query.SessionId == Guid.Empty)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "The evidence filter is invalid.");
        }

        var search = string.IsNullOrWhiteSpace(query.SearchText)
            ? null
            : $"%{EscapeLike(query.SearchText.Trim())}%";
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"""
            SELECT COUNT(*)
            FROM EvidenceRecords e
            LEFT JOIN Sessions s ON s.Id = e.SessionId
            {EvidenceFilterSql};
            """;
        AddFilterParameters(countCommand, query, search);
        var totalCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT e.Id, e.FileName, e.FilePath, e.Source, e.CapturedAtUtc, e.AddedAtUtc, e.Description,
                   e.SessionId, e.Sha256, e.FileSizeBytes, e.DurationSeconds,
                   s.Id, s.Game, s.ExternalSessionId, s.StartedAtUtc, s.EndedAtUtc, s.DetectionSource,
                   (SELECT COUNT(*)
                    FROM Observations o
                    WHERE o.EvidenceId = e.Id AND o.AnalysisRunId IS NOT NULL)
            FROM EvidenceRecords e
            LEFT JOIN Sessions s ON s.Id = e.SessionId
            {EvidenceFilterSql}
            ORDER BY e.AddedAtUtc DESC, e.Id
            LIMIT $limit OFFSET $offset;
            """;
        AddFilterParameters(command, query, search);
        command.Parameters.AddWithValue("$limit", query.Limit);
        command.Parameters.AddWithValue("$offset", query.Offset);

        var entries = new List<EvidencePageEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            SessionRecord? session = reader.IsDBNull(11)
                ? null
                : new SessionRecord(
                    Guid.Parse(reader.GetString(11)),
                    reader.GetString(12),
                    reader.IsDBNull(13) ? null : reader.GetString(13),
                    ParseDate(reader.GetString(14)),
                    reader.IsDBNull(15) ? null : ParseDate(reader.GetString(15)))
                {
                    DetectionSource = reader.GetString(16)
                };
            entries.Add(new EvidencePageEntry(
                ReadEvidenceRecord(reader),
                session,
                reader.GetInt64(17)));
        }

        return new EvidencePage(entries, totalCount);
    }

    public async Task<IReadOnlyList<EvidenceRecord>> GetBySessionIdAsync(
        Guid sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("A session ID is required.", nameof(sessionId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, FileName, FilePath, Source, CapturedAtUtc, AddedAtUtc, Description,
                   SessionId, Sha256, FileSizeBytes, DurationSeconds
            FROM EvidenceRecords
            WHERE SessionId = $sessionId
            ORDER BY AddedAtUtc DESC, Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadEvidenceAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<EvidenceRecord>> ReadEvidenceAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var evidence = new List<EvidenceRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            evidence.Add(ReadEvidenceRecord(reader));
        }

        return evidence;
    }

    public async Task AddAsync(EvidenceRecord evidence, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.Id == Guid.Empty)
        {
            throw new ArgumentException("Evidence must have a non-empty ID.", nameof(evidence));
        }

        if (string.IsNullOrWhiteSpace(evidence.FileName) ||
            string.IsNullOrWhiteSpace(evidence.FilePath) ||
            string.IsNullOrWhiteSpace(evidence.Source))
        {
            throw new ArgumentException("Evidence filename, path, and source are required.", nameof(evidence));
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO EvidenceRecords
                (Id, FileName, FilePath, Source, CapturedAtUtc, AddedAtUtc, Description,
                 SessionId, Sha256, FileSizeBytes, DurationSeconds)
            VALUES
                ($id, $fileName, $filePath, $source, $capturedAtUtc, $addedAtUtc, $description,
                 $sessionId, $sha256, $fileSizeBytes, $durationSeconds);
            """;
        command.Parameters.AddWithValue("$id", evidence.Id.ToString("D"));
        command.Parameters.AddWithValue("$fileName", evidence.FileName);
        command.Parameters.AddWithValue("$filePath", evidence.FilePath);
        command.Parameters.AddWithValue("$source", evidence.Source);
        command.Parameters.AddWithValue("$capturedAtUtc", FormatDate(evidence.CapturedAtUtc));
        command.Parameters.AddWithValue("$addedAtUtc", FormatDate(evidence.AddedAtUtc));
        command.Parameters.AddWithValue("$description", (object?)evidence.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$sessionId", (object?)evidence.SessionId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$sha256", (object?)evidence.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$fileSizeBytes", (object?)evidence.FileSizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$durationSeconds", (object?)evidence.DurationSeconds ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static EvidenceRecord ReadEvidenceRecord(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            ParseDate(reader.GetString(4)),
            ParseDate(reader.GetString(5)),
            reader.IsDBNull(6) ? null : reader.GetString(6))
        {
            SessionId = reader.IsDBNull(7) ? null : Guid.Parse(reader.GetString(7)),
            Sha256 = reader.IsDBNull(8) ? null : reader.GetString(8),
            FileSizeBytes = reader.IsDBNull(9) ? null : reader.GetInt64(9),
            DurationSeconds = reader.IsDBNull(10) ? null : reader.GetDouble(10)
        };

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static readonly string EvidenceFilterSql =
        """
        WHERE ($sessionId IS NULL OR e.SessionId = $sessionId)
            AND ($search IS NULL OR
                e.FileName LIKE $search ESCAPE '\' OR
                e.Id LIKE $search ESCAPE '\' OR
                e.Source LIKE $search ESCAPE '\' OR
                e.Description LIKE $search ESCAPE '\' OR
                e.Sha256 LIKE $search ESCAPE '\' OR
                e.SessionId LIKE $search ESCAPE '\' OR
                s.Game LIKE $search ESCAPE '\' OR
                s.ExternalSessionId LIKE $search ESCAPE '\')
            AND (
                $fileType = 'All' OR
                ($fileType = 'Image' AND (
                    lower(e.FileName) GLOB '*.png' OR lower(e.FileName) GLOB '*.jpg' OR
                    lower(e.FileName) GLOB '*.jpeg' OR lower(e.FileName) GLOB '*.bmp' OR
                    lower(e.FileName) GLOB '*.gif' OR lower(e.FileName) GLOB '*.tif' OR
                    lower(e.FileName) GLOB '*.tiff')) OR
                ($fileType = 'Video' AND (
                    lower(e.FileName) GLOB '*.mp4' OR lower(e.FileName) GLOB '*.wmv' OR
                    lower(e.FileName) GLOB '*.avi' OR lower(e.FileName) GLOB '*.mov' OR
                    lower(e.FileName) GLOB '*.mkv')) OR
                ($fileType = 'Other' AND NOT (
                    lower(e.FileName) GLOB '*.png' OR lower(e.FileName) GLOB '*.jpg' OR
                    lower(e.FileName) GLOB '*.jpeg' OR lower(e.FileName) GLOB '*.bmp' OR
                    lower(e.FileName) GLOB '*.gif' OR lower(e.FileName) GLOB '*.tif' OR
                    lower(e.FileName) GLOB '*.tiff' OR lower(e.FileName) GLOB '*.mp4' OR
                    lower(e.FileName) GLOB '*.wmv' OR lower(e.FileName) GLOB '*.avi' OR
                    lower(e.FileName) GLOB '*.mov' OR lower(e.FileName) GLOB '*.mkv'))
            )
        """;

    private static void AddFilterParameters(
        SqliteCommand command,
        EvidencePageQuery query,
        string? search)
    {
        command.Parameters.AddWithValue("$sessionId", (object?)query.SessionId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$search", (object?)search ?? DBNull.Value);
        command.Parameters.AddWithValue("$fileType", query.FileType.ToString());
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
