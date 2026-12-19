using CheaterWatch.Core.Models;
using StbImageNext;

namespace CheaterWatch.Application;

/// <summary>Compares the decoded pixels of two extracted gameplay frames.</summary>
public interface IFrameDifferenceEngine
{
    FrameDifferenceResult Compare(GameplayFrame firstFrame, GameplayFrame secondFrame);
}

/// <param name="ChangedPixelPercentage">Percentage of pixels whose largest channel delta exceeds the configured sensitivity.</param>
/// <param name="NormalizedDifferenceScore">Mean absolute RGBA channel difference normalized to the range 0 through 1.</param>
/// <param name="AreIdentical">Whether the decoded RGBA pixels match exactly.</param>
public sealed record FrameDifferenceResult(
    double ChangedPixelPercentage,
    double NormalizedDifferenceScore,
    bool AreIdentical);

/// <summary>
/// Compares consecutive PNG frames using CPU-only RGBA pixel differences.
/// Sensitivity is the normalized per-channel threshold for counting a pixel as changed.
/// </summary>
public sealed class FrameDifferenceEngine : IFrameDifferenceEngine
{
    private const int MaximumEncodedImageBytes = 32 * 1024 * 1024;
    private const long MaximumPixelCount = 33_177_600;
    private const int ChannelCount = 4;
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private readonly double _pixelDifferenceSensitivity;

    public FrameDifferenceEngine(double pixelDifferenceSensitivity = 0.05)
    {
        if (!double.IsFinite(pixelDifferenceSensitivity) ||
            pixelDifferenceSensitivity is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pixelDifferenceSensitivity),
                "Sensitivity must be a finite value between 0 and 1.");
        }

        _pixelDifferenceSensitivity = pixelDifferenceSensitivity;
    }

    public FrameDifferenceResult Compare(GameplayFrame firstFrame, GameplayFrame secondFrame)
    {
        ArgumentNullException.ThrowIfNull(firstFrame);
        ArgumentNullException.ThrowIfNull(secondFrame);

        if (firstFrame.Width != secondFrame.Width || firstFrame.Height != secondFrame.Height)
        {
            throw new ArgumentException("Frames must have identical dimensions.", nameof(secondFrame));
        }

        var firstImage = Decode(firstFrame, nameof(firstFrame));
        var secondImage = Decode(secondFrame, nameof(secondFrame));

        if (firstImage.Width != secondImage.Width || firstImage.Height != secondImage.Height)
        {
            throw new ArgumentException("Decoded frames must have identical dimensions.", nameof(secondFrame));
        }

        var pixelCount = (long)firstImage.Width * firstImage.Height;
        long changedPixelCount = 0;
        long totalChannelDifference = 0;
        var areIdentical = true;
        var pixelOffset = 0;

        for (var y = 0; y < firstImage.Height; y++)
        {
            for (var x = 0; x < firstImage.Width; x++)
            {
                var redDifference = Math.Abs(firstImage.Data[pixelOffset] - secondImage.Data[pixelOffset]);
                var greenDifference = Math.Abs(firstImage.Data[pixelOffset + 1] - secondImage.Data[pixelOffset + 1]);
                var blueDifference = Math.Abs(firstImage.Data[pixelOffset + 2] - secondImage.Data[pixelOffset + 2]);
                var alphaDifference = Math.Abs(firstImage.Data[pixelOffset + 3] - secondImage.Data[pixelOffset + 3]);
                var maximumChannelDifference = Math.Max(
                    Math.Max(redDifference, greenDifference),
                    Math.Max(blueDifference, alphaDifference));

                totalChannelDifference += redDifference + greenDifference + blueDifference + alphaDifference;
                areIdentical &= maximumChannelDifference == 0;
                if (maximumChannelDifference / (double)byte.MaxValue > _pixelDifferenceSensitivity)
                {
                    changedPixelCount++;
                }

                pixelOffset += ChannelCount;
            }
        }

        return new FrameDifferenceResult(
            changedPixelCount * 100d / pixelCount,
            totalChannelDifference / (pixelCount * ChannelCount * (double)byte.MaxValue),
            areIdentical);
    }

    private static ImageResult Decode(GameplayFrame frame, string parameterName)
    {
        if (frame.Width <= 0 ||
            frame.Height <= 0 ||
            (long)frame.Width * frame.Height > MaximumPixelCount ||
            string.IsNullOrWhiteSpace(frame.MediaType) ||
            !string.Equals(frame.MediaType, "image/png", StringComparison.OrdinalIgnoreCase) ||
            frame.EncodedImage.IsEmpty ||
            frame.EncodedImage.Length > MaximumEncodedImageBytes)
        {
            throw new InvalidDataException($"{parameterName} does not contain supported PNG frame data.");
        }

        var encodedImage = frame.EncodedImage.Span;
        if (encodedImage.Length < PngSignature.Length ||
            !encodedImage[..PngSignature.Length].SequenceEqual(PngSignature))
        {
            throw new InvalidDataException($"{parameterName} is not a valid PNG image.");
        }

        var encodedBytes = encodedImage.ToArray();
        using var stream = new MemoryStream(encodedBytes, writable: false);
        ImageInfo? imageInfo;
        try
        {
            imageInfo = ImageInfo.FromStream(stream);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidDataException($"{parameterName} contains invalid PNG image data.", exception);
        }

        if (imageInfo is null ||
            imageInfo.Value.Width != frame.Width ||
            imageInfo.Value.Height != frame.Height ||
            (long)imageInfo.Value.Width * imageInfo.Value.Height > MaximumPixelCount)
        {
            throw new InvalidDataException(
                $"{parameterName} dimensions do not match supported PNG frame bounds.");
        }

        stream.Position = 0;
        ImageResult image;
        try
        {
            image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidDataException($"{parameterName} contains invalid PNG image data.", exception);
        }

        if (image.Width != frame.Width ||
            image.Height != frame.Height ||
            image.Data.Length != checked(frame.Width * frame.Height * ChannelCount))
        {
            throw new InvalidDataException($"{parameterName} dimensions or pixel data do not match its PNG data.");
        }

        return image;
    }
}
