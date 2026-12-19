using CheaterWatch.Application;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Tests;

public sealed class VisualEventSegmenterTests
{
    private static readonly Guid EvidenceId = Guid.Parse("df88c58b-889e-4262-8a8b-5db44e92ff2e");
    private static readonly Guid SessionId = Guid.Parse("68df9ab7-fcc4-45ed-8a4c-a9caf599f6e1");
    private static readonly DateTimeOffset CapturedAtUtc = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    [Fact]
    public void SingleAbruptTransitionProducesTimestampedEventOnCompletion()
    {
        var segmenter = new VisualEventSegmenter();
        Assert.Null(segmenter.AddMetric(CreateMetric(0, 0.25, 0.8, 70, abrupt: true)));

        var segment = Assert.IsType<VisualEventSegment>(segmenter.Complete());

        Assert.Equal(EvidenceId, segment.EvidenceId);
        Assert.Equal(SessionId, segment.SessionId);
        Assert.Equal(TimeSpan.Zero, segment.StartRecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(0.25), segment.EndRecordingOffset);
        Assert.Equal(CapturedAtUtc, segment.StartCapturedAtUtc);
        Assert.Equal(CapturedAtUtc.AddSeconds(0.25), segment.EndCapturedAtUtc);
        Assert.Equal(0.8, segment.PeakNormalizedDifferenceScore);
        Assert.Equal(0.8, segment.AverageNormalizedDifferenceScore);
        Assert.Equal(1, segment.ContributingFrameComparisons);
        Assert.True(segment.ContainsAbruptTransition);
        Assert.False(segment.IsSustainedActivity);
    }

    [Fact]
    public void SustainedActivityIsDistinguishedFromAnAbruptTransition()
    {
        var segmenter = new VisualEventSegmenter(new VisualEventSegmenterOptions
        {
            SustainedActivityDuration = TimeSpan.FromSeconds(1)
        });

        segmenter.AddMetric(CreateMetric(0, 0.5, 0.1, 10));
        segmenter.AddMetric(CreateMetric(0.5, 1, 0.2, 20));
        segmenter.AddMetric(CreateMetric(1, 1.5, 0.3, 30));

        var segment = Assert.IsType<VisualEventSegment>(segmenter.Complete());

        Assert.True(segment.IsSustainedActivity);
        Assert.False(segment.ContainsAbruptTransition);
        Assert.Equal(0.3, segment.PeakNormalizedDifferenceScore);
        Assert.InRange(segment.AverageNormalizedDifferenceScore, 0.199999, 0.200001);
        Assert.Equal(3, segment.ContributingFrameComparisons);
    }

    [Fact]
    public void NearbyActivityIsMergedAcrossShortQuietGap()
    {
        var segmenter = new VisualEventSegmenter(new VisualEventSegmenterOptions
        {
            QuietPeriod = TimeSpan.FromSeconds(1)
        });

        Assert.Null(segmenter.AddMetric(CreateMetric(0, 0.25, 0.1, 10)));
        Assert.Null(segmenter.AddMetric(CreateMetric(0.25, 0.5, 0, 0)));
        Assert.Null(segmenter.AddMetric(CreateMetric(0.5, 0.75, 0.2, 20)));

        var segment = Assert.IsType<VisualEventSegment>(segmenter.Complete());
        Assert.Equal(TimeSpan.Zero, segment.StartRecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(0.75), segment.EndRecordingOffset);
        Assert.Equal(2, segment.ContributingFrameComparisons);
        Assert.InRange(segment.AverageNormalizedDifferenceScore, 0.149999, 0.150001);
    }

    [Fact]
    public void ActivityAfterQuietPeriodProducesSeparateEvents()
    {
        var segmenter = new VisualEventSegmenter(new VisualEventSegmenterOptions
        {
            QuietPeriod = TimeSpan.FromSeconds(0.5)
        });

        Assert.Null(segmenter.AddMetric(CreateMetric(0, 0.25, 0.1, 10)));
        Assert.Null(segmenter.AddMetric(CreateMetric(0.25, 0.5, 0, 0)));
        var firstSegment = segmenter.AddMetric(CreateMetric(0.5, 0.75, 0, 0));
        Assert.Null(segmenter.AddMetric(CreateMetric(0.75, 1, 0.2, 20)));
        var secondSegment = segmenter.Complete();

        Assert.NotNull(firstSegment);
        Assert.NotNull(secondSegment);
        Assert.Equal(TimeSpan.Zero, firstSegment.StartRecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(0.25), firstSegment.EndRecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(0.75), secondSegment.StartRecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(1), secondSegment.EndRecordingOffset);
    }

    [Fact]
    public void CompletionEmitsFinalOpenEventAndIsIdempotent()
    {
        var segmenter = new VisualEventSegmenter();
        segmenter.AddMetric(CreateMetric(0, 0.25, 0.1, 10));

        var completed = segmenter.Complete();

        Assert.NotNull(completed);
        Assert.Null(segmenter.Complete());
        Assert.Throws<InvalidOperationException>(() =>
            segmenter.AddMetric(CreateMetric(0.25, 0.5, 0.1, 10)));
    }

    [Fact]
    public void EmptyInputAndRepeatedCompletionAreSafe()
    {
        var segmenter = new VisualEventSegmenter();

        Assert.Null(segmenter.Complete());
        Assert.Null(segmenter.Complete());
    }

    [Fact]
    public void ConfigurableThresholdsDetermineWhichMetricsContribute()
    {
        var segmenter = new VisualEventSegmenter(new VisualEventSegmenterOptions
        {
            MinimumNormalizedDifferenceScore = 0.3,
            MinimumChangedPixelPercentage = 40
        });

        Assert.Null(segmenter.AddMetric(CreateMetric(0, 0.25, 0.1, 10)));
        Assert.Null(segmenter.AddMetric(CreateMetric(0.25, 0.5, 0.4, 50)));
        var segment = Assert.IsType<VisualEventSegment>(segmenter.Complete());

        Assert.Equal(1, segment.ContributingFrameComparisons);
        Assert.Equal(TimeSpan.FromSeconds(0.25), segment.StartRecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(0.5), segment.EndRecordingOffset);
    }

    [Fact]
    public void EventHistoryIsNotRetainedAcrossManySegments()
    {
        var segmenter = new VisualEventSegmenter(new VisualEventSegmenterOptions
        {
            QuietPeriod = TimeSpan.FromSeconds(1)
        });
        var completedEvents = 0;

        for (var index = 0; index < 1000; index++)
        {
            var offset = TimeSpan.FromSeconds(index * 2);
            Assert.Null(segmenter.AddMetric(CreateMetric(
                offset.TotalSeconds,
                (offset + TimeSpan.FromSeconds(1)).TotalSeconds,
                0.1,
                10)));
            var closedEvent = segmenter.AddMetric(
                CreateMetric(
                    (offset + TimeSpan.FromSeconds(1)).TotalSeconds,
                    (offset + TimeSpan.FromSeconds(2)).TotalSeconds,
                    0,
                    0));
            Assert.NotNull(closedEvent);
            completedEvents++;
        }

        Assert.Equal(1000, completedEvents);
        Assert.Null(segmenter.Complete());
    }

    [Fact]
    public void RepeatedInputProducesTheSameEventsInRecordingOrder()
    {
        var metrics = new[]
        {
            CreateMetric(0, 0.25, 0.1, 10),
            CreateMetric(0.25, 0.5, 0, 0),
            CreateMetric(0.5, 0.75, 0, 0),
            CreateMetric(0.75, 1, 0.2, 20)
        };

        var firstRun = Segment(metrics);
        var secondRun = Segment(metrics);

        Assert.Equal(firstRun, secondRun);
        Assert.Equal(TimeSpan.Zero, firstRun[0].StartRecordingOffset);
        Assert.Equal(TimeSpan.FromSeconds(0.75), firstRun[1].StartRecordingOffset);
    }

    [Fact]
    public void OutOfOrderMetricsAreRejectedWithoutLosingActiveEvent()
    {
        var segmenter = new VisualEventSegmenter();
        segmenter.AddMetric(CreateMetric(0, 0.25, 0.1, 10));

        Assert.Throws<InvalidDataException>(() =>
            segmenter.AddMetric(CreateMetric(0.5, 0.75, 0.2, 20)));

        var segment = Assert.IsType<VisualEventSegment>(segmenter.Complete());
        Assert.Equal(1, segment.ContributingFrameComparisons);
        Assert.Equal(TimeSpan.FromSeconds(0.25), segment.EndRecordingOffset);
    }

    private static VisualEventSegment[] Segment(IEnumerable<TemporalFrameDifferenceMetric> metrics)
    {
        var segmenter = new VisualEventSegmenter(new VisualEventSegmenterOptions
        {
            QuietPeriod = TimeSpan.FromSeconds(0.5)
        });
        var segments = new List<VisualEventSegment>();
        foreach (var metric in metrics)
        {
            if (segmenter.AddMetric(metric) is { } completed)
            {
                segments.Add(completed);
            }
        }

        if (segmenter.Complete() is { } finalSegment)
        {
            segments.Add(finalSegment);
        }

        return segments.ToArray();
    }

    private static TemporalFrameDifferenceMetric CreateMetric(
        double previousOffsetSeconds,
        double offsetSeconds,
        double normalizedScore,
        double changedPixelPercentage,
        bool abrupt = false)
    {
        var previousOffset = TimeSpan.FromSeconds(previousOffsetSeconds);
        var offset = TimeSpan.FromSeconds(offsetSeconds);
        return new TemporalFrameDifferenceMetric(
            EvidenceId,
            SessionId,
            previousOffset,
            offset,
            CapturedAtUtc.Add(previousOffset),
            CapturedAtUtc.Add(offset),
            changedPixelPercentage,
            normalizedScore,
            1,
            AreIdentical: normalizedScore == 0,
            abrupt,
            IsLowChange: false,
            IsSustainedLowChange: false,
            LowChangeDuration: null);
    }
}
