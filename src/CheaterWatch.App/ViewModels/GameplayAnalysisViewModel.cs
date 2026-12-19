using System.Collections.ObjectModel;
using System.Windows;
using CheaterWatch.Application;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Media;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WpfApplication = System.Windows.Application;

namespace CheaterWatch.App.ViewModels;

public sealed class GameplayAnalysisViewModel : ObservableObject
{
    private readonly IEvidenceRepository _evidenceRepository;
    private readonly IVisualObservationRepository _observationRepository;
    private readonly IGameplayAnalysisService _analysisService;
    private readonly IGameplayAnalysisProviderSelector _analysisProviderSelector;
    private readonly LlamaCppEngineService _llamaEngineService;
    private readonly CancellationToken _applicationStopping;
    private readonly ILogger<GameplayAnalysisViewModel> _logger;
    private bool _isLoading;
    private bool _isAnalyzing;
    private bool _hasLoaded;
    private string? _errorMessage;
    private string? _statusMessage;
    private EvidenceRecord? _selectedEvidence;

    public GameplayAnalysisViewModel(
        IEvidenceRepository evidenceRepository,
        IVisualObservationRepository observationRepository,
        IGameplayAnalysisService analysisService,
        IGameplayAnalysisProviderSelector analysisProviderSelector,
        LlamaCppEngineService llamaEngineService,
        IHostApplicationLifetime applicationLifetime,
        ILogger<GameplayAnalysisViewModel> logger)
    {
        _evidenceRepository = evidenceRepository;
        _observationRepository = observationRepository;
        _analysisService = analysisService;
        _analysisProviderSelector = analysisProviderSelector;
        _llamaEngineService = llamaEngineService;
        _applicationStopping = applicationLifetime.ApplicationStopping;
        _logger = logger;

        AnalyzeCommand = new AsyncCommand(
            _ => AnalyzeSelectedEvidenceAsync(),
            _ => CanAnalyze);
        ConfirmObservationCommand = new AsyncCommand(
            parameter => UpdateReviewStatusAsync(parameter, ObservationReviewStatus.Confirmed),
            parameter => parameter is GameplayObservation);
        DismissObservationCommand = new AsyncCommand(
            parameter => UpdateReviewStatusAsync(parameter, ObservationReviewStatus.Dismissed),
            parameter => parameter is GameplayObservation);
        InsufficientEvidenceCommand = new AsyncCommand(
            parameter => UpdateReviewStatusAsync(parameter, ObservationReviewStatus.InsufficientEvidence),
            parameter => parameter is GameplayObservation);
        ContradictObservationCommand = new AsyncCommand(
            parameter => UpdateReviewStatusAsync(parameter, ObservationReviewStatus.Contradicted),
            parameter => parameter is GameplayObservation);
        _llamaEngineService.StatusChanged += OnLlamaEngineStatusChanged;
        _analysisProviderSelector.SelectionChanged += OnAnalysisProviderSelectionChanged;
    }

    public ObservableCollection<EvidenceRecord> EvidenceRecords { get; } = [];
    public ObservableCollection<GameplayObservation> Observations { get; } = [];

    public AsyncCommand AnalyzeCommand { get; }
    public AsyncCommand ConfirmObservationCommand { get; }
    public AsyncCommand DismissObservationCommand { get; }
    public AsyncCommand InsufficientEvidenceCommand { get; }
    public AsyncCommand ContradictObservationCommand { get; }

    public GameplayAnalysisCapability Capability => _analysisService.GetCapability();

    public bool CanAnalyze =>
        Capability.IsEnabled && Capability.IsAvailable && SelectedEvidence is not null && !IsLoading && !IsAnalyzing;

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(CanAnalyze));
                AnalyzeCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsAnalyzing
    {
        get => _isAnalyzing;
        private set
        {
            if (SetProperty(ref _isAnalyzing, value))
            {
                OnPropertyChanged(nameof(CanAnalyze));
                AnalyzeCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasLoaded
    {
        get => _hasLoaded;
        private set => SetProperty(ref _hasLoaded, value);
    }

    public bool HasObservations => Observations.Count > 0;
    public bool HasEvidence => EvidenceRecords.Count > 0;

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public EvidenceRecord? SelectedEvidence
    {
        get => _selectedEvidence;
        set
        {
            if (SetProperty(ref _selectedEvidence, value))
            {
                OnPropertyChanged(nameof(CanAnalyze));
                AnalyzeCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoading)
        {
            return;
        }

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _applicationStopping);
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var evidenceTask = _evidenceRepository.GetAllAsync(linkedCancellation.Token);
            var observationsTask = _observationRepository.GetActiveAsync(linkedCancellation.Token);
            await Task.WhenAll(evidenceTask, observationsTask);

            var selectedEvidenceId = SelectedEvidence?.Id;
            EvidenceRecords.Clear();
            foreach (var evidence in await evidenceTask)
            {
                EvidenceRecords.Add(evidence);
            }

            Observations.Clear();
            foreach (var observation in await observationsTask)
            {
                Observations.Add(observation);
            }

            SelectedEvidence = EvidenceRecords.FirstOrDefault(evidence => evidence.Id == selectedEvidenceId)
                ?? EvidenceRecords.FirstOrDefault();
            OnPropertyChanged(nameof(HasObservations));
            OnPropertyChanged(nameof(HasEvidence));
            OnPropertyChanged(nameof(Capability));
            OnPropertyChanged(nameof(CanAnalyze));
            AnalyzeCommand.NotifyCanExecuteChanged();
            HasLoaded = true;
        }
        catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to load gameplay analysis records");
            ErrorMessage = "Analysis records could not be loaded. Check the local database and try again.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task AnalyzeSelectedEvidenceAsync()
    {
        var evidence = SelectedEvidence;
        if (evidence is null || !CanAnalyze)
        {
            return;
        }

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(_applicationStopping);
        IsAnalyzing = true;
        ErrorMessage = null;
        StatusMessage = "Preparing verified evidence for analysis.";
        try
        {
            var progress = new Progress<GameplayAnalysisProgress>(value =>
            {
                StatusMessage = FormatAnalysisProgress(value);
            });
            var result = await _analysisService.AnalyzeEvidenceAsync(
                evidence,
                progress,
                linkedCancellation.Token);
            StatusMessage = result.Message;
            if (result.AnalysisRunId is not null)
            {
                await LoadObservationsAsync(linkedCancellation.Token);
            }
        }
        catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested)
        {
            StatusMessage = "Analysis was cancelled.";
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Gameplay analysis failed for evidence {EvidenceId}", evidence.Id);
            ErrorMessage = $"Analysis failed: {exception.Message} The recording was not changed.";
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    private async Task LoadObservationsAsync(CancellationToken cancellationToken)
    {
        var activeObservations = await _observationRepository.GetActiveAsync(cancellationToken);
        Observations.Clear();
        foreach (var observation in activeObservations)
        {
            Observations.Add(observation);
        }

        OnPropertyChanged(nameof(HasObservations));
        OnPropertyChanged(nameof(HasEvidence));
    }

    private static string FormatAnalysisProgress(GameplayAnalysisProgress progress)
    {
        var message = $"Analyzed {progress.FramesProcessed} frames";
        if (progress.CompletedVisionBatches > 0 ||
            progress.TotalVisionBatches is not null ||
            progress.CurrentVisionBatchNumber is not null)
        {
            message += $"; {progress.CompletedVisionBatches} vision batches complete";
            message += progress.TotalVisionBatches is { } total
                ? $" of {total}"
                : " (total pending until frame extraction finishes)";
        }

        if (progress.CurrentVisionBatchNumber is { } batchNumber &&
            progress.CurrentVisionBatchCount is { } batchCount)
        {
            message += $"; current batch {batchNumber}/{batchCount}";
        }

        if (progress.CurrentVisionRequest is { } currentRequest)
        {
            var images = string.Join(
                ", ",
                currentRequest.Images.Select(image =>
                    $"{image.OriginalWidth}x{image.OriginalHeight}->{image.Width}x{image.Height}, " +
                    $"{image.EncodedBytes:N0} bytes"));
            message += $"; sending attempt {currentRequest.Attempt}/{currentRequest.MaximumAttempts}, " +
                       $"payload {currentRequest.RequestPayloadBytes:N0} bytes ({images})";
        }

        if (progress.LastVisionRequest is { } lastRequest)
        {
            message += $"; last request {lastRequest.RequestDuration.TotalSeconds:F1}s";
            if (lastRequest.ModelInferenceDuration is { } inferenceDuration)
            {
                message += $", inference {inferenceDuration.TotalSeconds:F1}s";
            }

            if (lastRequest.TokenGenerationDuration is { } generationDuration)
            {
                message += $", generation {generationDuration.TotalSeconds:F1}s";
            }

            if (lastRequest.GeneratedTokens is { } generatedTokens)
            {
                message += $" ({generatedTokens} generated tokens)";
            }
        }

        return $"{message}; latest timestamp {progress.LastRecordingOffset:c}.";
    }

    private async Task UpdateReviewStatusAsync(
        object? parameter,
        ObservationReviewStatus reviewStatus)
    {
        if (parameter is not GameplayObservation observation)
        {
            return;
        }

        try
        {
            await _observationRepository.SetReviewStatusAsync(
                observation.Id,
                reviewStatus,
                _applicationStopping);
        }
        catch (OperationCanceledException) when (_applicationStopping.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to update review status for observation {ObservationId}", observation.Id);
            ErrorMessage = "The observation review status could not be saved.";
            return;
        }

        try
        {
            await LoadObservationsAsync(_applicationStopping);
        }
        catch (OperationCanceledException) when (_applicationStopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Review status was saved, but active observations could not be refreshed for {ObservationId}",
                observation.Id);
            ErrorMessage = "The review outcome was saved, but active findings could not be refreshed.";
        }
    }

    private void OnLlamaEngineStatusChanged(object? sender, EventArgs eventArgs)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshAnalysisCapability();
            return;
        }

        _ = dispatcher.BeginInvoke(RefreshAnalysisCapability);
    }

    private void OnAnalysisProviderSelectionChanged(object? sender, EventArgs eventArgs)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshAnalysisCapability();
            return;
        }

        _ = dispatcher.BeginInvoke(RefreshAnalysisCapability);
    }

    private void RefreshAnalysisCapability()
    {
        OnPropertyChanged(nameof(Capability));
        OnPropertyChanged(nameof(CanAnalyze));
        AnalyzeCommand.NotifyCanExecuteChanged();
    }
}
