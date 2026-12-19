using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using ScreenRecorderLib;

namespace CheaterWatch.App;

public sealed class ScreenRecorderCaptureProvider : IGameCaptureProvider
{
    private const int FramePreviewWidth = 320;
    private const int FramePreviewHeight = 180;
    private const int MaximumFrameSampleLength = 1_048_576;

    public async Task<IGameCaptureSession> StartAsync(
        IntPtr windowHandle,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("A valid game window is required.", nameof(windowHandle));
        }

        var session = new ScreenRecorderCaptureSession(CreateWindowRecorder(windowHandle));
        try
        {
            await session.StartAsync(outputPath, cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static Recorder CreateWindowRecorder(IntPtr windowHandle)
    {
        var options = RecorderOptions.Default;
        options.SourceOptions.RecordingSources = [new WindowRecordingSource(windowHandle)];
        options.VideoEncoderOptions.Encoder = new H264VideoEncoder();
        options.AudioOptions.IsAudioEnabled = false;
        options.OutputOptions.IsVideoFramePreviewEnabled = true;
        options.OutputOptions.VideoFramePreviewSize = new ScreenSize(FramePreviewWidth, FramePreviewHeight);
        return Recorder.CreateRecorder(options);
    }

    private sealed class ScreenRecorderCaptureSession(Recorder recorder) : IGameCaptureSession, IGameFrameSampleSource
    {
        private static readonly TimeSpan FrameSampleInterval = TimeSpan.FromSeconds(1);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly GameFrameSampleStream _frameSamples = new();
        private Exception? _failure;
        private long _lastSampleTick;
        private int _frameSamplingFailed;
        private bool _disposed;

        public IAsyncEnumerable<GameFrameSample> ReadFramesAsync(CancellationToken cancellationToken = default) =>
            _frameSamples.ReadFramesAsync(cancellationToken);

        public async Task StartAsync(string outputPath, CancellationToken cancellationToken)
        {
            SubscribeToRecorderEvents();
            recorder.Record(outputPath);
            await _started.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (recorder.Status is RecorderStatus.Recording or RecorderStatus.Paused)
            {
                recorder.Stop();
            }

            await _completed.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            if (_failure is not null)
            {
                throw new IOException("The capture provider failed to finalize the recording.", _failure);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            UnsubscribeFromRecorderEvents();
            _frameSamples.TryComplete();
            recorder.Dispose();
            return ValueTask.CompletedTask;
        }

        private void SubscribeToRecorderEvents()
        {
            recorder.OnStatusChanged += OnStatusChanged;
            recorder.OnRecordingFailed += OnRecordingFailed;
            recorder.OnRecordingComplete += OnRecordingComplete;
            recorder.OnFrameRecorded += OnFrameRecorded;
        }

        private void UnsubscribeFromRecorderEvents()
        {
            recorder.OnStatusChanged -= OnStatusChanged;
            recorder.OnRecordingFailed -= OnRecordingFailed;
            recorder.OnRecordingComplete -= OnRecordingComplete;
            recorder.OnFrameRecorded -= OnFrameRecorded;
        }

        private void OnStatusChanged(object? sender, RecordingStatusEventArgs args)
        {
            if (args.Status == RecorderStatus.Recording)
            {
                _started.TrySetResult();
            }
        }

        private void OnRecordingFailed(object? sender, RecordingFailedEventArgs args)
        {
            CompleteRecording(new IOException(args.Error));
        }

        private void OnRecordingComplete(object? sender, RecordingCompleteEventArgs args) =>
            CompleteRecording();

        private void OnFrameRecorded(object? sender, FrameRecordedEventArgs args)
        {
            if (Volatile.Read(ref _frameSamplingFailed) != 0)
            {
                return;
            }

            try
            {
                if (!ShouldSampleFrame())
                {
                    return;
                }

                var bitmap = args.BitmapData;
                if (bitmap is null)
                {
                    return;
                }

                var pixelLength = GetPixelLength(bitmap);
                var pixels = new byte[pixelLength];
                // ScreenRecorderLib unmaps this buffer as soon as the callback returns.
                Marshal.Copy(bitmap.Data, pixels, 0, pixelLength);
                _frameSamples.TryPublish(new GameFrameSample(
                    DateTimeOffset.FromUnixTimeMilliseconds(args.Timestamp),
                    args.FrameNumber,
                    bitmap.Width,
                    bitmap.Height,
                    bitmap.Stride,
                    pixels));
            }
            catch (Exception exception)
            {
                if (Interlocked.Exchange(ref _frameSamplingFailed, 1) == 0)
                {
                    _frameSamples.TryComplete(exception);
                }
            }
        }

        private bool ShouldSampleFrame()
        {
            var currentTick = Stopwatch.GetTimestamp();
            while (true)
            {
                var lastTick = Volatile.Read(ref _lastSampleTick);
                if (lastTick != 0 && Stopwatch.GetElapsedTime(lastTick, currentTick) < FrameSampleInterval)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _lastSampleTick, currentTick, lastTick) == lastTick)
                {
                    return true;
                }
            }
        }

        private static int GetPixelLength(FrameBitmapData bitmap)
        {
            if (bitmap.Data == IntPtr.Zero || bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.Stride <= 0)
            {
                throw new InvalidDataException("ScreenRecorderLib returned invalid frame dimensions or data.");
            }

            var minimumStride = checked(bitmap.Width * 4);
            var pixelLength = checked(bitmap.Stride * bitmap.Height);
            if (bitmap.Stride < minimumStride ||
                bitmap.Length < pixelLength ||
                pixelLength > MaximumFrameSampleLength)
            {
                throw new InvalidDataException("ScreenRecorderLib returned an unsupported frame buffer.");
            }

            return pixelLength;
        }

        private void CompleteRecording(Exception? failure = null)
        {
            if (failure is not null)
            {
                _failure = failure;
                _started.TrySetException(failure);
            }

            _completed.TrySetResult();
            _frameSamples.TryComplete(failure);
        }
    }
}
