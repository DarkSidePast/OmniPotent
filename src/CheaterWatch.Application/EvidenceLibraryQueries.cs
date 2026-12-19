using CheaterWatch.Application.Models;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed class EvidenceLibraryQueries(
    IEvidenceRepository evidenceRepository,
    ISessionRepository sessionRepository,
    IVisualObservationRepository observationRepository,
    IAppSettingsStore settingsStore)
{
    private const int SessionFilterLimit = 100;
    private const int ObservationLimit = 50;

    public async Task<EvidenceLibraryPage> GetPageAsync(
        EvidencePageQuery query,
        CancellationToken cancellationToken = default)
    {
        var pageTask = evidenceRepository.GetPageAsync(query, cancellationToken);
        var sessionsTask = sessionRepository.GetRecentWithCurrentAsync(SessionFilterLimit, cancellationToken);
        var showPathsTask = settingsStore.GetBooleanAsync(
            AppSettingKeys.ShowFullEvidencePaths,
            defaultValue: false,
            cancellationToken);
        await Task.WhenAll(pageTask, sessionsTask, showPathsTask).ConfigureAwait(false);

        var sessions = await sessionsTask.ConfigureAwait(false);
        var sessionFilters = sessions
            .Select(session => new EvidenceSessionFilterOption(
                session.Id,
                $"{session.Game} · {session.StartedAtUtc:MMM d, yyyy HH:mm} UTC · {session.Id.ToString("N")[..8]}"))
            .Prepend(new EvidenceSessionFilterOption(null, "All sessions"))
            .ToArray();
        return new EvidenceLibraryPage(
            await pageTask.ConfigureAwait(false),
            sessionFilters,
            await showPathsTask.ConfigureAwait(false));
    }

    public async Task<EvidenceDetails> GetDetailsAsync(
        EvidencePageEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var observations = await observationRepository.GetByEvidenceIdAsync(
            entry.Evidence.Id,
            ObservationLimit + 1,
            cancellationToken).ConfigureAwait(false);
        TimeSpan? sessionOffset = entry.Session is { } session &&
                                  entry.Evidence.CapturedAtUtc >= session.StartedAtUtc
            ? entry.Evidence.CapturedAtUtc - session.StartedAtUtc
            : null;

        return new EvidenceDetails(
            entry,
            observations.Take(ObservationLimit).ToArray(),
            sessionOffset,
            observations.Count > ObservationLimit);
    }
}
