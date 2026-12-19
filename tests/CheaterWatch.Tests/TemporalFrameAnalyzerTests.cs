using CheaterWatch.Application;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using StbImageNext;
using StbImageNext.Encoders;

namespace CheaterWatch.Tests;

public sealed class TemporalFrameAnalyzerTests
{
    private static readonly Guid EvidenceId = Guid.Parse("df88c58b-889e-4262-8a8b-5db44e92ff2e");
    private static readonly Guid SessionId = Guid.Parse("68df9ab7-fcc4-45ed-8a4c-a9caf599f6e1");
    private static readonly DateTimeOffset CapturedAtUtc = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    [Fact]
    public void IdenticalSequenceTracksConsecutiveFramesAndZeroDifferences()
    {
        var analyzer = CreateAnalyzer();
        var metrics = AddFrames(analyzer, [10, 10, 10, 10]);

        Assert.Equal(4, metrics.FramesAnalyzed);
        Assert.Equal(3, metrics.DifferencesAnalyzed);
        Assert.Equal(4, metrics.ConsecutiveIdenticalFrameCount);
        Assert.Equal(4, metrics.MaximumConsecutiveIdenticalFrameCount);
        Assert.Equal(0, metrics.AverageChangedPixelPercentage);
        Assert.Equal(0, metrics.AverageNormalizedDifferenceScore);
        Assert.All(metrics.RecentDifferences, difference => Assert.True(difference.AreIdentical));
    }

    [Fact]
    public void GraduallyChangingSequenceTracksDifferenceMetricsOverTime()
    {
        var analyzer = CreateAnalyzer(new FrameDifferenceEngine(0.02));
        var metrics = AddFrames(analyzer, [0, 10, 20, 30, 40]);

        Assert.Equal(4, metrics.DifferencesAnalyzed);
        Assert.Equal(100, metrics.AverageChangedPixelPercentage);
        Assert.Equal(30d / (4 * 255), metrics.AverageNormalizedDifferenceScore);
        Assert.All(metrics.RecentDifferences, difference =>
        {
            Assert.False(difference.IsAbruptTransition);
            Assert.Equal(30d / (4 * 255), difference.NormalizedDifferenceScore);
        });
    }

    [Fact]
    public void AbruptTransitionIsRecordedWithItsFrameAssociationAndTimestamps()
    {
        var analyzer = CreateAnalyzer(options: new TemporalFrameAnalyzerOptions
        {
            AbruptTransitionThreshold = 0.5
        });

        analyzer.AnalyzeFrame(CreateFrame(0, 0));
        var metrics = analyzer.AnalyzeFrame(CreateFrame(255, 1));

        var transition = Assert.IsType<TemporalFrameDifferenceMetric>(metrics.LastAbruptTransition);
        Assert.Equal(1, metrics.AbruptTransitionCount);
        Assert.True(transition.IsAbruptTransition);
        Assert.Equal(EvidenceId, transition.EvidenceId);
        Assert.Equal(SessionId, transition.SessionId);
        Assert.Equal(TimeSpan.FromSeconds(1), transition.RecordingOffset);
        Assert.Equal(CapturedAtUtc.AddSeconds(1), transition.CapturedAtUtc);
    }

    [Fact]
    public void SustainedStaticSequenceTracksOneLowChangeInterval()
    {
        var analyzer = CreateAnalyzer(options: new TemporalFrameAnalyzerOptions
        {
            LowChangePixelPercentageThreshold = 0,
            SustainedLowChangeDuration = TimeSpan.FromSeconds(2)
        });
        var metrics = AddFrames(analyzer, [0, 0, 0, 0]);

        Assert.Equal(1, metrics.SustainedLowChangeIntervalCount);
        Assert.Equal(TimeSpan.FromSeconds(3), metrics.CurrentLowChangeDuration);
        Assert.Equal(TimeSpan.FromSeconds(3), metrics.LongestLowChangeDuration);
        Assert.True(metrics.RecentDifferences[^1].IsSustainedLowChange);
    }

    [Fact]
    public void OutOfOrderFramesAreRejectedWithoutAdvancingAnalyzerState()
    {
        var analyzer = CreateAnalyzer();
        var firstMetrics = analyzer.AnalyzeFrame(CreateFrame(0, 2));

        Assert.Throws<InvalidDataException>(() => analyzer.AnalyzeFrame(CreateFrame(10, 1)));

        var nextMetrics = analyzer.AnalyzeFrame(CreateFrame(10, 3));
        Assert.Equal(1, firstMetrics.FramesAnalyzed);
        Assert.Equal(2, nextMetrics.FramesAnalyzed);
        Assert.Equal(TimeSpan.FromSeconds(3), nextMetrics.LastRecordingOffset);
    }

    [Fact]
    public void DuplicateRecordingOffsetsAndCaptureTimestampsAreRejected()
    {
        var duplicateOffsetAnalyzer = CreateAnalyzer();
        duplicateOffsetAnalyzer.AnalyzeFrame(CreateFrame(0, 0));
        Assert.Throws<InvalidDataException>(() => duplicateOffsetAnalyzer.AnalyzeFrame(CreateFrame(10, 0)));

        var duplicateTimestampAnalyzer = CreateAnalyzer();
        duplicateTimestampAnalyzer.AnalyzeFrame(CreateFrame(0, 0));
        Assert.Throws<InvalidDataException>(() =>
            duplicateTimestampAnalyzer.AnalyzeFrame(CreateFrame(10, 1, CapturedAtUtc)));
    }

    [Fact]
    public void FramesFromDifferentEvidenceOrSessionsAreRejected()
    {
        var analyzer = CreateAnalyzer();
        analyzer.AnalyzeFrame(CreateFrame(0, 0));

        var differentEvidence = CreateFrame(10, 1) with { EvidenceId = Guid.NewGuid() };
        Assert.Throws<InvalidDataException>(() => analyzer.AnalyzeFrame(differentEvidence));

        var differentSession = CreateFrame(10, 1) with { SessionId = Guid.NewGuid() };
        Assert.Throws<InvalidDataException>(() => analyzer.AnalyzeFrame(differentSession));

        var validNextFrame = analyzer.AnalyzeFrame(CreateFrame(10, 1));
        Assert.Equal(2, validNextFrame.FramesAnalyzed);
        Assert.Equal(EvidenceId, validNextFrame.EvidenceId);
        Assert.Equal(SessionId, validNextFrame.SessionId);
    }

    [Fact]
    public void RecentMetricHistoryRemainsWithinConfiguredBound()
    {
        var analyzer = CreateAnalyzer(options: new TemporalFrameAnalyzerOptions
        {
            MaximumRetainedMetrics = 3
        });
        var frames = Enumerable.Range(0, 20).Select(index => (byte)index).ToArray();

        var metrics = AddFrames(analyzer, frames);

        Assert.Equal(20, metrics.FramesAnalyzed);
        Assert.Equal(19, metrics.DifferencesAnalyzed);
        Assert.Equal(3, metrics.RecentDifferences.Count);
        Assert.Equal(TimeSpan.FromSeconds(16), metrics.RecentDifferences[0].PreviousRecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(19), metrics.RecentDifferences[^1].RecordingOffset);
    }

    [Fact]
    public void RecentMetricHistoryLimitCannotExceedConfiguredMaximum()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateAnalyzer(options: new TemporalFrameAnalyzerOptions
        {
            MaximumRetainedMetrics = 4097
        }));
    }

    [Fact]
    public void RepeatedAnalysisProducesDeterministicMetrics()
    {
        var frames = new[] { CreateFrame(0, 0), CreateFrame(10, 1), CreateFrame(255, 2) };
        var first = Analyze(frames);
        var second = Analyze(frames);

        Assert.Equal(first.EvidenceId, second.EvidenceId);
        Assert.Equal(first.SessionId, second.SessionId);
        Assert.Equal(first.FramesAnalyzed, second.FramesAnalyzed);
        Assert.Equal(first.DifferencesAnalyzed, second.DifferencesAnalyzed);
        Assert.Equal(first.AverageChangedPixelPercentage, second.AverageChangedPixelPercentage);
        Assert.Equal(first.AverageNormalizedDifferenceScore, second.AverageNormalizedDifferenceScore);
        Assert.Equal(first.AbruptTransitionCount, second.AbruptTransitionCount);
        Assert.Equal(first.SustainedLowChangeIntervalCount, second.SustainedLowChangeIntervalCount);
        Assert.Equal(first.RecentDifferences, second.RecentDifferences);
    }

    private static TemporalFrameAnalyzer CreateAnalyzer(
        IFrameDifferenceEngine? differenceEngine = null,
        TemporalFrameAnalyzerOptions? options = null) =>
        new(differenceEngine ?? new FrameDifferenceEngine(), options);

    private static TemporalFrameAnalysisMetrics AddFrames(
        TemporalFrameAnalyzer analyzer,
        IReadOnlyList<byte> values)
    {
        TemporalFrameAnalysisMetrics? metrics = null;
        for (var index = 0; index < values.Count; index++)
        {
            metrics = analyzer.AnalyzeFrame(CreateFrame(values[index], index));
        }

        return Assert.IsType<TemporalFrameAnalysisMetrics>(metrics);
    }

    private static TemporalFrameAnalysisMetrics Analyze(IEnumerable<GameplayFrame> frames)
    {
        var analyzer = CreateAnalyzer();
        TemporalFrameAnalysisMetrics? metrics = null;
        foreach (var frame in frames)
        {
            metrics = analyzer.AnalyzeFrame(frame);
        }

        return Assert.IsType<TemporalFrameAnalysisMetrics>(metrics);
    }

    private static GameplayFrame CreateFrame(
        byte intensity,
        int recordingOffsetSeconds,
        DateTimeOffset? capturedAtUtc = null)
    {
        var pixels = new byte[] { intensity, intensity, intensity, byte.MaxValue };
        var encoded = PngEncoder.EncodeToByteArray(
            pixels,
            1,
            1,
            ColorComponents.RedGreenBlueAlpha);
        var recordingOffset = TimeSpan.FromSeconds(recordingOffsetSeconds);
        return new GameplayFrame(
            EvidenceId,
            SessionId,
            recordingOffset,
            capturedAtUtc ?? CapturedAtUtc.Add(recordingOffset),
            1,
            1,
            "image/png",
            encoded);
    }
}
