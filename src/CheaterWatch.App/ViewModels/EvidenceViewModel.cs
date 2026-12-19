using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CheaterWatch.Application;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CheaterWatch.App.ViewModels;

public sealed class EvidenceViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 24;
    private readonly EvidenceLibraryQueries _evidenceQueries;
    private readonly ILogger<EvidenceViewModel> _logger;
    private readonly CancellationToken _applicationStopping;
    private readonly MediaPlayer _videoPlayer = new();
    private readonly DispatcherTimer _playbackTimer;
    private bool _isLoading;
    private bool _hasLoaded;
    private bool _isDetailsLoading;
    private bool _isPreviewLoading;
    private bool _hasError;
    private bool _hasDetailsError;
    private bool _hasPreviewError;
    private bool _showFullEvidencePaths;
    private string? _errorMessage;
    private string? _detailsErrorMessage;
    private string _previewMessage = "Select an evidence item to inspect its original file.";
    private string _searchText = string.Empty;
    private EvidenceFileType _selectedFileType;
    private Guid? _selectedSessionId;
    private EvidencePageEntry? _selectedEntry;
    private EvidenceDetails? _selectedDetails;
    private BitmapSource? _previewImage;
    private Uri? _videoPreviewUri;
    private long _totalCount;
    private int _pageIndex;
    private double _videoPositionSeconds;
    private double _videoDurationSeconds;
    private double _videoWidth = 16;
    private double _videoHeight = 9;
    private bool _isVideoPlaying;
    private bool _updatingVideoPosition;
    private bool _applyingPage;
    private CancellationTokenSource? _pageLoadCancellation;
    private CancellationTokenSource? _detailsLoadCancellation;

    public EvidenceViewModel(
        EvidenceLibraryQueries evidenceQueries,
        IHostApplicationLifetime applicationLifetime,
        ILogger<EvidenceViewModel> logger)
    {
        _evidenceQueries = evidenceQueries;
        _applicationStopping = applicationLifetime.ApplicationStopping;
        _logger = logger;
        _videoPlayer.MediaOpened += OnVideoMediaOpened;
        _videoPlayer.MediaFailed += OnVideoMediaFailed;
        _playbackTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(250),
            DispatcherPriority.Background,
            OnPlaybackTimerTick,
            Dispatcher.CurrentDispatcher);
        ApplyFiltersCommand = new AsyncCommand(_ => LoadAsync());
        PreviousPageCommand = new AsyncCommand(_ => ChangePageAsync(-1), _ => CanGoToPreviousPage);
        NextPageCommand = new AsyncCommand(_ => ChangePageAsync(1), _ => CanGoToNextPage);
        PlayVideoCommand = new AsyncCommand(_ => ChangePlaybackAsync(PlaybackAction.Play), _ => HasVideoPreview);
        PauseVideoCommand = new AsyncCommand(_ => ChangePlaybackAsync(PlaybackAction.Pause), _ => HasVideoPreview);
        StopVideoCommand = new AsyncCommand(_ => ChangePlaybackAsync(PlaybackAction.Stop), _ => HasVideoPreview);
        OpenSessionCommand = new AsyncCommand(
            _ =>
            {
                if (SelectedDetails?.Entry.Session is { } session)
                {
                    SessionNavigationRequested?.Invoke(session.Id);
                }

                return Task.CompletedTask;
            },
            _ => SelectedDetails?.Entry.Session is not null);
    }

    public ObservableCollection<EvidencePageEntry> EvidenceRecords { get; } = [];
    public ObservableCollection<EvidenceSessionFilterOption> SessionFilters { get; } = [];
    public IReadOnlyList<EvidenceFileType> FileTypeFilters { get; } = Enum.GetValues<EvidenceFileType>();

    public AsyncCommand ApplyFiltersCommand { get; }
    public AsyncCommand PreviousPageCommand { get; }
    public AsyncCommand NextPageCommand { get; }
    public AsyncCommand PlayVideoCommand { get; }
    public AsyncCommand PauseVideoCommand { get; }
    public AsyncCommand StopVideoCommand { get; }
    public AsyncCommand OpenSessionCommand { get; }

    public event Action<Guid>? SessionNavigationRequested;

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(IsNotLoading));
                OnPropertyChanged(nameof(HasEmptyWorkspace));
                OnPropertyChanged(nameof(HasNoResults));
                PreviousPageCommand.NotifyCanExecuteChanged();
                NextPageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsNotLoading => !IsLoading;

    public bool HasLoaded
    {
        get => _hasLoaded;
        private set
        {
            if (SetProperty(ref _hasLoaded, value))
            {
                OnPropertyChanged(nameof(HasEmptyWorkspace));
                OnPropertyChanged(nameof(HasNoResults));
            }
        }
    }

    public bool IsDetailsLoading
    {
        get => _isDetailsLoading;
        private set => SetProperty(ref _isDetailsLoading, value);
    }

    public bool IsPreviewLoading
    {
        get => _isPreviewLoading;
        private set => SetProperty(ref _isPreviewLoading, value);
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public bool HasDetailsError
    {
        get => _hasDetailsError;
        private set => SetProperty(ref _hasDetailsError, value);
    }

    public bool HasPreviewError
    {
        get => _hasPreviewError;
        private set
        {
            if (SetProperty(ref _hasPreviewError, value))
            {
                OnPropertyChanged(nameof(HasImagePreview));
                OnPropertyChanged(nameof(HasVideoPreview));
                NotifyPlaybackCommands();
            }
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                HasError = !string.IsNullOrEmpty(value);
            }
        }
    }

    public string? DetailsErrorMessage
    {
        get => _detailsErrorMessage;
        private set
        {
            if (SetProperty(ref _detailsErrorMessage, value))
            {
                HasDetailsError = !string.IsNullOrEmpty(value);
            }
        }
    }

    public string PreviewMessage
    {
        get => _previewMessage;
        private set => SetProperty(ref _previewMessage, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                NotifyEmptyStates();
            }
        }
    }

    public EvidenceFileType SelectedFileType
    {
        get => _selectedFileType;
        set
        {
            if (SetProperty(ref _selectedFileType, value))
            {
                NotifyEmptyStates();
                if (HasLoaded && !_applyingPage)
                {
                    _ = LoadAsync();
                }
            }
        }
    }

    public Guid? SelectedSessionId
    {
        get => _selectedSessionId;
        set
        {
            if (SetProperty(ref _selectedSessionId, value))
            {
                NotifyEmptyStates();
                if (HasLoaded && !_applyingPage)
                {
                    _ = LoadAsync();
                }
            }
        }
    }

    public bool ShowFullEvidencePaths
    {
        get => _showFullEvidencePaths;
        private set => SetProperty(ref _showFullEvidencePaths, value);
    }

    public EvidencePageEntry? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (SetProperty(ref _selectedEntry, value))
            {
                OnPropertyChanged(nameof(HasSelectedEntry));
                _ = LoadDetailsAndPreviewAsync(value);
            }
        }
    }

    public EvidenceDetails? SelectedDetails
    {
        get => _selectedDetails;
        private set
        {
            if (SetProperty(ref _selectedDetails, value))
            {
                OnPropertyChanged(nameof(HasSelectedDetails));
                OpenSessionCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public BitmapSource? PreviewImage
    {
        get => _previewImage;
        private set
        {
            if (SetProperty(ref _previewImage, value))
            {
                OnPropertyChanged(nameof(HasImagePreview));
            }
        }
    }

    public Uri? VideoPreviewUri
    {
        get => _videoPreviewUri;
        private set
        {
            if (SetProperty(ref _videoPreviewUri, value))
            {
                OnPropertyChanged(nameof(HasVideoPreview));
                NotifyPlaybackCommands();
            }
        }
    }

    public MediaPlayer VideoPlayer => _videoPlayer;
    public bool HasSelectedEntry => SelectedEntry is not null;
    public bool HasSelectedDetails => SelectedDetails is not null;
    public bool HasImagePreview => PreviewImage is not null && !HasPreviewError;
    public bool HasVideoPreview => VideoPreviewUri is not null && !HasPreviewError;
    public bool HasPreviewContent => HasImagePreview || HasVideoPreview;
    public bool HasEvidence => EvidenceRecords.Count > 0;
    public bool HasEmptyWorkspace => HasLoaded && !IsLoading && !HasError && TotalCount == 0 &&
                                     string.IsNullOrWhiteSpace(SearchText) &&
                                     SelectedFileType == EvidenceFileType.All &&
                                     SelectedSessionId is null;
    public bool HasNoResults => HasLoaded && !IsLoading && !HasError && TotalCount == 0 && !HasEmptyWorkspace;

    public long TotalCount
    {
        get => _totalCount;
        private set
        {
            if (SetProperty(ref _totalCount, value))
            {
                OnPropertyChanged(nameof(PageSummary));
                NotifyEmptyStates();
            }
        }
    }

    public int PageIndex
    {
        get => _pageIndex;
        private set
        {
            if (SetProperty(ref _pageIndex, value))
            {
                OnPropertyChanged(nameof(PageSummary));
                PreviousPageCommand.NotifyCanExecuteChanged();
                NextPageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string PageSummary =>
        TotalCount == 0
            ? "No matching evidence"
            : $"Showing {PageIndex * PageSize + 1}-{Math.Min((PageIndex + 1L) * PageSize, TotalCount)} of {TotalCount}";

    public double VideoPositionSeconds
    {
        get => _videoPositionSeconds;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var boundedPosition = Math.Clamp(value, 0, Math.Max(0, _videoDurationSeconds));
            if (SetProperty(ref _videoPositionSeconds, boundedPosition))
            {
                OnPropertyChanged(nameof(VideoPositionText));
                if (!_updatingVideoPosition && HasVideoPreview && _videoDurationSeconds > 0)
                {
                    _videoPlayer.Position = TimeSpan.FromSeconds(boundedPosition);
                }
            }
        }
    }

    public double VideoDurationSeconds
    {
        get => _videoDurationSeconds;
        private set
        {
            if (SetProperty(ref _videoDurationSeconds, value))
            {
                OnPropertyChanged(nameof(VideoDurationText));
            }
        }
    }

    public Rect VideoDrawingRect => new(0, 0, VideoWidth, VideoHeight);

    public double VideoWidth
    {
        get => _videoWidth;
        private set
        {
            if (SetProperty(ref _videoWidth, value))
            {
                OnPropertyChanged(nameof(VideoDrawingRect));
            }
        }
    }

    public double VideoHeight
    {
        get => _videoHeight;
        private set
        {
            if (SetProperty(ref _videoHeight, value))
            {
                OnPropertyChanged(nameof(VideoDrawingRect));
            }
        }
    }

    public string VideoPositionText => FormatPlaybackTime(VideoPositionSeconds);
    public string VideoDurationText => FormatPlaybackTime(VideoDurationSeconds);

    public bool IsVideoPlaying
    {
        get => _isVideoPlaying;
        private set => SetProperty(ref _isVideoPlaying, value);
    }

    private bool CanGoToPreviousPage => !IsLoading && PageIndex > 0;
    private bool CanGoToNextPage => !IsLoading && (PageIndex + 1L) * PageSize < TotalCount;

    public Task LoadAsync(CancellationToken cancellationToken = default)
    {
        PageIndex = 0;
        return LoadPageAsync(cancellationToken);
    }

    private async Task ChangePageAsync(int direction)
    {
        var targetPage = PageIndex + direction;
        if (targetPage < 0 || targetPage * (long)PageSize >= TotalCount)
        {
            return;
        }

        PageIndex = targetPage;
        await LoadPageAsync();
    }

    private async Task LoadPageAsync(CancellationToken cancellationToken = default)
    {
        _pageLoadCancellation?.Cancel();
        var currentLoad = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _applicationStopping);
        _pageLoadCancellation = currentLoad;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var library = await _evidenceQueries.GetPageAsync(
                new EvidencePageQuery(
                    SearchText,
                    SelectedFileType,
                    SelectedSessionId,
                    PageSize,
                    PageIndex * PageSize),
                currentLoad.Token).ConfigureAwait(true);
            if (currentLoad.IsCancellationRequested)
            {
                return;
            }

            var selectedId = SelectedEntry?.Evidence.Id;
            _applyingPage = true;
            EvidenceRecords.Clear();
            foreach (var record in library.Page.Entries)
            {
                EvidenceRecords.Add(record);
            }

            SessionFilters.Clear();
            foreach (var option in library.SessionFilters)
            {
                SessionFilters.Add(option);
            }

            if (SelectedSessionId is { } selectedSessionId &&
                SessionFilters.All(option => option.SessionId != selectedSessionId))
            {
                SelectedSessionId = null;
            }

            _applyingPage = false;
            ShowFullEvidencePaths = library.ShowFullPaths;
            TotalCount = library.Page.TotalCount;
            OnPropertyChanged(nameof(HasEvidence));
            NotifyEmptyStates();
            HasLoaded = true;
            SelectedEntry = EvidenceRecords.FirstOrDefault(item => item.Evidence.Id == selectedId) ??
                            EvidenceRecords.FirstOrDefault();
        }
        catch (OperationCanceledException) when (currentLoad.IsCancellationRequested)
        {
        }
        catch (Exception) when (currentLoad.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to load evidence records");
            ErrorMessage = "Evidence could not be loaded. Check the local database and try again.";
        }
        finally
        {
            if (ReferenceEquals(_pageLoadCancellation, currentLoad))
            {
                _pageLoadCancellation = null;
                IsLoading = false;
            }

            currentLoad.Dispose();
        }
    }

    private async Task LoadDetailsAndPreviewAsync(EvidencePageEntry? entry)
    {
        _detailsLoadCancellation?.Cancel();
        StopAndCloseVideo();
        PreviewImage = null;
        VideoPreviewUri = null;
        SelectedDetails = null;
        DetailsErrorMessage = null;
        HasPreviewError = false;
        VideoDurationSeconds = 0;
        VideoPositionSeconds = 0;
        VideoWidth = 16;
        VideoHeight = 9;
        IsVideoPlaying = false;
        if (entry is null)
        {
            PreviewMessage = "Select an evidence item to inspect its original file.";
            IsDetailsLoading = false;
            IsPreviewLoading = false;
            return;
        }

        var currentLoad = CancellationTokenSource.CreateLinkedTokenSource(_applicationStopping);
        _detailsLoadCancellation = currentLoad;
        IsDetailsLoading = true;
        IsPreviewLoading = true;
        PreviewMessage = "Loading the original evidence file…";
        try
        {
            try
            {
                SelectedDetails = await _evidenceQueries.GetDetailsAsync(entry, currentLoad.Token)
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (currentLoad.IsCancellationRequested)
            {
                return;
            }
            catch (Exception) when (currentLoad.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Unable to load linked details for evidence {EvidenceId}", entry.Evidence.Id);
                DetailsErrorMessage = "Linked session or observation details could not be loaded.";
            }

            await LoadPreviewAsync(entry.Evidence, currentLoad.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (currentLoad.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to prepare evidence preview for {EvidenceId}", entry.Evidence.Id);
            SetPreviewError("The original evidence preview could not be prepared.");
        }
        finally
        {
            if (ReferenceEquals(_detailsLoadCancellation, currentLoad))
            {
                _detailsLoadCancellation = null;
                IsDetailsLoading = false;
                IsPreviewLoading = false;
            }

            currentLoad.Dispose();
        }
    }

    private async Task LoadPreviewAsync(EvidenceRecord evidence, CancellationToken cancellationToken)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(evidence.FilePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _logger.LogWarning(exception, "Evidence {EvidenceId} has an invalid stored path", evidence.Id);
            SetPreviewError("The stored file path is invalid.");
            return;
        }

        if (!File.Exists(fullPath))
        {
            SetPreviewError("The original evidence file is missing or inaccessible at its stored path.");
            return;
        }

        if (EvidenceFileTypes.IsPreviewImage(evidence.FileName))
        {
            try
            {
                var image = await Task.Run(() => LoadImage(fullPath, cancellationToken), cancellationToken)
                    .ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                PreviewImage = image;
                PreviewMessage = "Original image loaded.";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                   NotSupportedException or ArgumentException or
                                                   FormatException or InvalidOperationException)
            {
                _logger.LogWarning(exception, "Unable to preview image evidence {EvidenceId}", evidence.Id);
                SetPreviewError("This image could not be decoded. The original evidence has not been changed.");
            }

            return;
        }

        if (EvidenceFileTypes.IsPreviewVideo(evidence.FileName))
        {
            try
            {
                VideoPreviewUri = new Uri(fullPath, UriKind.Absolute);
                _videoPlayer.Open(VideoPreviewUri);
                PreviewMessage = "MP4 ready. Use the playback controls to inspect the recording.";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                   NotSupportedException or ArgumentException or InvalidOperationException)
            {
                _logger.LogWarning(exception, "Unable to open video evidence {EvidenceId}", evidence.Id);
                SetPreviewError("This recording could not be opened by the local media player.");
            }

            return;
        }

        var fileType = EvidenceFileTypes.FromFileName(evidence.FileName);
        SetPreviewError(fileType == EvidenceFileType.Video
            ? "This video format is not supported by the in-app player. MP4 recordings are supported."
            : "No in-app preview is available for this file type. The original evidence is preserved.");
    }

    private static BitmapSource LoadImage(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 1600;
        image.UriSource = new Uri(path, UriKind.Absolute);
        image.EndInit();
        image.Freeze();
        cancellationToken.ThrowIfCancellationRequested();
        return image;
    }

    private void SetPreviewError(string message)
    {
        HasPreviewError = true;
        PreviewMessage = message;
    }

    private async Task ChangePlaybackAsync(PlaybackAction action)
    {
        try
        {
            switch (action)
            {
                case PlaybackAction.Play:
                    _videoPlayer.Play();
                    _playbackTimer.Start();
                    IsVideoPlaying = true;
                    break;
                case PlaybackAction.Pause:
                    _videoPlayer.Pause();
                    _playbackTimer.Stop();
                    IsVideoPlaying = false;
                    break;
                case PlaybackAction.Stop:
                    _videoPlayer.Stop();
                    _playbackTimer.Stop();
                    IsVideoPlaying = false;
                    VideoPositionSeconds = 0;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action), action, null);
            }
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogWarning(exception, "Video playback command failed for selected evidence");
            SetPreviewError("The recording is not ready for playback.");
        }

        await Task.CompletedTask;
    }

    private void OnVideoMediaOpened(object? sender, EventArgs e)
    {
        if (!_videoPlayer.NaturalDuration.HasTimeSpan)
        {
            return;
        }

        VideoDurationSeconds = _videoPlayer.NaturalDuration.TimeSpan.TotalSeconds;
        VideoWidth = Math.Max(1, _videoPlayer.NaturalVideoWidth);
        VideoHeight = Math.Max(1, _videoPlayer.NaturalVideoHeight);
        VideoPositionSeconds = _videoPlayer.Position.TotalSeconds;
        PreviewMessage = "Recording loaded. Use the playback controls to inspect it.";
    }

    private void OnVideoMediaFailed(object? sender, ExceptionEventArgs e)
    {
        _playbackTimer.Stop();
        IsVideoPlaying = false;
        _logger.LogWarning(e.ErrorException, "The selected video could not be decoded");
        SetPreviewError("Windows could not decode this recording. Check that the MP4 uses a supported codec.");
    }

    private void OnPlaybackTimerTick(object? sender, EventArgs e)
    {
        if (!_isVideoPlaying)
        {
            return;
        }

        _updatingVideoPosition = true;
        VideoPositionSeconds = _videoPlayer.Position.TotalSeconds;
        _updatingVideoPosition = false;
    }

    private void StopAndCloseVideo()
    {
        _playbackTimer.Stop();
        _videoPlayer.Stop();
        _videoPlayer.Close();
        IsVideoPlaying = false;
    }

    public void StopPlayback()
    {
        if (HasVideoPreview)
        {
            _videoPlayer.Stop();
            VideoPositionSeconds = 0;
        }

        _playbackTimer.Stop();
        IsVideoPlaying = false;
    }

    private void NotifyEmptyStates()
    {
        OnPropertyChanged(nameof(HasEmptyWorkspace));
        OnPropertyChanged(nameof(HasNoResults));
    }

    private void NotifyPlaybackCommands()
    {
        OnPropertyChanged(nameof(HasPreviewContent));
        PlayVideoCommand.NotifyCanExecuteChanged();
        PauseVideoCommand.NotifyCanExecuteChanged();
        StopVideoCommand.NotifyCanExecuteChanged();
    }

    private static string FormatPlaybackTime(double seconds) =>
        TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"h\:mm\:ss");

    public void SearchForEvidence(Guid evidenceId)
    {
        if (evidenceId == Guid.Empty)
        {
            throw new ArgumentException("An evidence ID is required.", nameof(evidenceId));
        }

        _applyingPage = true;
        SearchText = evidenceId.ToString("D");
        SelectedFileType = EvidenceFileType.All;
        SelectedSessionId = null;
        _applyingPage = false;
        PageIndex = 0;
    }

    public void Dispose()
    {
        _pageLoadCancellation?.Cancel();
        _detailsLoadCancellation?.Cancel();
        _videoPlayer.MediaOpened -= OnVideoMediaOpened;
        _videoPlayer.MediaFailed -= OnVideoMediaFailed;
        StopAndCloseVideo();
    }

    private enum PlaybackAction
    {
        Play,
        Pause,
        Stop
    }
}
