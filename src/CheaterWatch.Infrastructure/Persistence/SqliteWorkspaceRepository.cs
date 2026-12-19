using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Infrastructure.Persistence;

public sealed class SqliteWorkspaceRepository(SqliteDatabase database) : IWorkspaceRepository
{
    public async Task<WorkspaceOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                (SELECT COUNT(*) FROM EvidenceRecords),
                (SELECT COUNT(*) FROM Sessions),
                (SELECT COUNT(*) FROM Observations WHERE AnalysisRunId IS NOT NULL),
                (SELECT COUNT(*) FROM Observations
                    WHERE AnalysisRunId IS NOT NULL
                        AND ReviewStatus NOT IN ('Dismissed', 'InsufficientEvidence', 'Contradicted'));
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The workspace summary query returned no result.");
        }

        return new WorkspaceOverview(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
        {
            ActiveClaimCount = reader.GetInt64(3)
        };
    }
}
