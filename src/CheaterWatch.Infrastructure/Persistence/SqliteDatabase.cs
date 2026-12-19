using Microsoft.Data.Sqlite;

namespace CheaterWatch.Infrastructure.Persistence;

public sealed class SqliteDatabase(string databasePath)
{
    private const int CurrentSchemaVersion = 7;
    private readonly string _databasePath = string.IsNullOrWhiteSpace(databasePath)
        ? throw new ArgumentException("A database path is required.", nameof(databasePath))
        : databasePath;
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        ForeignKeys = true,
        Pooling = false
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var versionCommand = connection.CreateCommand();
        versionCommand.Transaction = transaction;
        versionCommand.CommandText = "PRAGMA user_version;";
        var currentVersion = Convert.ToInt32(
            await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));

        if (currentVersion > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Database schema version {currentVersion} is newer than supported version {CurrentSchemaVersion}.");
        }

        if (currentVersion == CurrentSchemaVersion)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (currentVersion == 0)
        {
            await ExecuteScriptAsync(
                connection,
                transaction,
                """
                CREATE TABLE IF NOT EXISTS EvidenceRecords (
                    Id TEXT NOT NULL PRIMARY KEY,
                    FileName TEXT NOT NULL,
                    FilePath TEXT NOT NULL,
                    Source TEXT NOT NULL,
                    CapturedAtUtc TEXT NOT NULL,
                    AddedAtUtc TEXT NOT NULL,
                    Description TEXT NULL,
                    SessionId TEXT NULL REFERENCES Sessions (Id),
                    Sha256 TEXT NULL,
                    FileSizeBytes INTEGER NULL,
                    DurationSeconds REAL NULL
                );
                CREATE INDEX IF NOT EXISTS IX_EvidenceRecords_Recent
                    ON EvidenceRecords (AddedAtUtc DESC, Id);
                CREATE INDEX IF NOT EXISTS IX_EvidenceRecords_SessionId
                    ON EvidenceRecords (SessionId);

                CREATE TABLE IF NOT EXISTS Sessions (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Game TEXT NOT NULL,
                    ExternalSessionId TEXT NULL,
                    StartedAtUtc TEXT NOT NULL,
                    EndedAtUtc TEXT NULL,
                    DetectionSource TEXT NOT NULL DEFAULT 'Manual'
                );
                CREATE INDEX IF NOT EXISTS IX_Sessions_Recent
                    ON Sessions (StartedAtUtc DESC, Id);
                CREATE INDEX IF NOT EXISTS IX_Sessions_Open_Recent
                    ON Sessions (StartedAtUtc DESC, Id)
                    WHERE EndedAtUtc IS NULL;

                CREATE TABLE IF NOT EXISTS AnalysisRuns (
                    Id TEXT NOT NULL PRIMARY KEY,
                    EvidenceId TEXT NOT NULL REFERENCES EvidenceRecords (Id),
                    SessionId TEXT NULL REFERENCES Sessions (Id),
                    EvidenceSha256 TEXT NOT NULL,
                    ProviderId TEXT NOT NULL,
                    ModelId TEXT NOT NULL,
                    Status TEXT NOT NULL CHECK (Status IN ('Running', 'Completed', 'Failed', 'Cancelled')),
                    StartedAtUtc TEXT NOT NULL,
                    CompletedAtUtc TEXT NULL,
                    Error TEXT NULL,
                    IsAiProvider INTEGER NOT NULL DEFAULT 0,
                    UNIQUE (EvidenceId, ProviderId, ModelId)
                );

                CREATE TABLE IF NOT EXISTS Observations (
                    Id TEXT NOT NULL PRIMARY KEY,
                    SessionId TEXT NULL REFERENCES Sessions (Id),
                    Observation TEXT NOT NULL,
                    Assessment TEXT NULL,
                    ObservedAtUtc TEXT NOT NULL,
                    EvidenceId TEXT NULL REFERENCES EvidenceRecords (Id),
                    AnalysisRunId TEXT NULL REFERENCES AnalysisRuns (Id),
                    RecordingOffsetTicks INTEGER NULL CHECK (RecordingOffsetTicks >= 0),
                    Category TEXT NULL,
                    Confidence REAL NULL CHECK (Confidence IS NULL OR (Confidence >= 0 AND Confidence <= 1)),
                    ProviderId TEXT NULL,
                    ModelId TEXT NULL,
                    ReviewStatus TEXT NOT NULL DEFAULT 'NeedsReview',
                    ReviewStatusChangedAtUtc TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_Observations_EvidenceId
                    ON Observations (EvidenceId, RecordingOffsetTicks);
                CREATE INDEX IF NOT EXISTS IX_Observations_Recent
                    ON Observations (ObservedAtUtc DESC, Id)
                    WHERE AnalysisRunId IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS UX_Observations_AnalysisFingerprint
                    ON Observations (AnalysisRunId, RecordingOffsetTicks, Category, Observation)
                    WHERE AnalysisRunId IS NOT NULL;

                CREATE TABLE IF NOT EXISTS AppSettings (
                    Key TEXT NOT NULL PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                PRAGMA user_version = 7;
                """,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (currentVersion == 1)
            {
                await ExecuteScriptAsync(
                    connection,
                    transaction,
                    """
                    ALTER TABLE Sessions
                        ADD COLUMN DetectionSource TEXT NOT NULL DEFAULT 'Manual';
                    PRAGMA user_version = 2;
                    """,
                    cancellationToken).ConfigureAwait(false);
                currentVersion = 2;
            }

            if (currentVersion == 2)
            {
                await ExecuteScriptAsync(
                    connection,
                    transaction,
                    """
                    ALTER TABLE EvidenceRecords ADD COLUMN SessionId TEXT NULL REFERENCES Sessions (Id);
                    ALTER TABLE EvidenceRecords ADD COLUMN Sha256 TEXT NULL;
                    ALTER TABLE EvidenceRecords ADD COLUMN FileSizeBytes INTEGER NULL;
                    ALTER TABLE EvidenceRecords ADD COLUMN DurationSeconds REAL NULL;
                    CREATE INDEX IF NOT EXISTS IX_EvidenceRecords_SessionId ON EvidenceRecords (SessionId);
                    PRAGMA user_version = 3;
                    """,
                    cancellationToken).ConfigureAwait(false);
                currentVersion = 3;
            }

            if (currentVersion == 3)
            {
                await ExecuteScriptAsync(
                    connection,
                    transaction,
                    """
                    CREATE TABLE AnalysisRuns (
                        Id TEXT NOT NULL PRIMARY KEY,
                        EvidenceId TEXT NOT NULL REFERENCES EvidenceRecords (Id),
                        SessionId TEXT NULL REFERENCES Sessions (Id),
                        EvidenceSha256 TEXT NOT NULL,
                        ProviderId TEXT NOT NULL,
                        ModelId TEXT NOT NULL,
                        Status TEXT NOT NULL CHECK (Status IN ('Running', 'Completed', 'Failed', 'Cancelled')),
                        StartedAtUtc TEXT NOT NULL,
                        CompletedAtUtc TEXT NULL,
                        Error TEXT NULL,
                        UNIQUE (EvidenceId, ProviderId, ModelId)
                    );

                    CREATE TABLE IF NOT EXISTS Observations (
                        Id TEXT NOT NULL PRIMARY KEY,
                        SessionId TEXT NULL REFERENCES Sessions (Id),
                        Observation TEXT NOT NULL,
                        Assessment TEXT NULL,
                        ObservedAtUtc TEXT NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS AppSettings (
                        Key TEXT NOT NULL PRIMARY KEY,
                        Value TEXT NOT NULL
                    );
                    ALTER TABLE Observations ADD COLUMN EvidenceId TEXT NULL REFERENCES EvidenceRecords (Id);
                    ALTER TABLE Observations ADD COLUMN AnalysisRunId TEXT NULL REFERENCES AnalysisRuns (Id);
                    ALTER TABLE Observations
                        ADD COLUMN RecordingOffsetTicks INTEGER NULL CHECK (RecordingOffsetTicks >= 0);
                    ALTER TABLE Observations ADD COLUMN Category TEXT NULL;
                    ALTER TABLE Observations
                        ADD COLUMN Confidence REAL NULL CHECK (Confidence IS NULL OR (Confidence >= 0 AND Confidence <= 1));
                    ALTER TABLE Observations ADD COLUMN ProviderId TEXT NULL;
                    ALTER TABLE Observations ADD COLUMN ModelId TEXT NULL;
                    ALTER TABLE Observations
                        ADD COLUMN ReviewStatus TEXT NOT NULL DEFAULT 'NeedsReview';
                    CREATE INDEX IF NOT EXISTS IX_Observations_EvidenceId
                        ON Observations (EvidenceId, RecordingOffsetTicks);
                    CREATE UNIQUE INDEX IF NOT EXISTS UX_Observations_AnalysisFingerprint
                        ON Observations (AnalysisRunId, RecordingOffsetTicks, Category, Observation)
                        WHERE AnalysisRunId IS NOT NULL;
                    PRAGMA user_version = 4;
                    """,
                    cancellationToken).ConfigureAwait(false);
                currentVersion = 4;
            }

            if (currentVersion == 4)
            {
                await ExecuteScriptAsync(
                    connection,
                    transaction,
                    """
                    DROP INDEX IF EXISTS IX_EvidenceRecords_AddedAtUtc;
                    CREATE INDEX IF NOT EXISTS IX_EvidenceRecords_Recent
                        ON EvidenceRecords (AddedAtUtc DESC, Id);
                    CREATE INDEX IF NOT EXISTS IX_Sessions_Recent
                        ON Sessions (StartedAtUtc DESC, Id);
                    CREATE INDEX IF NOT EXISTS IX_Sessions_Open_Recent
                        ON Sessions (StartedAtUtc DESC, Id)
                        WHERE EndedAtUtc IS NULL;
                    CREATE INDEX IF NOT EXISTS IX_Observations_Recent
                        ON Observations (ObservedAtUtc DESC, Id)
                        WHERE AnalysisRunId IS NOT NULL;
                    PRAGMA user_version = 5;
                    """,
                    cancellationToken).ConfigureAwait(false);
                currentVersion = 5;
            }

            if (currentVersion == 5)
            {
                await ExecuteScriptAsync(
                    connection,
                    transaction,
                    """
                    ALTER TABLE Observations ADD COLUMN ReviewStatusChangedAtUtc TEXT NULL;
                    PRAGMA user_version = 6;
                    """,
                    cancellationToken).ConfigureAwait(false);
                currentVersion = 6;
            }

            if (currentVersion == 6)
            {
                await ExecuteScriptAsync(
                    connection,
                    transaction,
                    """
                    ALTER TABLE AnalysisRuns ADD COLUMN IsAiProvider INTEGER NOT NULL DEFAULT 0;
                    UPDATE AnalysisRuns SET IsAiProvider = 1
                    WHERE ProviderId = 'llama.cpp-local-vision';
                    PRAGMA user_version = 7;
                    """,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteScriptAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string script,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = script;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
