using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace CheaterWatch.Tests;

public sealed class SqlitePersistenceTests
{
    [Fact]
    public async Task InitializeCreatesAnEmptyWorkspace()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();

            var overview = await new SqliteWorkspaceRepository(database).GetOverviewAsync();

            Assert.Equal(new WorkspaceOverview(0, 0, 0), overview);
            var schemaVersion = await ReadPragmaAsync(path, "user_version");
            var sqliteSchemaVersion = await ReadPragmaAsync(path, "schema_version");
            Assert.Equal(7, schemaVersion);
            await AssertLatestIndexesAsync(path);

            await database.InitializeAsync();
            Assert.Equal(overview, await new SqliteWorkspaceRepository(database).GetOverviewAsync());
            Assert.Equal(schemaVersion, await ReadPragmaAsync(path, "user_version"));
            Assert.Equal(sqliteSchemaVersion, await ReadPragmaAsync(path, "schema_version"));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task EvidenceAndSettingsPersistAcrossConnections()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var evidenceRepository = new SqliteEvidenceRepository(database);
            var session = new SessionRecord(
                Guid.NewGuid(),
                "Roblox",
                null,
                DateTimeOffset.UtcNow,
                null);
            await new SqliteSessionRepository(database).AddAsync(session);
            var capturedAt = new DateTimeOffset(2026, 12, 17, 8, 30, 0, TimeSpan.FromHours(4));
            var evidence = new EvidenceRecord(
                Guid.NewGuid(),
                "match-01.png",
                @"C:\evidence\match-01.png",
                "Manual entry",
                capturedAt,
                DateTimeOffset.UtcNow,
                "Round-end screenshot")
            {
                SessionId = session.Id,
                Sha256 = new string('A', 64),
                FileSizeBytes = 1234,
                DurationSeconds = 12.5
            };

            await evidenceRepository.AddAsync(evidence);
            await database.InitializeAsync();
            var listed = Assert.Single(await evidenceRepository.GetAllAsync());
            var overview = await new SqliteWorkspaceRepository(database).GetOverviewAsync();

            Assert.Equal(evidence.Id, listed.Id);
            Assert.Equal(evidence.FileName, listed.FileName);
            Assert.Equal(evidence.FilePath, listed.FilePath);
            Assert.Equal(evidence.Source, listed.Source);
            Assert.Equal(evidence.Description, listed.Description);
            Assert.Equal(evidence.SessionId, listed.SessionId);
            Assert.Equal(evidence.Sha256, listed.Sha256);
            Assert.Equal(evidence.FileSizeBytes, listed.FileSizeBytes);
            Assert.Equal(evidence.DurationSeconds, listed.DurationSeconds);
            Assert.Equal(capturedAt.UtcDateTime, listed.CapturedAtUtc.UtcDateTime);
            Assert.Equal(1, overview.EvidenceCount);

            var settingsStore = new SqliteAppSettingsStore(new SqliteDatabase(path));
            IAppSettingsStore settings = settingsStore;
            Assert.False(await settings.GetBooleanAsync(AppSettingKeys.ShowFullEvidencePaths, false));
            await settings.SetBooleanAsync(AppSettingKeys.ShowFullEvidencePaths, true);
            Assert.True(await settings.GetBooleanAsync(AppSettingKeys.ShowFullEvidencePaths, false));

            IAppSettingsValueStore values = settingsStore;
            await values.SetValuesAsync(new Dictionary<string, string>
            {
                [AppSettingKeys.LlamaMainModelPath] = @"C:\models\vision.gguf",
                [AppSettingKeys.LlamaPort] = "9330",
                [AppSettingKeys.LlamaContextSize] = "4096",
                [AppSettingKeys.SelectedGameplayAnalysisProvider] = "llama.cpp-local-vision"
            });
            var reopenedValues = new SqliteAppSettingsStore(new SqliteDatabase(path));
            Assert.Equal(
                @"C:\models\vision.gguf",
                await reopenedValues.GetValueAsync(AppSettingKeys.LlamaMainModelPath));
            Assert.Equal("9330", await reopenedValues.GetValueAsync(AppSettingKeys.LlamaPort));
            Assert.Equal("4096", await reopenedValues.GetValueAsync(AppSettingKeys.LlamaContextSize));
            Assert.Equal(
                "llama.cpp-local-vision",
                await reopenedValues.GetValueAsync(AppSettingKeys.SelectedGameplayAnalysisProvider));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task EvidenceRepositoryRejectsMissingRequiredMetadata()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var evidence = new EvidenceRecord(
                Guid.NewGuid(),
                " ",
                @"C:\evidence\match-01.png",
                "Manual entry",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                null);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                new SqliteEvidenceRepository(database).AddAsync(evidence));

            Assert.Equal(0, (await new SqliteWorkspaceRepository(database).GetOverviewAsync()).EvidenceCount);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task InitializeRejectsANewerSchemaVersion()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 8;";
            await command.ExecuteNonQueryAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(() => database.InitializeAsync());
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task SchemaUpgradeToVersionSevenPreservesHistoricalData(int startingVersion)
    {
        var path = CreateDatabasePath();
        try
        {
            await CreateHistoricalDatabaseAsync(path, startingVersion);

            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var session = Assert.Single(await new SqliteSessionRepository(database).GetAllAsync());
            var evidence = Assert.Single(await new SqliteEvidenceRepository(database).GetAllAsync());
            var expectedStartedAt = DateTimeOffset.Parse("2026-12-17T08:30:45.1234567+04:00");
            var expectedCapturedAt = DateTimeOffset.Parse("2026-12-17T08:31:45.7654321+04:00");
            var expectedAddedAt = DateTimeOffset.Parse("2026-12-17T08:32:45.0000000+04:00");

            Assert.Equal(7, await ReadPragmaAsync(path, "user_version"));
            Assert.Equal("Roblox", session.Game);
            Assert.Equal(
                startingVersion >= 2 ? "Process classifier" : "Manual",
                session.DetectionSource);
            Assert.Null(session.EndedAtUtc);
            Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), session.Id);
            Assert.Equal(expectedStartedAt, session.StartedAtUtc);
            Assert.Equal(expectedStartedAt.Offset, session.StartedAtUtc.Offset);

            Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), evidence.Id);
            Assert.Equal(expectedCapturedAt, evidence.CapturedAtUtc);
            Assert.Equal(expectedCapturedAt.Offset, evidence.CapturedAtUtc.Offset);
            Assert.Equal(expectedAddedAt, evidence.AddedAtUtc);
            Assert.Equal("Historical evidence", evidence.Description);
            if (startingVersion >= 3)
            {
                Assert.Equal(session.Id, evidence.SessionId);
                Assert.Equal(new string('A', 64), evidence.Sha256);
                Assert.Equal(4096, evidence.FileSizeBytes);
                Assert.Equal(95.5, evidence.DurationSeconds);
            }
            else
            {
                Assert.Null(evidence.SessionId);
                Assert.Null(evidence.Sha256);
                Assert.Null(evidence.FileSizeBytes);
                Assert.Null(evidence.DurationSeconds);
            }

            var settingsStore = new SqliteAppSettingsStore(database);
            Assert.Equal("dark", await settingsStore.GetValueAsync("Legacy.Theme"));

            await using (var connection = await OpenReadOnlyConnectionAsync(path))
            {
                Assert.Empty(await ReadForeignKeyViolationsAsync(connection));
                Assert.Equal(1, await CountRowsAsync(connection, "Sessions"));
                Assert.Equal(1, await CountRowsAsync(connection, "EvidenceRecords"));
                Assert.Equal(startingVersion >= 4 ? 2 : 1, await CountRowsAsync(connection, "Observations"));
                Assert.Equal(
                    "2026-12-17T08:30:45.1234567+04:00",
                    await ReadTextAsync(
                        connection,
                        "SELECT StartedAtUtc FROM Sessions WHERE Id = '11111111-1111-1111-1111-111111111111';"));
                Assert.Equal(
                    "2026-12-17T08:31:45.7654321+04:00",
                    await ReadTextAsync(
                        connection,
                        "SELECT CapturedAtUtc FROM EvidenceRecords WHERE Id = '22222222-2222-2222-2222-222222222222';"));
                Assert.Equal(
                    "Legacy observation",
                    await ReadTextAsync(
                        connection,
                        "SELECT Observation FROM Observations WHERE Id = '33333333-3333-3333-3333-333333333333';"));
                Assert.Equal(
                    "11111111-1111-1111-1111-111111111111",
                    await ReadTextAsync(
                        connection,
                        "SELECT SessionId FROM Observations WHERE Id = '33333333-3333-3333-3333-333333333333';"));
                Assert.Equal(
                    "Needs human review",
                    await ReadTextAsync(
                        connection,
                        "SELECT Assessment FROM Observations WHERE Id = '33333333-3333-3333-3333-333333333333';"));
                Assert.Equal(
                    "2026-12-17T08:33:45.0000000+04:00",
                    await ReadTextAsync(
                        connection,
                        "SELECT ObservedAtUtc FROM Observations WHERE Id = '33333333-3333-3333-3333-333333333333';"));
                Assert.Equal(
                    "NeedsReview",
                    await ReadTextAsync(
                        connection,
                        "SELECT ReviewStatus FROM Observations WHERE Id = '33333333-3333-3333-3333-333333333333';"));
                Assert.Equal(
                    1L,
                    Convert.ToInt64(await ScalarAsync(
                        connection,
                        """
                        SELECT COUNT(*)
                        FROM Observations
                        WHERE Id = '33333333-3333-3333-3333-333333333333'
                            AND AnalysisRunId IS NULL
                            AND EvidenceId IS NULL
                            AND RecordingOffsetTicks IS NULL
                            AND Category IS NULL
                            AND Confidence IS NULL
                            AND ProviderId IS NULL
                            AND ModelId IS NULL;
                        """)));
                Assert.Equal(
                    "2026-12-17T08:32:45.0000000+04:00",
                    await ReadTextAsync(
                        connection,
                        "SELECT AddedAtUtc FROM EvidenceRecords WHERE Id = '22222222-2222-2222-2222-222222222222';"));
                await AssertLatestIndexesAsync(connection);
            }

            if (startingVersion >= 4)
            {
                var analysisObservation = Assert.Single(
                    await new SqliteVisualObservationRepository(database).GetAllAsync());
                Assert.Equal(Guid.Parse("55555555-5555-5555-5555-555555555555"), analysisObservation.Id);
                Assert.Equal(Guid.Parse("44444444-4444-4444-4444-444444444444"), analysisObservation.AnalysisRunId);
                Assert.Equal(evidence.Id, analysisObservation.EvidenceId);
                Assert.Equal(session.Id, analysisObservation.SessionId);
                Assert.Equal(TimeSpan.FromSeconds(42), analysisObservation.RecordingOffset);
                Assert.Equal(0.82, analysisObservation.ModelConfidence);
                Assert.Equal("legacy-provider", analysisObservation.ProviderId);
                Assert.Equal("legacy-model", analysisObservation.ModelId);
                Assert.Equal(GameplayAnalysisStatus.Completed, analysisObservation.AnalysisStatus);
            }

            var schemaVersion = await ReadPragmaAsync(path, "schema_version");
            await database.InitializeAsync();
            Assert.Equal(schemaVersion, await ReadPragmaAsync(path, "schema_version"));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task DashboardIndexesAreUsedForBoundedOrderingQueries()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            await using var connection = await OpenReadOnlyConnectionAsync(path);

            var evidencePlan = await ExplainQueryPlanAsync(
                connection,
                "SELECT Id FROM EvidenceRecords ORDER BY AddedAtUtc DESC, Id LIMIT 5;");
            var sessionsPlan = await ExplainQueryPlanAsync(
                connection,
                "SELECT Id FROM Sessions ORDER BY StartedAtUtc DESC, Id LIMIT 5;");
            var currentSessionPlan = await ExplainQueryPlanAsync(
                connection,
                "SELECT Id FROM Sessions WHERE EndedAtUtc IS NULL ORDER BY StartedAtUtc DESC, Id LIMIT 1;");
            var observationsPlan = await ExplainQueryPlanAsync(
                connection,
                """
                SELECT o.Id
                FROM Observations o
                JOIN EvidenceRecords e ON e.Id = o.EvidenceId
                JOIN AnalysisRuns ar ON ar.Id = o.AnalysisRunId
                WHERE o.AnalysisRunId IS NOT NULL
                ORDER BY o.ObservedAtUtc DESC, o.Id
                LIMIT 5;
                """);

            Assert.Contains("IX_EvidenceRecords_Recent", evidencePlan, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("IX_Sessions_Recent", sessionsPlan, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("IX_Sessions_Open_Recent", currentSessionPlan, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("IX_Observations_Recent", observationsPlan, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    private static async Task CreateHistoricalDatabaseAsync(string path, int version)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE Sessions (
                Id TEXT NOT NULL PRIMARY KEY,
                Game TEXT NOT NULL,
                ExternalSessionId TEXT NULL,
                StartedAtUtc TEXT NOT NULL,
                EndedAtUtc TEXT NULL
            );
            CREATE TABLE EvidenceRecords (
                Id TEXT NOT NULL PRIMARY KEY,
                FileName TEXT NOT NULL,
                FilePath TEXT NOT NULL,
                Source TEXT NOT NULL,
                CapturedAtUtc TEXT NOT NULL,
                AddedAtUtc TEXT NOT NULL,
                Description TEXT NULL
            );
            CREATE INDEX IX_EvidenceRecords_AddedAtUtc
                ON EvidenceRecords (AddedAtUtc DESC);
            CREATE TABLE Observations (
                Id TEXT NOT NULL PRIMARY KEY,
                SessionId TEXT NULL REFERENCES Sessions (Id),
                Observation TEXT NOT NULL,
                Assessment TEXT NULL,
                ObservedAtUtc TEXT NOT NULL
            );
            CREATE TABLE AppSettings (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            INSERT INTO Sessions (Id, Game, ExternalSessionId, StartedAtUtc, EndedAtUtc)
            VALUES (
                '11111111-1111-1111-1111-111111111111',
                'Roblox',
                'legacy-session',
                '2026-12-17T08:30:45.1234567+04:00',
                NULL);
            INSERT INTO EvidenceRecords
                (Id, FileName, FilePath, Source, CapturedAtUtc, AddedAtUtc, Description)
            VALUES (
                '22222222-2222-2222-2222-222222222222',
                'legacy-match.mp4',
                'C:\\legacy\\legacy-match.mp4',
                'Historical import',
                '2026-12-17T08:31:45.7654321+04:00',
                '2026-12-17T08:32:45.0000000+04:00',
                'Historical evidence');
            INSERT INTO Observations
                (Id, SessionId, Observation, Assessment, ObservedAtUtc)
            VALUES (
                '33333333-3333-3333-3333-333333333333',
                '11111111-1111-1111-1111-111111111111',
                'Legacy observation',
                'Needs human review',
                '2026-12-17T08:33:45.0000000+04:00');
            INSERT INTO AppSettings (Key, Value) VALUES ('Legacy.Theme', 'dark');
            PRAGMA user_version = 1;
            """;
        await command.ExecuteNonQueryAsync();

        if (version >= 2)
        {
            command.CommandText =
                """
                ALTER TABLE Sessions
                    ADD COLUMN DetectionSource TEXT NOT NULL DEFAULT 'Manual';
                UPDATE Sessions SET DetectionSource = 'Process classifier';
                PRAGMA user_version = 2;
                """;
            await command.ExecuteNonQueryAsync();
        }

        if (version >= 3)
        {
            command.CommandText =
                """
                ALTER TABLE EvidenceRecords ADD COLUMN SessionId TEXT NULL REFERENCES Sessions (Id);
                ALTER TABLE EvidenceRecords ADD COLUMN Sha256 TEXT NULL;
                ALTER TABLE EvidenceRecords ADD COLUMN FileSizeBytes INTEGER NULL;
                ALTER TABLE EvidenceRecords ADD COLUMN DurationSeconds REAL NULL;
                CREATE INDEX IX_EvidenceRecords_SessionId ON EvidenceRecords (SessionId);
                UPDATE EvidenceRecords
                SET SessionId = '11111111-1111-1111-1111-111111111111',
                    Sha256 = 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA',
                    FileSizeBytes = 4096,
                    DurationSeconds = 95.5;
                PRAGMA user_version = 3;
                """;
            await command.ExecuteNonQueryAsync();
        }

        if (version >= 4)
        {
            command.CommandText =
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
                CREATE INDEX IX_Observations_EvidenceId
                    ON Observations (EvidenceId, RecordingOffsetTicks);
                CREATE UNIQUE INDEX UX_Observations_AnalysisFingerprint
                    ON Observations (AnalysisRunId, RecordingOffsetTicks, Category, Observation)
                    WHERE AnalysisRunId IS NOT NULL;
                INSERT INTO AnalysisRuns
                    (Id, EvidenceId, SessionId, EvidenceSha256, ProviderId, ModelId, Status,
                     StartedAtUtc, CompletedAtUtc, Error)
                VALUES (
                    '44444444-4444-4444-4444-444444444444',
                    '22222222-2222-2222-2222-222222222222',
                    '11111111-1111-1111-1111-111111111111',
                    'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA',
                    'legacy-provider',
                    'legacy-model',
                    'Completed',
                    '2026-12-17T08:34:45.0000000+04:00',
                    '2026-12-17T08:35:45.0000000+04:00',
                    NULL);
                INSERT INTO Observations
                    (Id, SessionId, Observation, Assessment, ObservedAtUtc, EvidenceId, AnalysisRunId,
                     RecordingOffsetTicks, Category, Confidence, ProviderId, ModelId, ReviewStatus)
                VALUES (
                    '55555555-5555-5555-5555-555555555555',
                    '11111111-1111-1111-1111-111111111111',
                    'Persisted analysis observation',
                    NULL,
                    '2026-12-17T08:36:45.0000000+04:00',
                    '22222222-2222-2222-2222-222222222222',
                    '44444444-4444-4444-4444-444444444444',
                    420000000,
                    'CameraMovement',
                    0.82,
                    'legacy-provider',
                    'legacy-model',
                    'NeedsReview');
                PRAGMA user_version = 4;
                """;
            await command.ExecuteNonQueryAsync();
        }

        if (version >= 5)
        {
            command.CommandText =
                """
                DROP INDEX IF EXISTS IX_EvidenceRecords_AddedAtUtc;
                CREATE INDEX IX_EvidenceRecords_Recent
                    ON EvidenceRecords (AddedAtUtc DESC, Id);
                CREATE INDEX IX_Sessions_Recent
                    ON Sessions (StartedAtUtc DESC, Id);
                CREATE INDEX IX_Sessions_Open_Recent
                    ON Sessions (StartedAtUtc DESC, Id)
                    WHERE EndedAtUtc IS NULL;
                CREATE INDEX IX_Observations_Recent
                    ON Observations (ObservedAtUtc DESC, Id)
                    WHERE AnalysisRunId IS NOT NULL;
                PRAGMA user_version = 5;
                """;
            await command.ExecuteNonQueryAsync();
        }

        if (version >= 6)
        {
            command.CommandText =
                """
                ALTER TABLE Observations ADD COLUMN ReviewStatusChangedAtUtc TEXT NULL;
                PRAGMA user_version = 6;
                """;
            await command.ExecuteNonQueryAsync();
        }

        if (version is < 1 or > 6)
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }
    }

    private static async Task AssertLatestIndexesAsync(string path)
    {
        await using var connection = await OpenReadOnlyConnectionAsync(path);
        await AssertLatestIndexesAsync(connection);
    }

    private static async Task AssertLatestIndexesAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT name, sql
            FROM sqlite_master
            WHERE type = 'index'
                AND name IN (
                    'IX_EvidenceRecords_Recent',
                    'IX_Sessions_Recent',
                    'IX_Sessions_Open_Recent',
                    'IX_Observations_Recent');
            """;
        var indexes = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                indexes.Add(reader.GetString(0), reader.GetString(1));
            }
        }

        Assert.Equal(4, indexes.Count);
        Assert.Contains("AddedAtUtc DESC, Id", indexes["IX_EvidenceRecords_Recent"]);
        Assert.Contains("StartedAtUtc DESC, Id", indexes["IX_Sessions_Recent"]);
        Assert.Contains("StartedAtUtc DESC, Id", indexes["IX_Sessions_Open_Recent"]);
        Assert.Contains("WHERE EndedAtUtc IS NULL", indexes["IX_Sessions_Open_Recent"]);
        Assert.Contains("ObservedAtUtc DESC, Id", indexes["IX_Observations_Recent"]);
        Assert.Contains("WHERE AnalysisRunId IS NOT NULL", indexes["IX_Observations_Recent"]);

        await using var redundantIndexCommand = connection.CreateCommand();
        redundantIndexCommand.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_EvidenceRecords_AddedAtUtc';";
        Assert.Equal(0L, Convert.ToInt64(await redundantIndexCommand.ExecuteScalarAsync()));
    }

    private static async Task<SqliteConnection> OpenReadOnlyConnectionAsync(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<long> ReadPragmaAsync(string path, string name)
    {
        await using var connection = await OpenReadOnlyConnectionAsync(path);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {name};";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> CountRowsAsync(SqliteConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ReadTextAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task<IReadOnlyList<string>> ReadForeignKeyViolationsAsync(SqliteConnection connection)
    {
        var violations = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_key_check;";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            violations.Add($"{reader.GetString(0)}:{reader.GetInt64(1)}:{reader.GetString(2)}");
        }

        return violations;
    }

    private static async Task<string> ExplainQueryPlanAsync(SqliteConnection connection, string sql)
    {
        var details = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"EXPLAIN QUERY PLAN {sql}";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            details.Add(reader.GetString(3));
        }

        return string.Join(Environment.NewLine, details);
    }

    [Fact]
    public async Task SessionRepositoryPersistsAndEndsDetectedSessions()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var repository = new SqliteSessionRepository(database);
            var session = new SessionRecord(
                Guid.NewGuid(),
                "RainbowSixSiege",
                null,
                DateTimeOffset.UtcNow.AddMinutes(-1),
                null)
            {
                DetectionSource = "Windows process monitoring"
            };
            await repository.AddAsync(session);
            var endedAt = DateTimeOffset.UtcNow;

            Assert.True(await repository.EndAsync(session.Id, endedAt));
            Assert.False(await repository.EndAsync(session.Id, endedAt));
            var saved = Assert.Single(await repository.GetAllAsync());

            Assert.Equal(session.DetectionSource, saved.DetectionSource);
            Assert.Equal(endedAt.UtcDateTime, saved.EndedAtUtc?.UtcDateTime);
            Assert.Empty(await repository.GetOpenAsync());
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task DashboardRepositoryQueriesApplySqliteLimitsAndFindOlderCurrentSession()
    {
        var path = CreateDatabasePath();
        try
        {
            var database = new SqliteDatabase(path);
            await database.InitializeAsync();
            var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
            var sessionRepository = new SqliteSessionRepository(database);
            var historicalSessions = Enumerable.Range(0, 7)
                .Select(index => new SessionRecord(
                    Guid.NewGuid(),
                    "Roblox",
                    null,
                    now.AddDays(-index),
                    now.AddDays(-index).AddHours(1)))
                .ToArray();
            var currentSession = new SessionRecord(
                Guid.NewGuid(),
                "Rainbow Six Siege",
                null,
                now.AddDays(-20),
                null);
            foreach (var session in historicalSessions.Append(currentSession))
            {
                await sessionRepository.AddAsync(session);
            }

            var evidenceRepository = new SqliteEvidenceRepository(database);
            var evidence = Enumerable.Range(0, 7)
                .Select(index => new EvidenceRecord(
                    Guid.NewGuid(),
                    $"evidence-{index}.mp4",
                    $"evidence-{index}.mp4",
                    "Recording",
                    now.AddDays(-index),
                    now.AddDays(-index),
                    null))
                .ToArray();
            foreach (var item in evidence)
            {
                await evidenceRepository.AddAsync(item);
            }

            var recentSessions = await sessionRepository.GetRecentWithCurrentAsync(5);
            var recentEvidence = await evidenceRepository.GetRecentAsync(5);

            Assert.Equal(
                historicalSessions
                    .OrderByDescending(item => item.StartedAtUtc)
                    .Take(5)
                    .Append(currentSession)
                    .OrderByDescending(item => item.StartedAtUtc)
                    .ThenBy(item => item.Id)
                    .Select(item => item.Id),
                recentSessions.Select(item => item.Id));
            Assert.Equal(
                evidence.OrderByDescending(item => item.AddedAtUtc).Take(5).Select(item => item.Id),
                recentEvidence.Select(item => item.Id));
            Assert.Contains(currentSession.Id, recentSessions.Select(item => item.Id));
            Assert.Equal(
                new WorkspaceOverview(evidence.Length, historicalSessions.Length + 1, 0),
                await new SqliteWorkspaceRepository(database).GetOverviewAsync());
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => evidenceRepository.GetRecentAsync(0));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => sessionRepository.GetRecentWithCurrentAsync(0));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    private static string CreateDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"cheaterwatch-{Guid.NewGuid():N}.db");

    private static void DeleteDatabase(string path)
    {
        foreach (var file in new[] { path, $"{path}-shm", $"{path}-wal" })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }
}
