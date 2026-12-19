using System.Globalization;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed class SessionHistoryQueries(
    ISessionHistoryRepository sessionHistoryRepository,
    IEvidenceRepository evidenceRepository,
    IVisualObservationRepository observationRepository)
{
    private const int RelatedRecordLimit = 50;

    public Task<SessionHistoryPage> GetPageAsync(
        SessionHistoryQuery query,
        CancellationToken cancellationToken = default) =>
        sessionHistoryRepository.GetPageAsync(query, cancellationToken);

    public async Task<SessionDetails> GetDetailsAsync(
        SessionHistoryEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();

        var evidenceTask = evidenceRepository.GetBySessionIdAsync(
            entry.Session.Id,
            RelatedRecordLimit + 1,
            cancellationToken);
        var observationsTask = observationRepository.GetBySessionIdAsync(
            entry.Session.Id,
            RelatedRecordLimit + 1,
            cancellationToken);
        await Task.WhenAll(evidenceTask, observationsTask).ConfigureAwait(false);

        var evidence = (await evidenceTask.ConfigureAwait(false)).Take(RelatedRecordLimit).ToArray();
        var observations = (await observationsTask.ConfigureAwait(false)).Take(RelatedRecordLimit).ToArray();
        var timeline = new List<SessionTimelineEntry>
        {
            new(
                entry.Session.StartedAtUtc,
                "Session started",
                $"{entry.Session.Game} - {entry.Session.DetectionSource}")
        };

        if (entry.Session.EndedAtUtc is { } endedAtUtc)
        {
            timeline.Add(new SessionTimelineEntry(endedAtUtc, "Session ended", "Monitoring session completed."));
        }

        timeline.AddRange(evidence.Select(item => new SessionTimelineEntry(
            item.CapturedAtUtc,
            "Evidence recorded",
            item.Description ?? item.FileName,
            item.Id)));
        timeline.AddRange(observations.Select(item => new SessionTimelineEntry(
            item.ObservedAtUtc,
            "Gameplay observation",
            $"{item.Category}: {item.Description}",
            item.EvidenceId)));

        var endTime = entry.Session.EndedAtUtc ?? DateTimeOffset.UtcNow;
        var duration = endTime >= entry.Session.StartedAtUtc
            ? endTime - entry.Session.StartedAtUtc
            : TimeSpan.Zero;

        return new SessionDetails(
            entry,
            evidence,
            observations,
            timeline.OrderBy(item => item.TimestampUtc).ThenBy(item => item.Title, StringComparer.Ordinal).ToArray(),
            duration.ToString("g", CultureInfo.InvariantCulture),
            entry.EvidenceCount > evidence.Length,
            entry.ObservationCount > observations.Length);
    }
}
