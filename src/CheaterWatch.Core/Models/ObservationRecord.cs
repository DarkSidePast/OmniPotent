namespace CheaterWatch.Core.Models;

public enum AssessmentOutcome
{
    Inconclusive,
    Supported,
    Unsubstantiated
}

public sealed record ObservationRecord(
    Guid Id,
    Guid? SessionId,
    string Observation,
    AssessmentOutcome? Assessment,
    DateTimeOffset ObservedAtUtc);
