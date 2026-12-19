using System.Globalization;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed class DeterministicGameplayAnalysisProvider :
    IGameplayAnalysisProvider,
    IGameplayAnalysisProviderDisplayInfo
{
    private readonly IFrameDifferenceEngine _differenceEngine;

    public DeterministicGameplayAnalysisProvider(IFrameDifferenceEngine differenceEngine)
    {
        ArgumentNullException.ThrowIfNull(differenceEngine);
        _differenceEngine = differenceEngine;
    }

    public string ProviderId => GameplayAnalysisProviderIds.PixelDiffV1;
    public string ModelId => "pixel-difference-v1";
    public string DisplayName => "Pixel Diff V1 (deterministic; not an AI model)";
    public bool IsAi => false;
    public bool IsAvailable => true;
    public string? UnavailableReason => null;

    public Task<IGameplayAnalysisSession> StartAnalysisAsync(
        GameplayAnalysisContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(context);

        var evidence = context.Evidence;
        if (evidence.Id == Guid.Empty ||
            evidence.SessionId is not { } sessionId ||
            sessionId == Guid.Empty ||
            context.Game is not ("Roblox" or "Rainbow Six Siege") ||
            context.FrameSampleInterval <= TimeSpan.Zero)
        {
            throw new ArgumentException("The gameplay analysis context is incomplete or unsupported.", nameof(context));
        }

        IGameplayAnalysisSession session = new AnalysisSession(
            evidence.Id,
            sessionId,
            evidence.CapturedAtUtc,
            _differenceEngine);
        return Task.FromResult(session);
    }

    private sealed class AnalysisSession : IGameplayAnalysisSession
    {
        private readonly Guid _evidenceId;
        private readonly Guid _sessionId;
        private readonly DateTimeOffset _evidenceCapturedAtUtc;
        private readonly TemporalFrameAnalyzer _analyzer;
        private readonly VisualEventSegmenter _segmenter = new();
        private bool _isCompleted;

        public AnalysisSession(
            Guid evidenceId,
            Guid sessionId,
            DateTimeOffset evidenceCapturedAtUtc,
            IFrameDifferenceEngine differenceEngine)
        {
            _evidenceId = evidenceId;
            _sessionId = sessionId;
            _evidenceCapturedAtUtc = evidenceCapturedAtUtc;
            _analyzer = new TemporalFrameAnalyzer(
                differenceEngine,
                new TemporalFrameAnalyzerOptions { MaximumRetainedMetrics = 1 });
        }

        public Task<IReadOnlyList<GameplayObservationProposal>> AnalyzeFrameAsync(
            GameplayFrame frame,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(frame);
            if (_isCompleted)
            {
                throw new InvalidOperationException("The gameplay analysis session has already been completed.");
            }

            if (frame.EvidenceId != _evidenceId ||
                frame.SessionId != _sessionId ||
                frame.RecordingOffset < TimeSpan.Zero ||
                frame.CapturedAtUtc != _evidenceCapturedAtUtc + frame.RecordingOffset)
            {
                throw new InvalidDataException(
                    "The gameplay frame does not match this evidence session or its recording timestamp.");
            }

            var metrics = _analyzer.AnalyzeFrame(frame);
            cancellationToken.ThrowIfCancellationRequested();
            if (metrics.RecentDifferences.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<GameplayObservationProposal>>([]);
            }

            var completedEvent = _segmenter.AddMetric(metrics.RecentDifferences[^1]);
            IReadOnlyList<GameplayObservationProposal> proposals = completedEvent is null
                ? []
                : [CreateProposal(completedEvent)];
            return Task.FromResult(proposals);
        }

        public Task<IReadOnlyList<GameplayObservationProposal>> CompleteAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isCompleted)
            {
                return Task.FromResult<IReadOnlyList<GameplayObservationProposal>>([]);
            }

            _isCompleted = true;
            var completedEvent = _segmenter.Complete();
            IReadOnlyList<GameplayObservationProposal> proposals = completedEvent is null
                ? []
                : [CreateProposal(completedEvent)];
            return Task.FromResult(proposals);
        }

        public ValueTask DisposeAsync()
        {
            if (!_isCompleted)
            {
                _isCompleted = true;
                _segmenter.Complete();
            }

            return ValueTask.CompletedTask;
        }

        private static GameplayObservationProposal CreateProposal(VisualEventSegment visualEvent)
        {
            var description = string.Format(
                CultureInfo.InvariantCulture,
                "Visual activity from {0:c} to {1:c} (UTC {2:O} to {3:O}); {4} frame comparisons; " +
                "peak normalized difference {5:F3}; peak changed pixels {6:F1}%; abrupt transition: {7}; " +
                "sustained activity: {8}. Deterministic visual analysis only; not a cheating verdict.",
                visualEvent.StartRecordingOffset,
                visualEvent.EndRecordingOffset,
                visualEvent.StartCapturedAtUtc,
                visualEvent.EndCapturedAtUtc,
                visualEvent.ContributingFrameComparisons,
                visualEvent.PeakNormalizedDifferenceScore,
                visualEvent.PeakChangedPixelPercentage,
                visualEvent.ContainsAbruptTransition ? "yes" : "no",
                visualEvent.IsSustainedActivity ? "yes" : "no");

            return new GameplayObservationProposal(
                GameplayObservationCategory.Other,
                description,
                null,
                visualEvent.EndRecordingOffset);
        }
    }
}
