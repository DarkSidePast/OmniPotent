using CheaterWatch.Core.Models;

namespace CheaterWatch.Application.Models;

public enum RecordingState
{
    Starting,
    Recording,
    Finalizing,
    Stopped,
    Failed
}

public sealed record RecordingSnapshot(
    SupportedGame Game,
    Guid? SessionId,
    RecordingState State,
    DateTimeOffset? StartedAtUtc,
    string? OutputPath,
    string? Error);
