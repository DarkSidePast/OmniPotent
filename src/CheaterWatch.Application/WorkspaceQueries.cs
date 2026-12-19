using CheaterWatch.Core.Abstractions;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed class WorkspaceQueries(
    IEvidenceRepository evidenceRepository,
    IAppSettingsStore settingsStore,
    IWorkspaceRepository workspaceRepository,
    ISessionRepository sessionRepository,
    IVisualObservationRepository observationRepository)
{
    private const int RecentItemLimit = 5;

    public async Task<WorkspaceDashboard> GetDashboardAsync(
        CancellationToken cancellationToken = default)
    {
        var overviewTask = workspaceRepository.GetOverviewAsync(cancellationToken);
        var evidenceTask = evidenceRepository.GetRecentAsync(RecentItemLimit, cancellationToken);
        var sessionsTask = sessionRepository.GetRecentWithCurrentAsync(RecentItemLimit, cancellationToken);
        var observationsTask = observationRepository.GetRecentAsync(RecentItemLimit, cancellationToken);

        await Task.WhenAll(
            overviewTask,
            evidenceTask,
            sessionsTask,
            observationsTask).ConfigureAwait(false);

        var sessions = await sessionsTask.ConfigureAwait(false);
        return new WorkspaceDashboard(
            await overviewTask.ConfigureAwait(false),
            sessions.FirstOrDefault(session => session.EndedAtUtc is null),
            sessions.Take(RecentItemLimit).ToArray(),
            await evidenceTask.ConfigureAwait(false),
            await observationsTask.ConfigureAwait(false));
    }

    public async Task<EvidenceLibrary> GetEvidenceLibraryAsync(
        CancellationToken cancellationToken = default)
    {
        var recordsTask = evidenceRepository.GetAllAsync(cancellationToken);
        var showPathsTask = settingsStore.GetBooleanAsync(
            AppSettingKeys.ShowFullEvidencePaths,
            defaultValue: false,
            cancellationToken);

        await Task.WhenAll(recordsTask, showPathsTask).ConfigureAwait(false);
        return new EvidenceLibrary(
            await recordsTask.ConfigureAwait(false),
            await showPathsTask.ConfigureAwait(false));
    }
}
