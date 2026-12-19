using System.Globalization;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed class VisionGameplayAnalysisProvider :
    IGameplayAnalysisProvider,
    IGameplayAnalysisProviderDisplayInfo
{
    private readonly IVisionModelClient _visionModelClient;
    private readonly IFrameDifferenceEngine _differenceEngine;
    private readonly GameplayFrameSelectorOptions _selectorOptions;
    private readonly Func<string> _modelId;
    private readonly Func<bool> _engineIsReady;

    public VisionGameplayAnalysisProvider(
        IVisionModelClient visionModelClient,
        IFrameDifferenceEngine differenceEngine,
        GameplayFrameSelectorOptions? selectorOptions = null,
        Func<string>? modelId = null,
        Func<bool>? engineIsReady = null)
    {
        ArgumentNullException.ThrowIfNull(visionModelClient);
        ArgumentNullException.ThrowIfNull(differenceEngine);
        _visionModelClient = visionModelClient;
        _differenceEngine = differenceEngine;
        _selectorOptions = selectorOptions ?? new GameplayFrameSelectorOptions();
        _modelId = modelId ?? (() => "llama.cpp-local");
        _engineIsReady = engineIsReady ?? (() => true);
    }

    public string ProviderId => GameplayAnalysisProviderIds.SmolVlm2;
    public string ModelId => _modelId();
    public string DisplayName => "SmolVLM2 (local vision AI)";
    public bool IsAi => true;
    public bool IsAvailable => _visionModelClient.IsAvailable && _engineIsReady();
    public string? UnavailableReason => _visionModelClient.UnavailableReason;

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
            _visionModelClient,
            _differenceEngine,
            _selectorOptions,
            context.Progress,
            evidence.Id,
            sessionId,
            evidence.CapturedAtUtc,
            context.Game);
        return Task.FromResult(session);
    }

    private sealed class AnalysisSession : IGameplayAnalysisSession
    {
        private readonly IVisionModelClient _visionModelClient;
        private readonly GameplayFrameSelector _selector;
        private readonly GameplayFrameSelectorOptions _selectorOptions;
        private readonly IProgress<GameplayAnalysisProgress>? _progress;
        private readonly Guid _evidenceId;
        private readonly Guid _sessionId;
        private readonly DateTimeOffset _evidenceCapturedAtUtc;
        private readonly string _game;
        private int _batchesCompleted;
        private VisionModelRequestMetrics? _lastRequestMetrics;
        private bool _isCompleted;

        public AnalysisSession(
            IVisionModelClient visionModelClient,
            IFrameDifferenceEngine differenceEngine,
            GameplayFrameSelectorOptions selectorOptions,
            IProgress<GameplayAnalysisProgress>? progress,
            Guid evidenceId,
            Guid sessionId,
            DateTimeOffset evidenceCapturedAtUtc,
            string game)
        {
            _visionModelClient = visionModelClient;
            _selector = new GameplayFrameSelector(differenceEngine, selectorOptions);
            _selectorOptions = selectorOptions;
            _progress = progress;
            _evidenceId = evidenceId;
            _sessionId = sessionId;
            _evidenceCapturedAtUtc = evidenceCapturedAtUtc;
            _game = game;
        }

        public async Task<IReadOnlyList<GameplayObservationProposal>> AnalyzeFrameAsync(
            GameplayFrame frame,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(frame);
            EnsureOpen();
            ValidateFrame(frame);
            var selection = _selector.AddFrame(frame);
            if (selection is null)
            {
                return [];
            }

            var proposals = await AnalyzeSelectionAsync(selection, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return proposals;
        }

        public async Task<IReadOnlyList<GameplayObservationProposal>> CompleteAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isCompleted)
            {
                return [];
            }

            _isCompleted = true;
            var selection = _selector.Complete();
            IReadOnlyList<GameplayObservationProposal> proposals = [];
            if (selection is not null)
            {
                proposals = await AnalyzeSelectionAsync(selection, cancellationToken).ConfigureAwait(false);
            }

            _progress?.Report(new GameplayAnalysisProgress(
                0,
                _selector.LastRecordingOffset,
                _batchesCompleted,
                _batchesCompleted,
                LastVisionRequest: _lastRequestMetrics));
            cancellationToken.ThrowIfCancellationRequested();
            return proposals;
        }

        public ValueTask DisposeAsync()
        {
            if (!_isCompleted)
            {
                _isCompleted = true;
                _selector.Complete();
            }

            return ValueTask.CompletedTask;
        }

        private async Task<IReadOnlyList<GameplayObservationProposal>> AnalyzeSelectionAsync(
            GameplayFrameSelection selection,
            CancellationToken cancellationToken)
        {
            var batches = CreateBatches(selection.Frames, _selectorOptions.MaximumFramesPerVisionRequest);
            var proposals = new List<GameplayObservationProposal>();
            for (var batchIndex = 0; batchIndex < batches.Count; batchIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = batches[batchIndex];
                var modelFrames = new VisionModelFrame[batch.Length];
                for (var index = 0; index < batch.Length; index++)
                {
                    var sourceFrame = batch[index];
                    var frame = GameplayFrameImageResizer.Resize(
                        sourceFrame,
                        _selectorOptions.MaximumVisionImageDimension);
                    modelFrames[index] = new VisionModelFrame(
                        frame.EvidenceId,
                        frame.SessionId!.Value,
                        frame.RecordingOffset,
                        frame.CapturedAtUtc,
                        frame.MediaType,
                        frame.EncodedImage)
                    {
                        Width = frame.Width,
                        Height = frame.Height,
                        OriginalWidth = sourceFrame.Width,
                        OriginalHeight = sourceFrame.Height
                    };
                }

                var request = new VisionModelRequest(_evidenceId, _sessionId, _game, modelFrames);
                ReportBatchProgress(batchIndex + 1, batches.Count, batch[^1].RecordingOffset);
                var requestProgress = new CallbackProgress<VisionModelRequestProgress>(value =>
                    ReportBatchProgress(
                        batchIndex + 1,
                        batches.Count,
                        batch[^1].RecordingOffset,
                        value));

                VisionModelResponse response;
                try
                {
                    response = await _visionModelClient.AnalyzeFramesAsync(
                            request,
                            requestProgress,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (VisionModelRequestTimeoutException exception)
                {
                    _lastRequestMetrics = exception.Metrics;
                    ReportBatchProgress(
                        batchIndex + 1,
                        batches.Count,
                        batch[^1].RecordingOffset,
                        lastRequest: exception.Metrics);
                    throw;
                }

                var batchProposals = CreateProposals(response, batch);
                _batchesCompleted++;
                _lastRequestMetrics = response.Metrics;
                proposals.AddRange(batchProposals);
                ReportBatchProgress(
                    batchIndex + 1,
                    batches.Count,
                    batch[^1].RecordingOffset,
                    lastRequest: response.Metrics);
            }

            return proposals;
        }

        private IReadOnlyList<GameplayObservationProposal> CreateProposals(
            VisionModelResponse response,
            IReadOnlyList<GameplayFrame> batch)
        {
            if (response.Events is null || response.Events.Count > 32)
            {
                throw new InvalidDataException("The vision model returned an invalid event collection.");
            }

            var proposals = new List<GameplayObservationProposal>(response.Events.Count);
            foreach (var item in response.Events)
            {
                if (item is null ||
                    string.IsNullOrWhiteSpace(item.Description) ||
                    !Enum.TryParse<GameplayObservationCategory>(item.Category, ignoreCase: true, out var category) ||
                    !Enum.IsDefined(category) ||
                    item.StartFrameIndex < 0 ||
                    item.EndFrameIndex < item.StartFrameIndex ||
                    item.EndFrameIndex >= batch.Count ||
                    string.IsNullOrWhiteSpace(item.VisibleEvidence) ||
                    !double.IsFinite(item.Confidence) ||
                    item.Confidence is < 0 or > 1 ||
                    item.UncertaintyNotes is null)
                {
                    throw new InvalidDataException("The vision model returned a malformed or ungrounded event.");
                }

                var startFrame = batch[item.StartFrameIndex];
                var endFrame = batch[item.EndFrameIndex];
                var description = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} Visible evidence: {1} Uncertainty: {2} " +
                    "Source frame range: {3:c} to {4:c} (UTC {5:O} to {6:O}).",
                    item.Description.Trim(),
                    item.VisibleEvidence.Trim(),
                    string.IsNullOrWhiteSpace(item.UncertaintyNotes)
                        ? "Not specified."
                        : item.UncertaintyNotes.Trim(),
                    startFrame.RecordingOffset,
                    endFrame.RecordingOffset,
                    startFrame.CapturedAtUtc,
                    endFrame.CapturedAtUtc);

                proposals.Add(new GameplayObservationProposal(
                    category,
                    description,
                    item.Confidence,
                    startFrame.RecordingOffset));
            }

            return proposals;
        }

        private static List<GameplayFrame[]> CreateBatches(
            IReadOnlyList<GameplayFrame> frames,
            int maximumFramesPerRequest)
        {
            var batches = new List<GameplayFrame[]>(
                (frames.Count + maximumFramesPerRequest - 1) / maximumFramesPerRequest);
            for (var start = 0; start < frames.Count; start += maximumFramesPerRequest)
            {
                var count = Math.Min(maximumFramesPerRequest, frames.Count - start);
                var batch = new GameplayFrame[count];
                for (var index = 0; index < count; index++)
                {
                    batch[index] = frames[start + index];
                }

                batches.Add(batch);
            }

            return batches;
        }

        private void ReportBatchProgress(
            int batchNumber,
            int batchCount,
            TimeSpan recordingOffset,
            VisionModelRequestProgress? requestProgress = null,
            VisionModelRequestMetrics? lastRequest = null)
        {
            _progress?.Report(new GameplayAnalysisProgress(
                0,
                recordingOffset,
                _batchesCompleted,
                CurrentVisionBatchNumber: batchNumber,
                CurrentVisionBatchCount: batchCount,
                CurrentVisionRequest: requestProgress,
                LastVisionRequest: lastRequest));
        }

        private sealed class CallbackProgress<T>(Action<T> report) : IProgress<T>
        {
            public void Report(T value) => report(value);
        }

        private void ValidateFrame(GameplayFrame frame)
        {
            if (frame.EvidenceId != _evidenceId ||
                frame.SessionId != _sessionId ||
                frame.RecordingOffset < TimeSpan.Zero ||
                frame.CapturedAtUtc != _evidenceCapturedAtUtc + frame.RecordingOffset)
            {
                throw new InvalidDataException(
                    "The gameplay frame does not match this evidence session or its recording timestamp.");
            }
        }

        private void EnsureOpen()
        {
            if (_isCompleted)
            {
                throw new InvalidOperationException("The gameplay analysis session has already been completed.");
            }
        }
    }
}
