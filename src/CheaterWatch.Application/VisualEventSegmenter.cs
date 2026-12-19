using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed record VisualEventSegmenterOptions
{
    public double MinimumNormalizedDifferenceScore { get; init; } = 0.02;
    public double MinimumChangedPixelPercentage { get; init; } = 1;
    public TimeSpan QuietPeriod { get; init; } = TimeSpan.FromMilliseconds(750);
    public TimeSpan SustainedActivityDuration { get; init; } = TimeSpan.FromSeconds(1);
}

public sealed record VisualEventSegment(
    Guid EvidenceId,
    Guid? SessionId,
    TimeSpan StartRecordingOffset,
    TimeSpan EndRecordingOffset,
    DateTimeOffset StartCapturedAtUtc,
    DateTimeOffset EndCapturedAtUtc,
    double PeakNormalizedDifferenceScore,
    double AverageNormalizedDifferenceScore,
    double PeakChangedPixelPercentage,
    double AverageChangedPixelPercentage,
    long ContributingFrameComparisons,
    bool ContainsAbruptTransition,
    bool IsSustainedActivity);

public sealed class VisualEventSegmenter
{
    private readonly VisualEventSegmenterOptions _options;
    private TemporalFrameDifferenceMetric? _lastMetric;
    private ActiveEvent? _activeEvent;
    private bool _isCompleted;

    public VisualEventSegmenter(VisualEventSegmenterOptions? options = null)
    {
        _options = options ?? new VisualEventSegmenterOptions();
        ValidateOptions(_options);
    }

    public VisualEventSegment? AddMetric(TemporalFrameDifferenceMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        if (_isCompleted)
        {
            throw new InvalidOperationException("The visual event segmenter has already been completed.");
        }

        ValidateMetric(metric);

        var isActivity = IsActivity(metric);
        VisualEventSegment? completedEvent = null;
        if (_activeEvent is not null)
        {
            var quietGap = isActivity
                ? metric.PreviousRecordingOffset - _activeEvent.EndRecordingOffset
                : metric.RecordingOffset - _activeEvent.EndRecordingOffset;
            if (quietGap >= _options.QuietPeriod)
            {
                completedEvent = _activeEvent.Build(_options.SustainedActivityDuration);
                _activeEvent = null;
            }
        }

        if (isActivity)
        {
            if (_activeEvent is null)
            {
                _activeEvent = new ActiveEvent(metric);
            }
            else
            {
                _activeEvent.Add(metric);
            }
        }

        _lastMetric = metric;
        return completedEvent;
    }

    public VisualEventSegment? Complete()
    {
        if (_isCompleted)
        {
            return null;
        }

        _isCompleted = true;
        var completedEvent = _activeEvent?.Build(_options.SustainedActivityDuration);
        _activeEvent = null;
        return completedEvent;
    }

    private bool IsActivity(TemporalFrameDifferenceMetric metric) =>
        metric.IsAbruptTransition ||
        (!metric.AreIdentical &&
         (metric.NormalizedDifferenceScore >= _options.MinimumNormalizedDifferenceScore ||
          metric.ChangedPixelPercentage >= _options.MinimumChangedPixelPercentage));

    private void ValidateMetric(TemporalFrameDifferenceMetric metric)
    {
        if (metric.EvidenceId == Guid.Empty ||
            metric.SessionId == Guid.Empty ||
            metric.PreviousRecordingOffset < TimeSpan.Zero ||
            metric.RecordingOffset <= metric.PreviousRecordingOffset ||
            metric.PreviousCapturedAtUtc >= metric.CapturedAtUtc ||
            !double.IsFinite(metric.ChangedPixelPercentage) ||
            metric.ChangedPixelPercentage is < 0 or > 100 ||
            !double.IsFinite(metric.NormalizedDifferenceScore) ||
            metric.NormalizedDifferenceScore is < 0 or > 1)
        {
            throw new InvalidDataException("The temporal frame metric has invalid timestamps, associations, or difference values.");
        }

        if (_lastMetric is not { } previousMetric)
        {
            return;
        }

        if (metric.EvidenceId != previousMetric.EvidenceId || metric.SessionId != previousMetric.SessionId)
        {
            throw new InvalidDataException("A visual event segment cannot span multiple evidence items or sessions.");
        }

        if (metric.PreviousRecordingOffset != previousMetric.RecordingOffset ||
            metric.PreviousCapturedAtUtc != previousMetric.CapturedAtUtc)
        {
            throw new InvalidDataException("Temporal frame metrics must be consecutive and ordered by recording offset.");
        }
    }

    private static void ValidateOptions(VisualEventSegmenterOptions options)
    {
        if (!double.IsFinite(options.MinimumNormalizedDifferenceScore) ||
            options.MinimumNormalizedDifferenceScore is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The minimum normalized difference score must be between 0 and 1.");
        }

        if (!double.IsFinite(options.MinimumChangedPixelPercentage) ||
            options.MinimumChangedPixelPercentage is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The minimum changed-pixel percentage must be between 0 and 100.");
        }

        if (options.QuietPeriod <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The quiet period must be positive.");
        }

        if (options.SustainedActivityDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The sustained activity duration must be positive.");
        }
    }

    private sealed class ActiveEvent(TemporalFrameDifferenceMetric firstMetric)
    {
        private double _totalNormalizedDifferenceScore = firstMetric.NormalizedDifferenceScore;
        private double _totalChangedPixelPercentage = firstMetric.ChangedPixelPercentage;

        public Guid EvidenceId { get; } = firstMetric.EvidenceId;
        public Guid? SessionId { get; } = firstMetric.SessionId;
        public TimeSpan StartRecordingOffset { get; } = firstMetric.PreviousRecordingOffset;
        public DateTimeOffset StartCapturedAtUtc { get; } = firstMetric.PreviousCapturedAtUtc;
        public TimeSpan EndRecordingOffset { get; private set; } = firstMetric.RecordingOffset;
        public DateTimeOffset EndCapturedAtUtc { get; private set; } = firstMetric.CapturedAtUtc;
        public double PeakNormalizedDifferenceScore { get; private set; } = firstMetric.NormalizedDifferenceScore;
        public double PeakChangedPixelPercentage { get; private set; } = firstMetric.ChangedPixelPercentage;
        public long ContributingFrameComparisons { get; private set; } = 1;
        public TimeSpan ContributingDuration { get; private set; } =
            firstMetric.RecordingOffset - firstMetric.PreviousRecordingOffset;
        public bool ContainsAbruptTransition { get; private set; } = firstMetric.IsAbruptTransition;

        public void Add(TemporalFrameDifferenceMetric metric)
        {
            EndRecordingOffset = metric.RecordingOffset;
            EndCapturedAtUtc = metric.CapturedAtUtc;
            PeakNormalizedDifferenceScore = Math.Max(PeakNormalizedDifferenceScore, metric.NormalizedDifferenceScore);
            PeakChangedPixelPercentage = Math.Max(PeakChangedPixelPercentage, metric.ChangedPixelPercentage);
            ContributingFrameComparisons++;
            ContributingDuration += metric.RecordingOffset - metric.PreviousRecordingOffset;
            _totalNormalizedDifferenceScore += metric.NormalizedDifferenceScore;
            _totalChangedPixelPercentage += metric.ChangedPixelPercentage;
            ContainsAbruptTransition |= metric.IsAbruptTransition;
        }

        public VisualEventSegment Build(TimeSpan sustainedActivityDuration) =>
            new(
                EvidenceId,
                SessionId,
                StartRecordingOffset,
                EndRecordingOffset,
                StartCapturedAtUtc,
                EndCapturedAtUtc,
                PeakNormalizedDifferenceScore,
                _totalNormalizedDifferenceScore / ContributingFrameComparisons,
                PeakChangedPixelPercentage,
                _totalChangedPixelPercentage / ContributingFrameComparisons,
                ContributingFrameComparisons,
                ContainsAbruptTransition,
                ContributingDuration >= sustainedActivityDuration);
    }
}
