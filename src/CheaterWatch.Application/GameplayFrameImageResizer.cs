using StbImageNext;
using StbImageNext.Encoders;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public static class GameplayFrameImageResizer
{
    private const int ChannelCount = 4;
    private const int MaximumEncodedBytes = 32 * 1024 * 1024;
    private const long MaximumPixelCount = 33_177_600;
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static GameplayFrame Resize(GameplayFrame frame, int maximumDimension)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (maximumDimension is < 128 or > 2048)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDimension));
        }

        if (frame.Width <= 0 ||
            frame.Height <= 0 ||
            (long)frame.Width * frame.Height > MaximumPixelCount ||
            frame.EncodedImage.IsEmpty ||
            frame.EncodedImage.Length > MaximumEncodedBytes ||
            frame.EncodedImage.Length < PngSignature.Length ||
            !frame.EncodedImage.Span[..PngSignature.Length].SequenceEqual(PngSignature))
        {
            throw new InvalidDataException("The selected gameplay frame is not a supported PNG image.");
        }

        var sourceWidth = frame.Width;
        var sourceHeight = frame.Height;
        var scale = Math.Min(1d, maximumDimension / (double)Math.Max(sourceWidth, sourceHeight));
        if (scale == 1d)
        {
            return frame;
        }

        var destinationWidth = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        var destinationHeight = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        using var stream = new MemoryStream(frame.EncodedImage.ToArray(), writable: false);
        ImageInfo? imageInfo;
        try
        {
            imageInfo = ImageInfo.FromStream(stream);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidDataException("The selected gameplay frame contains invalid PNG data.", exception);
        }

        if (imageInfo is null ||
            imageInfo.Value.Width != sourceWidth ||
            imageInfo.Value.Height != sourceHeight)
        {
            throw new InvalidDataException("The selected gameplay frame dimensions do not match its PNG data.");
        }

        stream.Position = 0;
        ImageResult image;
        try
        {
            image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidDataException("The selected gameplay frame could not be decoded.", exception);
        }

        if (image.Data.Length != checked(sourceWidth * sourceHeight * ChannelCount))
        {
            throw new InvalidDataException("The selected gameplay frame has an invalid decoded pixel buffer.");
        }

        var resizedPixels = ResizeBilinear(
            image.Data,
            sourceWidth,
            sourceHeight,
            destinationWidth,
            destinationHeight);
        var encodedImage = PngEncoder.EncodeToByteArray(
            resizedPixels,
            destinationWidth,
            destinationHeight,
            ColorComponents.RedGreenBlueAlpha);

        return frame with
        {
            Width = destinationWidth,
            Height = destinationHeight,
            EncodedImage = encodedImage
        };
    }

    private static byte[] ResizeBilinear(
        byte[] source,
        int sourceWidth,
        int sourceHeight,
        int destinationWidth,
        int destinationHeight)
    {
        var destination = new byte[checked(destinationWidth * destinationHeight * ChannelCount)];
        var xScale = (sourceWidth - 1d) / Math.Max(1, destinationWidth - 1);
        var yScale = (sourceHeight - 1d) / Math.Max(1, destinationHeight - 1);

        for (var y = 0; y < destinationHeight; y++)
        {
            var sourceY = y * yScale;
            var top = (int)sourceY;
            var bottom = Math.Min(top + 1, sourceHeight - 1);
            var verticalWeight = sourceY - top;
            for (var x = 0; x < destinationWidth; x++)
            {
                var sourceX = x * xScale;
                var left = (int)sourceX;
                var right = Math.Min(left + 1, sourceWidth - 1);
                var horizontalWeight = sourceX - left;
                var topLeft = (top * sourceWidth + left) * ChannelCount;
                var topRight = (top * sourceWidth + right) * ChannelCount;
                var bottomLeft = (bottom * sourceWidth + left) * ChannelCount;
                var bottomRight = (bottom * sourceWidth + right) * ChannelCount;
                var destinationOffset = (y * destinationWidth + x) * ChannelCount;

                for (var channel = 0; channel < ChannelCount; channel++)
                {
                    var upper = Lerp(source[topLeft + channel], source[topRight + channel], horizontalWeight);
                    var lower = Lerp(source[bottomLeft + channel], source[bottomRight + channel], horizontalWeight);
                    destination[destinationOffset + channel] = (byte)Math.Clamp(
                        (int)Math.Round(Lerp(upper, lower, verticalWeight)),
                        byte.MinValue,
                        byte.MaxValue);
                }
            }
        }

        return destination;
    }

    private static double Lerp(double first, double second, double weight) =>
        first + (second - first) * weight;
}
