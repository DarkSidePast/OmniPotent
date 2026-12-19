namespace CheaterWatch.Core.Models;

public sealed class KinematicWindow
{
    public const int RequiredFrameCount = 29;

    public Guid RecordingId { get; }

    public IReadOnlyList<KinematicFrame> Frames { get; }

    public KinematicWindow(Guid recordingId, IEnumerable<KinematicFrame> frames)
    {
        if (recordingId == Guid.Empty)
        {
            throw new ArgumentException("A kinematic window must identify its recording.", nameof(recordingId));
        }

        ArgumentNullException.ThrowIfNull(frames);

        var frameArray = frames.ToArray();
        if (frameArray.Length != RequiredFrameCount)
        {
            throw new ArgumentException(
                $"A kinematic window must contain exactly {RequiredFrameCount} frames.",
                nameof(frames));
        }

        RecordingId = recordingId;
        Frames = Array.AsReadOnly(frameArray);
    }
}
