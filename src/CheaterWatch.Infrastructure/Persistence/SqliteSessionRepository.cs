using System.Globalization;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using Microsoft.Data.Sqlite;

namespace CheaterWatch.Infrastructure.Persistence;

public sealed class SqliteSessionRepository(SqliteDatabase database) :
    ISessionRepository,
    ISessionHistoryRepository
{
    public Task<IReadOnlyList<SessionRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(openOnly: false, cancellationToken);

    public Task<IReadOnlyList<SessionRecord>> GetOpenAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(openOnly: true, cancellationToken);

    public async Task<IReadOnlyList<SessionRecord>> GetRecentWithCurrentAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH RecentSessions AS (
                SELECT Id, Game, ExternalSessionId, StartedAtUtc, EndedAtUtc, DetectionSource
                FROM Sessions
                ORDER BY StartedAtUtc DESC, Id
                LIMIT $limit
            ),
            CurrentSession AS (
                SELECT Id, Game, ExternalSessionId, StartedAtUtc, EndedAtUtc, DetectionSource
                FROM Sessions
                WHERE EndedAtUtc IS NULL
                ORDER BY StartedAtUtc DESC, Id
                LIMIT 1
            )
            SELECT Id, Game, ExternalSessionId, StartedAtUtc, EndedAtUtc, DetectionSource
            FROM RecentSessions
            UNION
            SELECT Id, Game, ExternalSessionId, StartedAtUtc, EndedAtUtc, DetectionSource
            FROM CurrentSession
            ORDER BY StartedAtUtc DESC, Id;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadSessionsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SessionHistoryPage> GetPageAsync(
        SessionHistoryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "Page size must be between 1 and 100.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(query.Offset);
        if (!Enum.IsDefined(query.Status))
        {
            throw new ArgumentOutOfRangeException(nameof(query), "The session status filter is invalid.");
        }

        var search = string.IsNullOrWhiteSpace(query.SearchText)
            ? null
            : $"%{EscapeLike(query.SearchText.Trim())}%";
        var game = string.IsNullOrWhiteSpace(query.Game)
            ? null
            : query.Game.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"""
            SELECT COUNT(*)
            FROM Sessions s
            {HistoryFilterSql};
            """;
        AddHistoryFilterParameters(countCommand, query.Status, search, game);
        var totalCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT s.Id, s.Game, s.ExternalSessionId, s.StartedAtUtc, s.EndedAtUtc, s.DetectionSource,
                   (SELECT COUNT(*) FROM EvidenceRecords e WHERE e.SessionId = s.Id),
                   (SELECT COUNT(*)
                    FROM EvidenceRecords e
                    WHERE e.SessionId = s.Id AND e.Source = $recordingSource),
                   (SELECT COUNT(*)
                    FROM EvidenceRecords e
                    JOIN Observations o ON o.EvidenceId = e.Id
                    WHERE e.SessionId = s.Id AND o.AnalysisRunId IS NOT NULL)
            FROM Sessions s
            {HistoryFilterSql}
            ORDER BY s.StartedAtUtc DESC, s.Id
            LIMIT $limit OFFSET $offset;
            """;
        AddHistoryFilterParameters(command, query.Status, search, game);
        command.Parameters.AddWithValue("$limit", query.Limit);
        command.Parameters.AddWithValue("$offset", query.Offset);

        var entries = new List<SessionHistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(new SessionHistoryEntry(
                ReadSession(reader),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8)));
        }

        return new SessionHistoryPage(entries, totalCount);
    }

    public async Task AddAsync(SessionRecord session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Id == Guid.Empty ||
            string.IsNullOrWhiteSpace(session.Game) ||
            string.IsNullOrWhiteSpace(session.DetectionSource))
        {
            throw new ArgumentException("Session ID, game, and detection source are required.", nameof(session));
        }

        if (session.EndedAtUtc < session.StartedAtUtc)
        {
            throw new ArgumentException("A session cannot end before it starts.", nameof(session));
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO Sessions
                (Id, Game, ExternalSessionId, StartedAtUtc, EndedAtUtc, DetectionSource)
            VALUES
                ($id, $game, $externalSessionId, $startedAtUtc, $endedAtUtc, $detectionSource);
            """;
        command.Parameters.AddWithValue("$id", session.Id.ToString("D"));
        command.Parameters.AddWithValue("$game", session.Game);
        command.Parameters.AddWithValue("$externalSessionId", (object?)session.ExternalSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$startedAtUtc", FormatDate(session.StartedAtUtc));
        command.Parameters.AddWithValue(
            "$endedAtUtc",
            session.EndedAtUtc is { } endedAtUtc ? FormatDate(endedAtUtc) : DBNull.Value);
        command.Parameters.AddWithValue("$detectionSource", session.DetectionSource);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> EndAsync(
        Guid sessionId,
        DateTimeOffset endedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("A session ID is required.", nameof(sessionId));
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Sessions
            SET EndedAtUtc = $endedAtUtc
            WHERE Id = $id AND EndedAtUtc IS NULL AND StartedAtUtc <= $endedAtUtc;
            """;
        command.Parameters.AddWithValue("$id", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$endedAtUtc", FormatDate(endedAtUtc));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private async Task<IReadOnlyList<SessionRecord>> ReadAsync(
        bool openOnly,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = openOnly
            ? """
              SELECT Id, Game, ExternalSessionId, StartedAtUtc, EndedAtUtc, DetectionSource
              FROM Sessions
              WHERE EndedAtUtc IS NULL
              ORDER BY StartedAtUtc, Id;
              """
            : """
              SELECT Id, Game, ExternalSessionId, StartedAtUtc, EndedAtUtc, DetectionSource
              FROM Sessions
              ORDER BY StartedAtUtc DESC, Id;
              """;

        return await ReadSessionsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<SessionRecord>> ReadSessionsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var sessions = new List<SessionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sessions.Add(ReadSession(reader));
        }

        return sessions;
    }

    private static SessionRecord ReadSession(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            ParseDate(reader.GetString(3)),
            reader.IsDBNull(4) ? null : ParseDate(reader.GetString(4)))
        {
            DetectionSource = reader.GetString(5)
        };

    private static readonly string HistoryFilterSql =
        """
        WHERE ($game IS NULL OR lower(replace(s.Game, ' ', '')) = $game)
            AND ($search IS NULL OR
                s.Game LIKE $search ESCAPE '\' OR
                s.DetectionSource LIKE $search ESCAPE '\' OR
                s.ExternalSessionId LIKE $search ESCAPE '\' OR
                s.Id LIKE $search ESCAPE '\')
            AND (
                $status = 'All' OR
                ($status = 'Active' AND s.EndedAtUtc IS NULL) OR
                ($status = 'Completed' AND s.EndedAtUtc IS NOT NULL) OR
                ($status = 'Monitored' AND s.DetectionSource <> $manualSource) OR
                ($status = 'Recorded' AND EXISTS (
                    SELECT 1
                    FROM EvidenceRecords e
                    WHERE e.SessionId = s.Id AND e.Source = $recordingSource))
            )
        """;

    private static void AddHistoryFilterParameters(
        SqliteCommand command,
        SessionHistoryStatusFilter status,
        string? search,
        string? game)
    {
        command.Parameters.AddWithValue("$status", status.ToString());
        command.Parameters.AddWithValue("$manualSource", SessionDetectionSources.Manual);
        command.Parameters.AddWithValue(
            "$recordingSource",
            EvidenceSources.AutomaticGameWindowRecording);
        command.Parameters.AddWithValue("$search", (object?)search ?? DBNull.Value);
        command.Parameters.AddWithValue("$game", (object?)game ?? DBNull.Value);
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
