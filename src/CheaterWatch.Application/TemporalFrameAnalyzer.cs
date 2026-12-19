using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed record TemporalFrameAnalyzerOptions
{
    public double AbruptTransitionThreshold { get; init; } = 0.5;
    public double LowChangePixelPercentageThreshold { get; init; } = 1;
    public TimeSpan SustainedLowChangeDuration { get; init; } = TimeSpan.FromSeconds(2);
    public int MaximumRetainedMetrics { get; init; } = 256;
}

public sealed record TemporalFrameDifferenceMetric(
    Guid EvidenceId,
    Guid? SessionId,
    TimeSpan PreviousRecordingOffset,
    TimeSpan RecordingOffset,
    DateTimeOffset PreviousCapturedAtUtc,
    DateTimeOffset CapturedAtUtc,
    double ChangedPixelPercentage,
    double NormalizedDifferenceScore,
    int ConsecutiveIdenticalFrameCount,
    bool AreIdentical,
    bool IsAbruptTransition,
    bool IsLowChange,
    bool IsSustainedLowChange,
    TimeSpan? LowChangeDuration);

public sealed record TemporalFrameAnalysisMetrics(
    Guid EvidenceId,
    Guid? SessionId,
    long FramesAnalyzed,
    long DifferencesAnalyzed,
    TimeSpan FirstRecordingOffset,
    TimeSpan LastRecordingOffset,
    DateTimeOffset FirstCapturedAtUtc,
    DateTimeOffset LastCapturedAtUtc,
    int ConsecutiveIdenticalFrameCount,
    int MaximumConsecutiveIdenticalFrameCount,
    long AbruptTransitionCount,
    TemporalFrameDifferenceMetric? LastAbruptTransition,
    long SustainedLowChangeIntervalCount,
    TimeSpan? CurrentLowChangeDuration,
    TimeSpan LongestLowChangeDuration,
    double AverageChangedPixelPercentage,
    double AverageNormalizedDifferenceScore,
    IReadOnlyList<TemporalFrameDifferenceMetric> RecentDifferences);

public sealed class TemporalFrameAnalyzer
{
    private const int MaximumEncodedImageBytes = 32 * 1024 * 1024;
    private const long MaximumPixelCount = 33_177_600;
    private const int MaximumRecentMetricCapacity = 4096;
    private readonly IFrameDifferenceEngine _differenceEngine;
    private readonly TemporalFrameAnalyzerOptions _options;
    private readonly Queue<TemporalFrameDifferenceMetric> _recentDifferences = [];
    private GameplayFrame? _previousFrame;
    private Guid _evidenceId;
    private Guid? _sessionId;
    private TimeSpan _firstRecordingOffset;
    private DateTimeOffset _firstCapturedAtUtc;
    private long _framesAnalyzed;
    private long _differencesAnalyzed;
    private double _totalChangedPixelPercentage;
    private double _totalNormalizedDifferenceScore;
    private int _consecutiveIdenticalFrameCount;
    private int _maximumConsecutiveIdenticalFrameCount;
    private long _abruptTransitionCount;
    private TemporalFrameDifferenceMetric? _lastAbruptTransition;
    private long _sustainedLowChangeIntervalCount;
    private TimeSpan? _lowChangeStartedAt;
    private bool _currentLowChangeIntervalIsSustained;
    private TimeSpan? _currentLowChangeDuration;
    private TimeSpan _longestLowChangeDuration;

    public TemporalFrameAnalyzer(
        IFrameDifferenceEngine differenceEngine,
        TemporalFrameAnalyzerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(differenceEngine);
        _differenceEngine = differenceEngine;
        _options = options ?? new TemporalFrameAnalyzerOptions();
        ValidateOptions(_options);
    }

    public TemporalFrameAnalysisMetrics AnalyzeFrame(GameplayFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ValidateFrame(frame);

        if (_previousFrame is null)
        {
            _evidenceId = frame.EvidenceId;
            _sessionId = frame.SessionId;
            _firstRecordingOffset = frame.RecordingOffset;
            _firstCapturedAtUtc = frame.CapturedAtUtc;
            _framesAnalyzed = 1;
            _consecutiveIdenticalFrameCount = 1;
            _maximumConsecutiveIdenticalFrameCount = 1;
            _previousFrame = frame;
            return CreateMetrics(frame);
        }

        ValidateNextFrame(_previousFrame, frame);
        var difference = _differenceEngine.Compare(_previousFrame, frame);
        ValidateDifference(difference);

        var consecutiveIdenticalFrameCount = difference.AreIdentical
            ? checked(_consecutiveIdenticalFrameCount + 1)
            : 1;
        var isLowChange =
            difference.ChangedPixelPercentage <= _options.LowChangePixelPercentageThreshold;
        var lowChangeStartedAt = _lowChangeStartedAt;
        var currentLowChangeIntervalIsSustained = _currentLowChangeIntervalIsSustained;
        TimeSpan? currentLowChangeDuration = null;
        var isSustainedLowChange = false;

        if (isLowChange)
        {
            lowChangeStartedAt ??= _previousFrame.RecordingOffset;
            currentLowChangeDuration = frame.RecordingOffset - lowChangeStartedAt.Value;
            isSustainedLowChange = currentLowChangeDuration >= _options.SustainedLowChangeDuration;
            if (isSustainedLowChange && !currentLowChangeIntervalIsSustained)
            {
                _sustainedLowChangeIntervalCount++;
                currentLowChangeIntervalIsSustained = true;
            }

            if (currentLowChangeDuration > _longestLowChangeDuration)
            {
                _longestLowChangeDuration = currentLowChangeDuration.Value;
            }
        }
        else
        {
            lowChangeStartedAt = null;
            currentLowChangeIntervalIsSustained = false;
        }

        var isAbruptTransition =
            difference.NormalizedDifferenceScore > _options.AbruptTransitionThreshold;
        var metric = new TemporalFrameDifferenceMetric(
            frame.EvidenceId,
            frame.SessionId,
            _previousFrame.RecordingOffset,
            frame.RecordingOffset,
            _previousFrame.CapturedAtUtc,
            frame.CapturedAtUtc,
            difference.ChangedPixelPercentage,
            difference.NormalizedDifferenceScore,
            consecutiveIdenticalFrameCount,
            difference.AreIdentical,
            isAbruptTransition,
            isLowChange,
            isSustainedLowChange,
            currentLowChangeDuration);

        _framesAnalyzed++;
        _differencesAnalyzed++;
        _totalChangedPixelPercentage += difference.ChangedPixelPercentage;
        _totalNormalizedDifferenceScore += difference.NormalizedDifferenceScore;
        _consecutiveIdenticalFrameCount = consecutiveIdenticalFrameCount;
        _maximumConsecutiveIdenticalFrameCount = Math.Max(
            _maximumConsecutiveIdenticalFrameCount,
            consecutiveIdenticalFrameCount);
        if (isAbruptTransition)
        {
            _abruptTransitionCount++;
            _lastAbruptTransition = metric;
        }

        _lowChangeStartedAt = lowChangeStartedAt;
        _currentLowChangeIntervalIsSustained = currentLowChangeIntervalIsSustained;
        _currentLowChangeDuration = currentLowChangeDuration;
        if (_recentDifferences.Count == _options.MaximumRetainedMetrics)
        {
            _recentDifferences.Dequeue();
        }

        _recentDifferences.Enqueue(metric);
        _previousFrame = frame;

        return CreateMetrics(frame);
    }

    private TemporalFrameAnalysisMetrics CreateMetrics(GameplayFrame lastFrame) =>
        new(
            _evidenceId,
            _sessionId,
            _framesAnalyzed,
            _differencesAnalyzed,
            _firstRecordingOffset,
            lastFrame.RecordingOffset,
            _firstCapturedAtUtc,
            lastFrame.CapturedAtUtc,
            _consecutiveIdenticalFrameCount,
            _maximumConsecutiveIdenticalFrameCount,
            _abruptTransitionCount,
            _lastAbruptTransition,
            _sustainedLowChangeIntervalCount,
            _currentLowChangeDuration,
            _longestLowChangeDuration,
            _differencesAnalyzed == 0 ? 0 : _totalChangedPixelPercentage / _differencesAnalyzed,
            _differencesAnalyzed == 0 ? 0 : _totalNormalizedDifferenceScore / _differencesAnalyzed,
            _recentDifferences.ToArray());

    private static void ValidateFrame(GameplayFrame frame)
    {
        if (frame.EvidenceId == Guid.Empty ||
            frame.SessionId == Guid.Empty ||
            frame.RecordingOffset < TimeSpan.Zero ||
            frame.Width <= 0 ||
            frame.Height <= 0 ||
            (long)frame.Width * frame.Height > MaximumPixelCount ||
            !string.Equals(frame.MediaType, "image/png", StringComparison.OrdinalIgnoreCase) ||
            frame.EncodedImage.IsEmpty ||
            frame.EncodedImage.Length > MaximumEncodedImageBytes)
        {
            throw new InvalidDataException("The gameplay frame has invalid evidence, timestamp, or dimension metadata.");
        }
    }

    private void ValidateNextFrame(GameplayFrame previousFrame, GameplayFrame frame)
    {
        if (frame.EvidenceId != _evidenceId || frame.SessionId != _sessionId)
        {
            throw new InvalidDataException("All frames in a temporal analysis must belong to the same evidence and session.");
        }

        if (frame.RecordingOffset <= previousFrame.RecordingOffset)
        {
            throw new InvalidDataException("Frame recording offsets must be strictly increasing; duplicate or out-of-order frames are invalid.");
        }

        if (frame.CapturedAtUtc <= previousFrame.CapturedAtUtc)
        {
            throw new InvalidDataException("Frame capture timestamps must be strictly increasing; duplicate or out-of-order timestamps are invalid.");
        }
    }

    private static void ValidateDifference(FrameDifferenceResult difference)
    {
        if (!double.IsFinite(difference.ChangedPixelPercentage) ||
            difference.ChangedPixelPercentage is < 0 or > 100 ||
            !double.IsFinite(difference.NormalizedDifferenceScore) ||
            difference.NormalizedDifferenceScore is < 0 or > 1)
        {
            throw new InvalidDataException("The frame-difference engine returned invalid metrics.");
        }
    }

    private static void ValidateOptions(TemporalFrameAnalyzerOptions options)
    {
        if (!double.IsFinite(options.AbruptTransitionThreshold) ||
            options.AbruptTransitionThreshold is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The abrupt-transition threshold must be between 0 and 1.");
        }

        if (!double.IsFinite(options.LowChangePixelPercentageThreshold) ||
            options.LowChangePixelPercentageThreshold is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The low-change pixel percentage threshold must be between 0 and 100.");
        }

        if (options.SustainedLowChangeDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The sustained low-change duration must be positive.");
        }

        if (options.MaximumRetainedMetrics is <= 0 or > MaximumRecentMetricCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"The recent metric limit must be between 1 and {MaximumRecentMetricCapacity}.");
        }
    }
}
