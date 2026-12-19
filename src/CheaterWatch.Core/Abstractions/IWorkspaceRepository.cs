using CheaterWatch.Core.Models;

namespace CheaterWatch.Core.Abstractions;

public interface IWorkspaceRepository
{
    Task<WorkspaceOverview> GetOverviewAsync(CancellationToken cancellationToken = default);
}
