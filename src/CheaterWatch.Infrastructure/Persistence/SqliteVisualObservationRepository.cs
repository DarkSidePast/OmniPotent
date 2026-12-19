using System.Globalization;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using Microsoft.Data.Sqlite;

namespace CheaterWatch.Infrastructure.Persistence;

public sealed class SqliteVisualObservationRepository(SqliteDatabase database) : IVisualObservationRepository
{
    public async Task<Guid?> TryStartAnalysisAsync(
        GameplayAnalysisRun analysisRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analysisRun);
        if (analysisRun.Id == Guid.Empty ||
            analysisRun.EvidenceId == Guid.Empty ||
            analysisRun.SessionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(analysisRun.EvidenceSha256) ||
            string.IsNullOrWhiteSpace(analysisRun.ProviderId) ||
            string.IsNullOrWhiteSpace(analysisRun.ModelId) ||
            analysisRun.Status != GameplayAnalysisStatus.Running)
        {
            throw new ArgumentException("The analysis run metadata is incomplete or invalid.", nameof(analysisRun));
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO AnalysisRuns
                (Id, EvidenceId, SessionId, EvidenceSha256, ProviderId, ModelId, Status, StartedAtUtc, IsAiProvider)
            VALUES
                ($id, $evidenceId, $sessionId, $evidenceSha256, $providerId, $modelId, 'Running', $startedAtUtc, $isAiProvider)
            ON CONFLICT (EvidenceId, ProviderId, ModelId) DO UPDATE SET
                EvidenceSha256 = excluded.EvidenceSha256,
                IsAiProvider = excluded.IsAiProvider,
                Status = 'Running',
                StartedAtUtc = excluded.StartedAtUtc,
                CompletedAtUtc = NULL,
                Error = NULL
            WHERE AnalysisRuns.Status IN ('Failed', 'Cancelled')
            RETURNING Id;
            """;
        command.Parameters.AddWithValue("$id", analysisRun.Id.ToString("D"));
        command.Parameters.AddWithValue("$evidenceId", analysisRun.EvidenceId.ToString("D"));
        command.Parameters.AddWithValue(
            "$sessionId",
            (object?)analysisRun.SessionId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$evidenceSha256", analysisRun.EvidenceSha256);
        command.Parameters.AddWithValue("$providerId", analysisRun.ProviderId);
        command.Parameters.AddWithValue("$modelId", analysisRun.ModelId);
        command.Parameters.AddWithValue("$startedAtUtc", FormatDate(analysisRun.StartedAtUtc));
        command.Parameters.AddWithValue("$isAiProvider", analysisRun.IsAiProvider ? 1 : 0);
        var startedId = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return startedId is string id ? Guid.Parse(id) : null;
    }

    public async Task AddObservationsAsync(
        IReadOnlyCollection<GameplayObservation> observations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observations);
        if (observations.Count == 0)
        {
            return;
        }

        foreach (var observation in observations)
        {
            ValidateObservation(observation);
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var first = observations.First();
        if (observations.Any(item =>
            item.AnalysisRunId != first.AnalysisRunId ||
            item.EvidenceId != first.EvidenceId ||
            item.SessionId != first.SessionId ||
            item.ProviderId != first.ProviderId ||
            item.ModelId != first.ModelId ||
            item.EvidenceFileName != first.EvidenceFileName ||
            item.IsAiProvider != first.IsAiProvider))
        {
            throw new ArgumentException("An observation batch must belong to one analysis run.", nameof(observations));
        }

        await using var validationCommand = connection.CreateCommand();
        validationCommand.Transaction = transaction;
        validationCommand.CommandText =
            """
            SELECT EXISTS (
                SELECT 1
                FROM AnalysisRuns ar
                JOIN EvidenceRecords e ON e.Id = ar.EvidenceId
                WHERE ar.Id = $analysisRunId
                    AND ar.EvidenceId = $evidenceId
                    AND ar.SessionId IS $sessionId
                    AND ar.ProviderId = $providerId
                    AND ar.ModelId = $modelId
                    AND ar.IsAiProvider = $isAiProvider
                    AND ar.Status = 'Running'
                    AND e.FileName = $evidenceFileName
            );
            """;
        validationCommand.Parameters.AddWithValue("$analysisRunId", first.AnalysisRunId.ToString("D"));
        validationCommand.Parameters.AddWithValue("$evidenceId", first.EvidenceId.ToString("D"));
        validationCommand.Parameters.AddWithValue(
            "$sessionId",
            (object?)first.SessionId?.ToString("D") ?? DBNull.Value);
        validationCommand.Parameters.AddWithValue("$providerId", first.ProviderId);
        validationCommand.Parameters.AddWithValue("$modelId", first.ModelId);
        validationCommand.Parameters.AddWithValue("$isAiProvider", first.IsAiProvider ? 1 : 0);
        validationCommand.Parameters.AddWithValue("$evidenceFileName", first.EvidenceFileName);
        if (Convert.ToInt64(await validationCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
        {
            throw new InvalidOperationException("The observation does not match an active analysis run.");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            INSERT INTO Observations
                (Id, SessionId, Observation, ObservedAtUtc, EvidenceId, AnalysisRunId,
                 RecordingOffsetTicks, Category, Confidence, ProviderId, ModelId, ReviewStatus)
            SELECT
                $id, $sessionId, $observation, $observedAtUtc, $evidenceId, $analysisRunId,
                $recordingOffsetTicks, $category, $confidence, $providerId, $modelId, $reviewStatus
            WHERE NOT EXISTS (
                SELECT 1
                FROM Observations previous
                WHERE {FindingIdentityPredicate("previous")}
                    AND previous.ReviewStatus IN ('Dismissed', 'InsufficientEvidence', 'Contradicted')
            )
            ON CONFLICT DO NOTHING;
            """;

        var id = command.Parameters.Add("$id", SqliteType.Text);
        var sessionId = command.Parameters.Add("$sessionId", SqliteType.Text);
        var observationParameter = command.Parameters.Add("$observation", SqliteType.Text);
        var observedAtUtc = command.Parameters.Add("$observedAtUtc", SqliteType.Text);
        var evidenceId = command.Parameters.Add("$evidenceId", SqliteType.Text);
        var analysisRunId = command.Parameters.Add("$analysisRunId", SqliteType.Text);
        var recordingOffsetTicks = command.Parameters.Add("$recordingOffsetTicks", SqliteType.Integer);
        var category = command.Parameters.Add("$category", SqliteType.Text);
        var confidence = command.Parameters.Add("$confidence", SqliteType.Real);
        var providerId = command.Parameters.Add("$providerId", SqliteType.Text);
        var modelId = command.Parameters.Add("$modelId", SqliteType.Text);
        var reviewStatus = command.Parameters.Add("$reviewStatus", SqliteType.Text);

        foreach (var item in observations)
        {
            id.Value = item.Id.ToString("D");
            sessionId.Value = (object?)item.SessionId?.ToString("D") ?? DBNull.Value;
            observationParameter.Value = item.Description;
            observedAtUtc.Value = FormatDate(item.ObservedAtUtc);
            evidenceId.Value = item.EvidenceId.ToString("D");
            analysisRunId.Value = item.AnalysisRunId.ToString("D");
            recordingOffsetTicks.Value = item.RecordingOffset.Ticks;
            category.Value = item.Category.ToString();
            confidence.Value = (object?)item.ModelConfidence ?? DBNull.Value;
            providerId.Value = item.ProviderId;
            modelId.Value = item.ModelId;
            reviewStatus.Value = item.ReviewStatus.ToString();
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteAnalysisAsync(
        Guid analysisRunId,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await UpdateAnalysisStatusAsync(
            analysisRunId,
            GameplayAnalysisStatus.Completed,
            completedAtUtc,
            error: null,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task FailAnalysisAsync(
        Guid analysisRunId,
        DateTimeOffset completedAtUtc,
        string error,
        bool cancelled,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        await UpdateAnalysisStatusAsync(
            analysisRunId,
            cancelled ? GameplayAnalysisStatus.Cancelled : GameplayAnalysisStatus.Failed,
            completedAtUtc,
            error,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameplayObservation>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT o.Id, o.AnalysisRunId, o.EvidenceId, o.SessionId, e.FileName,
                   o.RecordingOffsetTicks, o.ObservedAtUtc, o.Category, o.Observation,
                   o.Confidence, o.ProviderId, o.ModelId, ar.Status, o.ReviewStatus,
                   o.ReviewStatusChangedAtUtc, ar.IsAiProvider
            FROM Observations o
            JOIN EvidenceRecords e ON e.Id = o.EvidenceId
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE o.AnalysisRunId IS NOT NULL
            ORDER BY o.ObservedAtUtc DESC, o.Id;
            """;

        return await ReadObservationsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameplayObservation>> GetActiveAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT o.Id, o.AnalysisRunId, o.EvidenceId, o.SessionId, e.FileName,
                   o.RecordingOffsetTicks, o.ObservedAtUtc, o.Category, o.Observation,
                   o.Confidence, o.ProviderId, o.ModelId, ar.Status, o.ReviewStatus,
                   o.ReviewStatusChangedAtUtc, ar.IsAiProvider
            FROM Observations o
            JOIN EvidenceRecords e ON e.Id = o.EvidenceId
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE o.AnalysisRunId IS NOT NULL
                AND o.ReviewStatus NOT IN ('Dismissed', 'InsufficientEvidence', 'Contradicted')
            ORDER BY o.ObservedAtUtc DESC, o.Id;
            """;

        return await ReadObservationsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameplayObservation>> GetRecentAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT o.Id, o.AnalysisRunId, o.EvidenceId, o.SessionId, e.FileName,
                   o.RecordingOffsetTicks, o.ObservedAtUtc, o.Category, o.Observation,
                   o.Confidence, o.ProviderId, o.ModelId, ar.Status, o.ReviewStatus,
                   o.ReviewStatusChangedAtUtc, ar.IsAiProvider
            FROM Observations o
            JOIN EvidenceRecords e ON e.Id = o.EvidenceId
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE o.AnalysisRunId IS NOT NULL
            ORDER BY o.ObservedAtUtc DESC, o.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadObservationsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameplayObservation>> GetActiveRecentAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT o.Id, o.AnalysisRunId, o.EvidenceId, o.SessionId, e.FileName,
                   o.RecordingOffsetTicks, o.ObservedAtUtc, o.Category, o.Observation,
                   o.Confidence, o.ProviderId, o.ModelId, ar.Status, o.ReviewStatus,
                   o.ReviewStatusChangedAtUtc, ar.IsAiProvider
            FROM Observations o
            JOIN EvidenceRecords e ON e.Id = o.EvidenceId
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE o.AnalysisRunId IS NOT NULL
                AND o.ReviewStatus NOT IN ('Dismissed', 'InsufficientEvidence', 'Contradicted')
            ORDER BY o.ObservedAtUtc DESC, o.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadObservationsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameplayObservation>> GetRecentReviewedAiAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT o.Id, o.AnalysisRunId, o.EvidenceId, o.SessionId, e.FileName,
                   o.RecordingOffsetTicks, o.ObservedAtUtc, o.Category, o.Observation,
                   o.Confidence, o.ProviderId, o.ModelId, ar.Status, o.ReviewStatus,
                   o.ReviewStatusChangedAtUtc, ar.IsAiProvider
            FROM Observations o
            JOIN EvidenceRecords e ON e.Id = o.EvidenceId
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE ar.IsAiProvider = 1
                AND o.ReviewStatus != 'NeedsReview'
            ORDER BY COALESCE(o.ReviewStatusChangedAtUtc, o.ObservedAtUtc) DESC, o.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadObservationsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameplayObservation>> GetBySessionIdAsync(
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
            SELECT o.Id, o.AnalysisRunId, o.EvidenceId, o.SessionId, e.FileName,
                   o.RecordingOffsetTicks, o.ObservedAtUtc, o.Category, o.Observation,
                   o.Confidence, o.ProviderId, o.ModelId, ar.Status, o.ReviewStatus,
                   o.ReviewStatusChangedAtUtc, ar.IsAiProvider
            FROM EvidenceRecords e
            JOIN Observations o ON o.EvidenceId = e.Id
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE e.SessionId = $sessionId
                AND o.SessionId = $sessionId
                AND o.AnalysisRunId IS NOT NULL
            ORDER BY o.ObservedAtUtc DESC, o.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadObservationsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameplayObservation>> GetByEvidenceIdAsync(
        Guid evidenceId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (evidenceId == Guid.Empty)
        {
            throw new ArgumentException("An evidence ID is required.", nameof(evidenceId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT o.Id, o.AnalysisRunId, o.EvidenceId, o.SessionId, e.FileName,
                   o.RecordingOffsetTicks, o.ObservedAtUtc, o.Category, o.Observation,
                   o.Confidence, o.ProviderId, o.ModelId, ar.Status, o.ReviewStatus,
                   o.ReviewStatusChangedAtUtc, ar.IsAiProvider
            FROM Observations o
            JOIN EvidenceRecords e ON e.Id = o.EvidenceId
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE o.EvidenceId = $evidenceId AND o.AnalysisRunId IS NOT NULL
            ORDER BY o.ObservedAtUtc DESC, o.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$evidenceId", evidenceId.ToString("D"));
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadObservationsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameplayObservation>> GetActiveByEvidenceIdAsync(
        Guid evidenceId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (evidenceId == Guid.Empty)
        {
            throw new ArgumentException("An evidence ID is required.", nameof(evidenceId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT o.Id, o.AnalysisRunId, o.EvidenceId, o.SessionId, e.FileName,
                   o.RecordingOffsetTicks, o.ObservedAtUtc, o.Category, o.Observation,
                   o.Confidence, o.ProviderId, o.ModelId, ar.Status, o.ReviewStatus,
                   o.ReviewStatusChangedAtUtc, ar.IsAiProvider
            FROM Observations o
            JOIN EvidenceRecords e ON e.Id = o.EvidenceId
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE o.EvidenceId = $evidenceId
                AND o.AnalysisRunId IS NOT NULL
                AND o.ReviewStatus NOT IN ('Dismissed', 'InsufficientEvidence', 'Contradicted')
            ORDER BY o.ObservedAtUtc DESC, o.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$evidenceId", evidenceId.ToString("D"));
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadObservationsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameplayAnalysisMetrics> GetMetricsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN o.ReviewStatus = 'Confirmed' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN o.ReviewStatus = 'Dismissed' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN o.ReviewStatus = 'InsufficientEvidence' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN o.ReviewStatus = 'Contradicted' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN o.ReviewStatus = 'NeedsReview' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN e.Sha256 IS NOT NULL AND e.FileSizeBytes IS NOT NULL THEN 1 ELSE 0 END), 0),
                AVG(o.Confidence),
                COALESCE(SUM(CASE WHEN o.Confidence >= 0.9 AND o.ReviewStatus != 'Confirmed'
                    THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN o.Confidence >= 0.9 AND
                    o.ReviewStatus IN ('Dismissed', 'InsufficientEvidence', 'Contradicted')
                    THEN 1 ELSE 0 END), 0),
                (SELECT COUNT(*) FROM (
                    SELECT lower(trim(o.Category)), lower(trim(o.Observation))
                    FROM Observations o
                    JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
                    WHERE ar.IsAiProvider = 1
                    GROUP BY lower(trim(Category)), lower(trim(Observation))
                    HAVING COUNT(*) > 1
                )),
                (SELECT COUNT(*) FROM (
                    SELECT lower(trim(o.Category)), lower(trim(o.Observation))
                    FROM Observations o
                    JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
                    WHERE ar.IsAiProvider = 1
                        AND o.ReviewStatus IN ('Dismissed', 'InsufficientEvidence', 'Contradicted')
                    GROUP BY lower(trim(Category)), lower(trim(Observation))
                    HAVING COUNT(*) > 1
                ))
            FROM Observations o
            JOIN EvidenceRecords e ON e.Id = o.EvidenceId
            JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
            WHERE ar.IsAiProvider = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The AI analysis metrics query returned no result.");
        }

        return new GameplayAnalysisMetrics(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.IsDBNull(7) ? null : reader.GetDouble(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            reader.GetInt64(10),
            reader.GetInt64(11));
    }

    public async Task SetReviewStatusAsync(
        Guid observationId,
        ObservationReviewStatus reviewStatus,
        CancellationToken cancellationToken = default)
    {
        if (observationId == Guid.Empty || !Enum.IsDefined(reviewStatus))
        {
            throw new ArgumentException("A valid observation ID and review status are required.");
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);

        string evidenceId;
        string category;
        string description;
        object recordingOffsetTicks;
        await using (var identityCommand = connection.CreateCommand())
        {
            identityCommand.Transaction = transaction;
            identityCommand.CommandText =
                """
                SELECT EvidenceId, Category, Observation, RecordingOffsetTicks
                FROM Observations
                WHERE Id = $id AND AnalysisRunId IS NOT NULL;
                """;
            identityCommand.Parameters.AddWithValue("$id", observationId.ToString("D"));
            await using var reader = await identityCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException($"Gameplay observation '{observationId}' was not found.");
            }

            evidenceId = reader.GetString(0);
            category = reader.GetString(1);
            description = reader.GetString(2);
            recordingOffsetTicks = reader.IsDBNull(3) ? DBNull.Value : reader.GetInt64(3);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            UPDATE Observations AS matching
            SET ReviewStatus = $reviewStatus, ReviewStatusChangedAtUtc = $reviewedAtUtc
            WHERE matching.AnalysisRunId IS NOT NULL
                AND {FindingIdentityPredicate("matching")};
            """;
        command.Parameters.AddWithValue("$evidenceId", evidenceId);
        command.Parameters.AddWithValue("$category", category);
        command.Parameters.AddWithValue("$observation", description);
        command.Parameters.AddWithValue("$recordingOffsetTicks", recordingOffsetTicks);
        command.Parameters.AddWithValue("$reviewStatus", reviewStatus.ToString());
        command.Parameters.AddWithValue("$reviewedAtUtc", FormatDate(DateTimeOffset.UtcNow));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            throw new KeyNotFoundException($"Gameplay observation '{observationId}' was not found.");
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string FindingIdentityPredicate(string alias) =>
        $"""
        {alias}.EvidenceId = $evidenceId
            AND {alias}.Category = $category
            AND (
                lower(trim({alias}.Observation)) = lower(trim($observation))
                OR {alias}.RecordingOffsetTicks = $recordingOffsetTicks
            )
        """;

    private async Task UpdateAnalysisStatusAsync(
        Guid analysisRunId,
        GameplayAnalysisStatus status,
        DateTimeOffset completedAtUtc,
        string? error,
        CancellationToken cancellationToken)
    {
        if (analysisRunId == Guid.Empty)
        {
            throw new ArgumentException("An analysis run ID is required.", nameof(analysisRunId));
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE AnalysisRuns
            SET Status = $status, CompletedAtUtc = $completedAtUtc, Error = $error
            WHERE Id = $id AND Status = 'Running';
            """;
        command.Parameters.AddWithValue("$id", analysisRunId.ToString("D"));
        command.Parameters.AddWithValue("$status", status.ToString());
        command.Parameters.AddWithValue("$completedAtUtc", FormatDate(completedAtUtc));
        command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException($"Analysis run '{analysisRunId}' is not running.");
        }
    }

    private static async Task<IReadOnlyList<GameplayObservation>> ReadObservationsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var results = new List<GameplayObservation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new GameplayObservation(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                Guid.Parse(reader.GetString(2)),
                reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)),
                reader.GetString(4),
                TimeSpan.FromTicks(reader.GetInt64(5)),
                ParseDate(reader.GetString(6)),
                Enum.Parse<GameplayObservationCategory>(reader.GetString(7)),
                reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetDouble(9),
                reader.GetString(10),
                reader.GetString(11),
                Enum.Parse<GameplayAnalysisStatus>(reader.GetString(12)),
                Enum.Parse<ObservationReviewStatus>(reader.GetString(13)))
            {
                ReviewStatusChangedAtUtc = reader.IsDBNull(14) ? null : ParseDate(reader.GetString(14)),
                IsAiProvider = reader.GetInt64(15) != 0
            });
        }

        return results;
    }

    private static void ValidateObservation(GameplayObservation item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Id == Guid.Empty ||
            item.AnalysisRunId == Guid.Empty ||
            item.EvidenceId == Guid.Empty ||
            item.SessionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(item.EvidenceFileName) ||
            item.RecordingOffset < TimeSpan.Zero ||
            !Enum.IsDefined(item.Category) ||
            string.IsNullOrWhiteSpace(item.Description) ||
            item.ModelConfidence is { } confidence &&
            (!double.IsFinite(confidence) || confidence is < 0 or > 1) ||
            string.IsNullOrWhiteSpace(item.ProviderId) ||
            string.IsNullOrWhiteSpace(item.ModelId) ||
            item.AnalysisStatus != GameplayAnalysisStatus.Running ||
            !Enum.IsDefined(item.ReviewStatus))
        {
            throw new ArgumentException("The gameplay observation metadata is incomplete or invalid.", nameof(item));
        }
    }

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
