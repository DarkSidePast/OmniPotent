using CheaterWatch.Application;
using CheaterWatch.Core.Models;
using StbImageNext;
using StbImageNext.Encoders;

namespace CheaterWatch.Tests;

public sealed class FrameDifferenceEngineTests
{
    [Fact]
    public void IdenticalFramesHaveNoDifference()
    {
        var frame = CreateFrame(2, 2, static (_, _) => Pixel(25, 50, 75, 255));

        var result = new FrameDifferenceEngine().Compare(frame, frame);

        Assert.True(result.AreIdentical);
        Assert.Equal(0, result.ChangedPixelPercentage);
        Assert.Equal(0, result.NormalizedDifferenceScore);
    }

    [Fact]
    public void CompletelyDifferentFramesHaveMaximumDifference()
    {
        var transparentBlack = CreateFrame(2, 2, static (_, _) => Pixel(0, 0, 0, 0));
        var opaqueWhite = CreateFrame(2, 2, static (_, _) => Pixel(255, 255, 255, 255));

        var result = new FrameDifferenceEngine().Compare(transparentBlack, opaqueWhite);

        Assert.False(result.AreIdentical);
        Assert.Equal(100, result.ChangedPixelPercentage);
        Assert.Equal(1, result.NormalizedDifferenceScore);
    }

    [Fact]
    public void PartiallyChangedFramesReportChangedPixelPercentageAndMeanDifference()
    {
        var unchanged = CreateFrame(2, 2, static (_, _) => Pixel(0, 0, 0, 0));
        var oneChangedPixel = CreateFrame(
            2,
            2,
            static (x, y) => x == 0 && y == 0
                ? Pixel(255, 255, 255, 255)
                : Pixel(0, 0, 0, 0));

        var result = new FrameDifferenceEngine().Compare(unchanged, oneChangedPixel);

        Assert.False(result.AreIdentical);
        Assert.Equal(25, result.ChangedPixelPercentage);
        Assert.Equal(0.25, result.NormalizedDifferenceScore);
    }

    [Fact]
    public void PixelDifferenceSensitivityControlsChangedPixelCount()
    {
        var darker = CreateFrame(1, 1, static (_, _) => Pixel(100, 100, 100, 255));
        var lighter = CreateFrame(1, 1, static (_, _) => Pixel(110, 110, 110, 255));

        var sensitiveResult = new FrameDifferenceEngine(0.03).Compare(darker, lighter);
        var lessSensitiveResult = new FrameDifferenceEngine(0.05).Compare(darker, lighter);

        Assert.Equal(100, sensitiveResult.ChangedPixelPercentage);
        Assert.Equal(0, lessSensitiveResult.ChangedPixelPercentage);
        Assert.Equal(sensitiveResult.NormalizedDifferenceScore, lessSensitiveResult.NormalizedDifferenceScore);
        Assert.False(lessSensitiveResult.AreIdentical);
    }

    [Fact]
    public void InvalidEncodedImageDataThrowsInvalidDataException()
    {
        var invalidFrame = CreateFrameData(1, 1, [1, 2, 3]);
        var truncatedPng = CreateFrameData(
            1,
            1,
            [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0]);
        var validFrame = CreateFrame(1, 1, static (_, _) => Pixel(0, 0, 0, 255));

        var engine = new FrameDifferenceEngine();
        Assert.Throws<InvalidDataException>(() => engine.Compare(invalidFrame, validFrame));
        Assert.Throws<InvalidDataException>(() => engine.Compare(truncatedPng, validFrame));
    }

    [Fact]
    public void FramesWithDifferentDimensionsAreRejected()
    {
        var firstFrame = CreateFrame(1, 1, static (_, _) => Pixel(0, 0, 0, 255));
        var secondFrame = CreateFrame(2, 1, static (_, _) => Pixel(0, 0, 0, 255));

        Assert.Throws<ArgumentException>(() =>
            new FrameDifferenceEngine().Compare(firstFrame, secondFrame));
    }

    [Fact]
    public void ComparisonIsDeterministic()
    {
        var firstFrame = CreateFrame(2, 2, static (_, _) => Pixel(10, 20, 30, 255));
        var secondFrame = CreateFrame(
            2,
            2,
            static (x, y) => x == y
                ? Pixel(100, 120, 140, 255)
                : Pixel(10, 20, 30, 255));
        var engine = new FrameDifferenceEngine(0.1);

        var firstResult = engine.Compare(firstFrame, secondFrame);
        var secondResult = engine.Compare(firstFrame, secondFrame);

        Assert.Equal(firstResult, secondResult);
    }

    private static GameplayFrame CreateFrame(
        int width,
        int height,
        Func<int, int, (byte Red, byte Green, byte Blue, byte Alpha)> pixelFactory)
    {
        var pixels = new byte[width * height * 4];
        var pixelOffset = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = pixelFactory(x, y);
                pixels[pixelOffset++] = pixel.Red;
                pixels[pixelOffset++] = pixel.Green;
                pixels[pixelOffset++] = pixel.Blue;
                pixels[pixelOffset++] = pixel.Alpha;
            }
        }

        var encoded = PngEncoder.EncodeToByteArray(
            pixels,
            width,
            height,
            ColorComponents.RedGreenBlueAlpha);
        return CreateFrameData(width, height, encoded);
    }

    private static (byte Red, byte Green, byte Blue, byte Alpha) Pixel(
        byte red,
        byte green,
        byte blue,
        byte alpha) =>
        (red, green, blue, alpha);

    private static GameplayFrame CreateFrameData(int width, int height, byte[] encodedImage) =>
        new(
            Guid.NewGuid(),
            null,
            TimeSpan.Zero,
            DateTimeOffset.UnixEpoch,
            width,
            height,
            "image/png",
            encodedImage);
}
