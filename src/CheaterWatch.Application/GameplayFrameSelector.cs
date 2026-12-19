using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed record GameplayFrameSelectorOptions
{
    public int MaximumContextFrames { get; init; } = 3;
    public int MaximumFramesPerVisionRequest { get; init; } = 2;
    public int MaximumVisionImageDimension { get; init; } = 768;
    public TimeSpan MinimumSelectionInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaximumSelectionInterval { get; init; } = TimeSpan.FromSeconds(5);
    public double MinimumChangedPixelPercentage { get; init; } = 5;
    public double MinimumNormalizedDifferenceScore { get; init; } = 0.05;
}

public sealed record GameplayFrameSelection(IReadOnlyList<GameplayFrame> Frames);

public sealed class GameplayFrameSelector
{
    private readonly TemporalFrameAnalyzer _analyzer;
    private readonly GameplayFrameSelectorOptions _options;
    private readonly Queue<GameplayFrame> _context = [];
    private GameplayFrame? _latestFrame;
    private GameplayFrame? _lastSelectedFrame;
    private bool _isCompleted;

    public TimeSpan LastRecordingOffset => _latestFrame?.RecordingOffset ?? TimeSpan.Zero;

    public GameplayFrameSelector(
        IFrameDifferenceEngine differenceEngine,
        GameplayFrameSelectorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(differenceEngine);
        _options = options ?? new GameplayFrameSelectorOptions();
        ValidateOptions(_options);
        _analyzer = new TemporalFrameAnalyzer(
            differenceEngine,
            new TemporalFrameAnalyzerOptions { MaximumRetainedMetrics = 1 });
    }

    public GameplayFrameSelection? AddFrame(GameplayFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_isCompleted)
        {
            throw new InvalidOperationException("The gameplay frame selector has already been completed.");
        }

        var metrics = _analyzer.AnalyzeFrame(frame);
        _latestFrame = frame;
        if (_context.Count == _options.MaximumContextFrames)
        {
            _context.Dequeue();
        }

        _context.Enqueue(frame);

        if (_lastSelectedFrame is null)
        {
            return SelectCurrentContext();
        }

        var elapsedSinceSelection = frame.RecordingOffset - _lastSelectedFrame.RecordingOffset;
        if (elapsedSinceSelection < _options.MinimumSelectionInterval)
        {
            return null;
        }

        var latestDifference = metrics.RecentDifferences.LastOrDefault();
        var isSignificantChange = latestDifference is not null &&
            (latestDifference.IsAbruptTransition ||
             latestDifference.ChangedPixelPercentage >= _options.MinimumChangedPixelPercentage ||
             latestDifference.NormalizedDifferenceScore >= _options.MinimumNormalizedDifferenceScore);
        if (!isSignificantChange && elapsedSinceSelection < _options.MaximumSelectionInterval)
        {
            return null;
        }

        return SelectCurrentContext();
    }

    public GameplayFrameSelection? Complete()
    {
        if (_isCompleted)
        {
            return null;
        }

        _isCompleted = true;
        if (_latestFrame is null ||
            _lastSelectedFrame?.RecordingOffset == _latestFrame.RecordingOffset)
        {
            return null;
        }

        return SelectCurrentContext();
    }

    private GameplayFrameSelection SelectCurrentContext()
    {
        _lastSelectedFrame = _latestFrame;
        return new GameplayFrameSelection(_context.ToArray());
    }

    private static void ValidateOptions(GameplayFrameSelectorOptions options)
    {
        if (options.MaximumContextFrames is <= 0 or > 3 ||
            options.MaximumFramesPerVisionRequest is <= 0 or > 2 ||
            options.MaximumVisionImageDimension is < 128 or > 2048 ||
            options.MinimumSelectionInterval <= TimeSpan.Zero ||
            options.MaximumSelectionInterval < options.MinimumSelectionInterval ||
            !double.IsFinite(options.MinimumChangedPixelPercentage) ||
            options.MinimumChangedPixelPercentage is < 0 or > 100 ||
            !double.IsFinite(options.MinimumNormalizedDifferenceScore) ||
            options.MinimumNormalizedDifferenceScore is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Gameplay frame selection limits are invalid.");
        }
    }
}
