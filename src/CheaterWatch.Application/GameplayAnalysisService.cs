using System.Security.Cryptography;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed class GameplayAnalysisService : IGameplayAnalysisService, IGameplayAnalysisProviderSelector
{
    private readonly IFrameExtractionService _frameExtractionService;
    private readonly ISessionRepository _sessionRepository;
    private readonly IVisualObservationRepository _observationRepository;
    private readonly GameplayAnalysisOptions _options;
    private readonly IGameplayAnalysisProvider[] _providers;
    private readonly SemaphoreSlim _analysisGate = new(1, 1);

    public GameplayAnalysisService(
        IFrameExtractionService frameExtractionService,
        IEnumerable<IGameplayAnalysisProvider> providers,
        ISessionRepository sessionRepository,
        IVisualObservationRepository observationRepository,
        GameplayAnalysisOptions options)
    {
        _frameExtractionService = frameExtractionService;
        _providers = providers.ToArray();
        _sessionRepository = sessionRepository;
        _observationRepository = observationRepository;
        _options = options;
    }

    public GameplayAnalysisCapability GetCapability()
    {
        var provider = GetSelectedProvider();
        var descriptor = provider is null ? null : DescribeProvider(provider);
        var issues = new List<string>();
        if (provider is null)
        {
            issues.Add(_providers.Length == 0
                ? "No analysis provider is registered."
                : $"The selected analysis provider '{_options.SelectedProviderId}' is not registered.");
        }
        else if (!provider.IsAvailable)
        {
            issues.Add(
                $"The selected provider '{descriptor!.DisplayName}' is unavailable. " +
                (provider.UnavailableReason ?? "Its required engine is not ready."));
        }
        else if (string.IsNullOrWhiteSpace(provider.ProviderId) ||
                 string.IsNullOrWhiteSpace(provider.ModelId))
        {
            issues.Add("The available analysis provider is missing its provider or model identifier.");
        }

        if (!_frameExtractionService.IsAvailable)
        {
            issues.Add(_frameExtractionService.UnavailableReason ?? "Video frame extraction is unavailable.");
        }

        if (_options.FrameSampleInterval <= TimeSpan.Zero)
        {
            issues.Add("The configured frame sample interval must be positive.");
        }

        var isAvailable = issues.Count == 0;
        var availability = isAvailable
            ? $"Available: {descriptor!.DisplayName} ({provider!.ModelId})."
            : $"Unavailable: {string.Join(" ", issues)}";
        var message = _options.Enabled ? availability : $"Disabled. {availability}";

        return new GameplayAnalysisCapability(
            _options.Enabled,
            isAvailable,
            message,
            provider?.ProviderId,
            provider?.ModelId);
    }

    public event EventHandler? SelectionChanged;

    public string SelectedProviderId => _options.SelectedProviderId;

    public IReadOnlyList<GameplayAnalysisProviderDescriptor> GetProviders() =>
        _providers.Select(DescribeProvider).ToArray();

    public void SelectProvider(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        if (!_providers.Any(provider => string.Equals(
                provider.ProviderId,
                providerId,
                StringComparison.Ordinal)))
        {
            throw new ArgumentException($"Analysis provider '{providerId}' is not registered.", nameof(providerId));
        }

        if (string.Equals(_options.SelectedProviderId, providerId, StringComparison.Ordinal))
        {
            return;
        }

        _options.SelectedProviderId = providerId;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<GameplayAnalysisResult> AnalyzeEvidenceAsync(
        EvidenceRecord evidence,
        IProgress<GameplayAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var capability = GetCapability();
        if (!_options.Enabled)
        {
            return new GameplayAnalysisResult(null, capability.Message, null, 0);
        }

        if (!capability.IsAvailable)
        {
            return new GameplayAnalysisResult(null, capability.Message, null, 0);
        }

        if (evidence.Id == Guid.Empty)
        {
            throw new ArgumentException("Evidence must have a valid ID.", nameof(evidence));
        }

        if (evidence.SessionId is not { } sessionId || sessionId == Guid.Empty)
        {
            return new GameplayAnalysisResult(
                null,
                "Analysis requires evidence linked to a supported game session.",
                null,
                0);
        }

        var session = (await _sessionRepository.GetAllAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(candidate => candidate.Id == sessionId);
        if (session is null ||
            session.Game is not ("Roblox" or "Rainbow Six Siege"))
        {
            return new GameplayAnalysisResult(
                null,
                "Analysis is supported only for evidence linked to a Roblox or Rainbow Six Siege session.",
                null,
                0);
        }

        if (string.IsNullOrWhiteSpace(evidence.Sha256))
        {
            return new GameplayAnalysisResult(
                null,
                "Analysis requires a stored SHA-256 hash to verify the original evidence.",
                null,
                0);
        }

        await _analysisGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_options.Enabled)
            {
                return new GameplayAnalysisResult(null, GetCapability().Message, null, 0);
            }

            var provider = GetSelectedProvider();
            if (provider is null ||
                !provider.IsAvailable ||
                string.IsNullOrWhiteSpace(provider.ProviderId) ||
                string.IsNullOrWhiteSpace(provider.ModelId) ||
                !_frameExtractionService.IsAvailable ||
                _options.FrameSampleInterval <= TimeSpan.Zero)
            {
                return new GameplayAnalysisResult(null, GetCapability().Message, null, 0);
            }

            await VerifyEvidenceIntegrityAsync(evidence, cancellationToken).ConfigureAwait(false);
            var startedAtUtc = DateTimeOffset.UtcNow;
            var analysisRun = new GameplayAnalysisRun(
                Guid.NewGuid(),
                evidence.Id,
                evidence.SessionId,
                evidence.Sha256,
                provider.ProviderId,
                provider.ModelId,
                GameplayAnalysisStatus.Running,
                startedAtUtc,
                null,
                null);

            var startedRunId = await _observationRepository.TryStartAnalysisAsync(analysisRun, cancellationToken)
                .ConfigureAwait(false);
            if (startedRunId is null)
            {
                return new GameplayAnalysisResult(
                    null,
                    "This evidence already has an active or completed analysis for this provider and model.",
                    null,
                    0);
            }

            analysisRun = analysisRun with { Id = startedRunId.Value };
            var framesProcessed = 0;
            var observationsSaved = 0;
            GameplayFrame? lastFrame = null;
            var latestBatchProgress = new GameplayAnalysisProgress(0, TimeSpan.Zero);
            var providerProgress = progress is null
                ? null
                : new CallbackProgress<GameplayAnalysisProgress>(batchProgress =>
                {
                    latestBatchProgress = batchProgress;
                    progress.Report(batchProgress with
                    {
                        FramesProcessed = framesProcessed,
                        LastRecordingOffset = lastFrame?.RecordingOffset ?? batchProgress.LastRecordingOffset
                    });
                });
            try
            {
                await using (var providerSession = await provider.StartAnalysisAsync(
                    new GameplayAnalysisContext(evidence, session.Game, _options.FrameSampleInterval)
                    {
                        Progress = providerProgress
                    },
                    cancellationToken).ConfigureAwait(false))
                {
                    await foreach (var frame in _frameExtractionService.ExtractFramesAsync(
                        evidence,
                        _options.FrameSampleInterval,
                        cancellationToken).ConfigureAwait(false))
                    {
                        ValidateFrame(frame, evidence);
                        lastFrame = frame;
                        framesProcessed++;
                        var proposals = await providerSession.AnalyzeFrameAsync(frame, cancellationToken)
                            .ConfigureAwait(false);
                        var observations = CreateObservations(proposals, frame, evidence, analysisRun);
                        if (observations.Count > 0)
                        {
                            await _observationRepository.AddObservationsAsync(observations, cancellationToken)
                                .ConfigureAwait(false);
                            observationsSaved += observations.Count;
                        }

                        progress?.Report(latestBatchProgress with
                        {
                            FramesProcessed = framesProcessed,
                            LastRecordingOffset = frame.RecordingOffset
                        });
                    }

                    if (framesProcessed == 0)
                    {
                        throw new InvalidDataException("The frame extractor returned no frames for this recording.");
                    }

                    var finalProposals = await providerSession.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    var finalFrame = lastFrame
                        ?? throw new InvalidDataException("The provider session completed without processing a frame.");
                    var finalObservations = CreateObservations(finalProposals, finalFrame, evidence, analysisRun);
                    if (finalObservations.Count > 0)
                    {
                        await _observationRepository.AddObservationsAsync(finalObservations, cancellationToken)
                            .ConfigureAwait(false);
                        observationsSaved += finalObservations.Count;
                    }
                }

                await _observationRepository.CompleteAnalysisAsync(
                    analysisRun.Id,
                    DateTimeOffset.UtcNow,
                    cancellationToken).ConfigureAwait(false);
                return new GameplayAnalysisResult(
                    GameplayAnalysisStatus.Completed,
                    $"Analysis completed for {framesProcessed} frames. Findings are observations for human review, not verdicts.",
                    analysisRun.Id,
                    observationsSaved);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await _observationRepository.FailAnalysisAsync(
                    analysisRun.Id,
                    DateTimeOffset.UtcNow,
                    "Analysis was cancelled.",
                    cancelled: true,
                    CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch (Exception exception)
            {
                await _observationRepository.FailAnalysisAsync(
                    analysisRun.Id,
                    DateTimeOffset.UtcNow,
                    exception.Message,
                    cancelled: false,
                    CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _analysisGate.Release();
        }
    }

    private IGameplayAnalysisProvider? GetSelectedProvider() =>
        _providers.FirstOrDefault(provider => string.Equals(
            provider.ProviderId,
            _options.SelectedProviderId,
            StringComparison.Ordinal));

    private static GameplayAnalysisProviderDescriptor DescribeProvider(IGameplayAnalysisProvider provider)
    {
        var displayInfo = provider as IGameplayAnalysisProviderDisplayInfo;
        return new GameplayAnalysisProviderDescriptor(
            provider.ProviderId,
            provider.ModelId,
            displayInfo?.DisplayName ?? provider.ModelId,
            displayInfo?.IsAi ?? false,
            provider.IsAvailable,
            provider.UnavailableReason);
    }

    private static IReadOnlyList<GameplayObservation> CreateObservations(
        IReadOnlyList<GameplayObservationProposal> proposals,
        GameplayFrame frame,
        EvidenceRecord evidence,
        GameplayAnalysisRun analysisRun)
    {
        ArgumentNullException.ThrowIfNull(proposals);
        var observations = new List<GameplayObservation>(proposals.Count);
        foreach (var proposal in proposals)
        {
            if (proposal is null ||
                !Enum.IsDefined(proposal.Category) ||
                string.IsNullOrWhiteSpace(proposal.Description) ||
                proposal.RecordingOffset is { } recordingOffset && recordingOffset < TimeSpan.Zero ||
                proposal.ModelConfidence is { } confidence &&
                (!double.IsFinite(confidence) || confidence is < 0 or > 1))
            {
                throw new InvalidDataException("The analysis provider returned a malformed observation.");
            }

            var observationOffset = proposal.RecordingOffset ?? frame.RecordingOffset;
            observations.Add(new GameplayObservation(
                Guid.NewGuid(),
                analysisRun.Id,
                evidence.Id,
                evidence.SessionId,
                evidence.FileName,
                observationOffset,
                evidence.CapturedAtUtc + observationOffset,
                proposal.Category,
                proposal.Description,
                proposal.ModelConfidence,
                analysisRun.ProviderId,
                analysisRun.ModelId,
                GameplayAnalysisStatus.Running,
                ObservationReviewStatus.NeedsReview));
        }

        return observations;
    }

    private static void ValidateFrame(GameplayFrame frame, EvidenceRecord evidence)
    {
        if (frame.EvidenceId != evidence.Id ||
            frame.SessionId != evidence.SessionId ||
            frame.RecordingOffset < TimeSpan.Zero ||
            frame.Width <= 0 ||
            frame.Height <= 0 ||
            string.IsNullOrWhiteSpace(frame.MediaType) ||
            frame.EncodedImage.IsEmpty ||
            frame.CapturedAtUtc != evidence.CapturedAtUtc + frame.RecordingOffset)
        {
            throw new InvalidDataException("The frame extractor returned invalid evidence metadata.");
        }
    }

    private sealed class CallbackProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static async Task VerifyEvidenceIntegrityAsync(
        EvidenceRecord evidence,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(evidence.FilePath))
        {
            throw new FileNotFoundException("The evidence file is missing.", evidence.FilePath);
        }

        var fileInfo = new FileInfo(evidence.FilePath);
        if (evidence.FileSizeBytes is { } expectedSize && fileInfo.Length != expectedSize)
        {
            throw new InvalidDataException("The evidence file size no longer matches its stored metadata.");
        }

        await using var stream = new FileStream(
            evidence.FilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (!string.Equals(hash, evidence.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The evidence file hash no longer matches its stored metadata.");
        }
    }
}
