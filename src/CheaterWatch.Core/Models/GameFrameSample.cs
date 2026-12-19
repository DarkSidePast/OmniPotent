namespace CheaterWatch.Core.Models;

/// <summary>
/// A sampled frame copied from the capture source. Pixel rows are BGRA32 and separated by <see cref="Stride"/> bytes.
/// </summary>
public sealed record GameFrameSample(
    DateTimeOffset CapturedAtUtc,
    int FrameNumber,
    int Width,
    int Height,
    int Stride,
    ReadOnlyMemory<byte> Bgra32Pixels);
