namespace CheaterWatch.Core.Models;

public sealed record KinematicFrame(
    DateTimeOffset CapturedAtUtc,
    TimeSpan RecordingOffset,
    float CursorX,
    float CursorY,
    float TargetX,
    float TargetY,
    string CoordinateSpace,
    string Source);
