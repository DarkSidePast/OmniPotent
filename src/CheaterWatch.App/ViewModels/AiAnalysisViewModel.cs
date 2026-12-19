using System.Collections.ObjectModel;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CheaterWatch.App.ViewModels;

public sealed class AiAnalysisViewModel(
    IVisualObservationRepository observationRepository,
    IHostApplicationLifetime applicationLifetime,
    ILogger<AiAnalysisViewModel> logger) : ObservableObject
{
    private bool _isLoading;
    private bool _hasLoaded;
    private string? _errorMessage;
    private GameplayAnalysisMetrics _metrics = new(0, 0, 0, 0, 0, 0, 0, null, 0, 0, 0, 0);

    public GameplayAnalysisMetrics Metrics
    {
        get => _metrics;
        private set
        {
            if (SetProperty(ref _metrics, value))
            {
                OnPropertyChanged(nameof(HasClaims));
                OnPropertyChanged(nameof(AverageConfidenceText));
                OnPropertyChanged(nameof(HumanConfirmationText));
                OnPropertyChanged(nameof(UserDismissalText));
            }
        }
    }

    public ObservableCollection<GameplayObservation> RecentOutcomes { get; } = [];

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public bool HasLoaded
    {
        get => _hasLoaded;
        private set => SetProperty(ref _hasLoaded, value);
    }

    public bool HasClaims => Metrics.TotalClaims > 0;
    public bool HasRecentOutcomes => RecentOutcomes.Count > 0;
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

    public string AverageConfidenceText => Metrics.AverageReportedConfidence is { } confidence
        ? $"{confidence:P0} average provider/model-reported confidence; not evidence strength"
        : "No model confidence values were reported.";

    public string HumanConfirmationText => Metrics.HumanConfirmationShare is { } share
        ? $"{share:P0} of reviewed claims were user-confirmed; this is not model accuracy."
        : "Reliability unavailable until at least one claim has a recorded human outcome.";

    public string UserDismissalText => Metrics.UserDismissalShare is { } share
        ? $"{share:P0} of reviewed claims were user-dismissed; dismissal alone does not prove a false positive."
        : "No reviewed outcomes are available for a dismissal indicator.";

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoading)
        {
            return;
        }

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            applicationLifetime.ApplicationStopping);
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var metricsTask = observationRepository.GetMetricsAsync(linkedCancellation.Token);
            var outcomesTask = observationRepository.GetRecentReviewedAiAsync(25, linkedCancellation.Token);
            await Task.WhenAll(metricsTask, outcomesTask);
            Metrics = await metricsTask;
            RecentOutcomes.Clear();
            foreach (var outcome in await outcomesTask)
            {
                RecentOutcomes.Add(outcome);
            }

            OnPropertyChanged(nameof(HasRecentOutcomes));
            HasLoaded = true;
        }
        catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unable to load AI analysis reliability metrics");
            ErrorMessage = "AI analysis metrics could not be loaded from the local database.";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
