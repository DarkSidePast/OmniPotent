using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Infrastructure.Media;

public sealed class FfmpegFrameExtractionService : IFrameExtractionService
{
    private const int MaximumEncodedFrameBytes = 32 * 1024 * 1024;
    private const long MaximumFramePixelCount = 33_177_600;
    private const int MaximumDiagnosticLineLength = 2_048;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromMinutes(10);
    private static readonly Regex PtsTimePattern = new(
        @"pts_time:(?<value>-?\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private readonly string? _ffmpegPath;
    private readonly string? _ffprobePath;

    public FfmpegFrameExtractionService(string? executablePath = null)
        : this(executablePath, probeExecutablePath: null)
    {
    }

    public FfmpegFrameExtractionService(string? executablePath, string? probeExecutablePath)
    {
        _ffmpegPath = ResolveExecutable(executablePath, "ffmpeg");
        _ffprobePath = ResolveExecutable(probeExecutablePath, "ffprobe");
    }

    public bool IsAvailable => _ffmpegPath is not null && _ffprobePath is not null;

    public string? UnavailableReason
    {
        get
        {
            if (IsAvailable)
            {
                return null;
            }

            var missing = new List<string>(2);
            if (_ffmpegPath is null)
            {
                missing.Add("FFmpeg");
            }

            if (_ffprobePath is null)
            {
                missing.Add("FFprobe");
            }

            var message = missing.Count == 2
                ? "FFmpeg and FFprobe were not found on PATH."
                : $"{missing[0]} was not found on PATH.";
            return $"{message} Install a trusted FFmpeg build that includes both tools to enable video frame extraction.";
        }
    }

    public async IAsyncEnumerable<GameplayFrame> ExtractFramesAsync(
        EvidenceRecord evidence,
        TimeSpan sampleInterval,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (sampleInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleInterval), "The sample interval must be positive.");
        }

        var ffmpegPath = _ffmpegPath;
        var ffprobePath = _ffprobePath;
        if (ffmpegPath is null || ffprobePath is null)
        {
            throw new InvalidOperationException(UnavailableReason);
        }

        if (!File.Exists(evidence.FilePath))
        {
            throw new FileNotFoundException("The evidence recording does not exist.", evidence.FilePath);
        }

        if (!string.Equals(Path.GetExtension(evidence.FilePath), ".mp4", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("Only finalized MP4 recordings are supported for frame extraction.");
        }

        var metadata = await ProbeVideoAsync(ffprobePath, evidence.FilePath, cancellationToken).ConfigureAwait(false);
        using var process = new Process
        {
            StartInfo = CreateFfmpegStartInfo(ffmpegPath, evidence.FilePath, sampleInterval)
        };
        using var timeoutCancellation = new CancellationTokenSource(ExtractionTimeout);
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCancellation.Token);
        var timestamps = Channel.CreateBounded<double>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        StartProcess(process, "FFmpeg");
        using var stderrCancellation = CancellationTokenSource.CreateLinkedTokenSource(operationCancellation.Token);
        var stderrTask = ReadTimestampsAsync(
            process.StandardError,
            timestamps.Writer,
            stderrCancellation.Token);
        var extractionCompleted = false;
        try
        {
            var output = process.StandardOutput.BaseStream;
            var frameCount = 0;
            while (await WithTimeoutAsync(
                       token => ReadPngFrameAsync(output, token),
                       cancellationToken,
                       operationCancellation.Token,
                       timeoutCancellation.Token,
                       "FFmpeg frame extraction exceeded its 10-minute time limit.")
                   .ConfigureAwait(false) is { } image)
            {
                double absoluteTimestamp;
                try
                {
                    absoluteTimestamp = await WithTimeoutAsync(
                            token => timestamps.Reader.ReadAsync(token).AsTask(),
                            cancellationToken,
                            operationCancellation.Token,
                            timeoutCancellation.Token,
                            "FFmpeg frame extraction exceeded its 10-minute time limit.")
                        .ConfigureAwait(false);
                }
                catch (ChannelClosedException exception)
                {
                    throw new InvalidDataException(
                        "FFmpeg returned a frame without a presentation timestamp.",
                        exception);
                }

                var recordingOffsetSeconds = absoluteTimestamp - metadata.StartTime.TotalSeconds;
                if (!double.IsFinite(recordingOffsetSeconds) ||
                    recordingOffsetSeconds < 0 ||
                    recordingOffsetSeconds > metadata.Duration.TotalSeconds + 1 ||
                    recordingOffsetSeconds > TimeSpan.MaxValue.TotalSeconds)
                {
                    throw new InvalidDataException(
                        "FFmpeg returned a frame timestamp outside the inspected recording duration.");
                }

                var recordingOffset = TimeSpan.FromSeconds(recordingOffsetSeconds);
                frameCount++;
                yield return new GameplayFrame(
                    evidence.Id,
                    evidence.SessionId,
                    recordingOffset,
                    evidence.CapturedAtUtc + recordingOffset,
                    image.Width,
                    image.Height,
                    "image/png",
                    image.Bytes);
            }

            var trailingTimestampCount = 0;
            while (await WithTimeoutAsync(
                       token => timestamps.Reader.WaitToReadAsync(token).AsTask(),
                       cancellationToken,
                       operationCancellation.Token,
                       timeoutCancellation.Token,
                       "FFmpeg frame extraction exceeded its 10-minute time limit.")
                   .ConfigureAwait(false))
            {
                while (timestamps.Reader.TryRead(out _))
                {
                    trailingTimestampCount++;
                }
            }

            await WithTimeoutAsync(
                    token => process.WaitForExitAsync(token),
                    cancellationToken,
                    operationCancellation.Token,
                    timeoutCancellation.Token,
                    "FFmpeg frame extraction exceeded its 10-minute time limit.")
                .ConfigureAwait(false);
            var diagnostic = await WithTimeoutAsync(
                    _ => stderrTask,
                    cancellationToken,
                    operationCancellation.Token,
                    timeoutCancellation.Token,
                    "FFmpeg frame extraction exceeded its 10-minute time limit.")
                .ConfigureAwait(false);

            if (trailingTimestampCount > 0)
            {
                throw new InvalidDataException("FFmpeg returned timestamps without matching image frames.");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidDataException(
                    $"FFmpeg could not decode video codec '{metadata.CodecName}' from the evidence recording. " +
                    diagnostic);
            }

            if (frameCount == 0)
            {
                throw new InvalidDataException("FFmpeg did not find any video frames to analyze.");
            }

            extractionCompleted = true;
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }

                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (!extractionCompleted)
            {
                stderrCancellation.Cancel();
            }

            timestamps.Writer.TryComplete();
            try
            {
                await stderrTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!extractionCompleted && stderrCancellation.IsCancellationRequested)
            {
            }
        }
    }

    private static async Task<VideoMetadata> ProbeVideoAsync(
        string ffprobePath,
        string filePath,
        CancellationToken cancellationToken)
    {
        var startInfo = CreateFfprobeStartInfo(ffprobePath, filePath);
        using var process = new Process { StartInfo = startInfo };
        using var timeoutCancellation = new CancellationTokenSource(ProbeTimeout);
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCancellation.Token);

        StartProcess(process, "FFprobe");
        var outputTask = process.StandardOutput.ReadToEndAsync(operationCancellation.Token);
        var diagnosticTask = ReadDiagnosticsAsync(process.StandardError, operationCancellation.Token);
        try
        {
            await WithTimeoutAsync(
                    token => process.WaitForExitAsync(token),
                    cancellationToken,
                    operationCancellation.Token,
                    timeoutCancellation.Token,
                    "FFprobe metadata inspection exceeded its 15-second time limit.")
                .ConfigureAwait(false);

            var output = await WithTimeoutAsync(
                    _ => outputTask,
                    cancellationToken,
                    operationCancellation.Token,
                    timeoutCancellation.Token,
                    "FFprobe metadata inspection exceeded its 15-second time limit.")
                .ConfigureAwait(false);
            var diagnostic = await WithTimeoutAsync(
                    _ => diagnosticTask,
                    cancellationToken,
                    operationCancellation.Token,
                    timeoutCancellation.Token,
                    "FFprobe metadata inspection exceeded its 15-second time limit.")
                .ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                throw new InvalidDataException(
                    $"FFprobe could not inspect the finalized MP4 recording. {diagnostic}".Trim());
            }

            return ParseVideoMetadata(output);
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested &&
            timeoutCancellation.IsCancellationRequested)
        {
            throw new TimeoutException("FFprobe metadata inspection exceeded its 15-second time limit.");
        }
        finally
        {
            await StopProcessAsync(process).ConfigureAwait(false);
            if (!outputTask.IsCompleted || !diagnosticTask.IsCompleted)
            {
                operationCancellation.Cancel();
            }

            await ObserveCancelledTaskAsync(outputTask, operationCancellation.Token).ConfigureAwait(false);
            await ObserveCancelledTaskAsync(diagnosticTask, operationCancellation.Token).ConfigureAwait(false);
        }
    }

    private static VideoMetadata ParseVideoMetadata(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("streams", out var streams) ||
                streams.ValueKind != JsonValueKind.Array ||
                streams.GetArrayLength() == 0)
            {
                throw new InvalidDataException("FFprobe did not find a video stream in the MP4 recording.");
            }

            var stream = streams[0];
            var codecName = GetString(stream, "codec_name");
            var width = GetInt32(stream, "width");
            var height = GetInt32(stream, "height");
            if (string.IsNullOrWhiteSpace(codecName) ||
                width <= 0 ||
                height <= 0 ||
                (long)width * height > MaximumFramePixelCount)
            {
                throw new InvalidDataException("FFprobe returned invalid or unsupported video stream metadata.");
            }

            if (!root.TryGetProperty("format", out var format))
            {
                throw new InvalidDataException("FFprobe did not return MP4 container metadata.");
            }

            var formatName = GetString(format, "format_name");
            if (string.IsNullOrWhiteSpace(formatName) ||
                !formatName.Split(',').Any(static name =>
                    name.Equals("mp4", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("mov", StringComparison.OrdinalIgnoreCase)))
            {
                throw new NotSupportedException("The evidence container is not a supported MP4/MOV format.");
            }

            var durationSeconds = GetDouble(format, "duration");
            if (!double.IsFinite(durationSeconds) ||
                durationSeconds <= 0 ||
                durationSeconds > TimeSpan.MaxValue.TotalSeconds)
            {
                throw new InvalidDataException("FFprobe returned an invalid recording duration.");
            }

            var startTimeSeconds = TryGetDouble(stream, "start_time", out var streamStart)
                ? streamStart
                : TryGetDouble(format, "start_time", out var formatStart)
                    ? formatStart
                    : 0;
            if (!double.IsFinite(startTimeSeconds) ||
                Math.Abs(startTimeSeconds) > TimeSpan.MaxValue.TotalSeconds)
            {
                throw new InvalidDataException("FFprobe returned an invalid video start timestamp.");
            }

            return new VideoMetadata(
                codecName,
                TimeSpan.FromSeconds(startTimeSeconds),
                TimeSpan.FromSeconds(durationSeconds));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("FFprobe returned malformed metadata for the MP4 recording.", exception);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("FFprobe returned malformed numeric video metadata.", exception);
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException("FFprobe returned out-of-range video metadata.", exception);
        }
    }

    private static ProcessStartInfo CreateFfprobeStartInfo(string executablePath, string filePath)
    {
        var startInfo = CreateBaseStartInfo(executablePath);
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-select_streams");
        startInfo.ArgumentList.Add("v:0");
        startInfo.ArgumentList.Add("-protocol_whitelist");
        startInfo.ArgumentList.Add("file,pipe");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("stream=codec_name,width,height,start_time:format=format_name,duration,start_time");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add(filePath);
        return startInfo;
    }

    private static ProcessStartInfo CreateFfmpegStartInfo(
        string executablePath,
        string filePath,
        TimeSpan sampleInterval)
    {
        var intervalSeconds = sampleInterval.TotalSeconds.ToString("R", CultureInfo.InvariantCulture);
        var filter = $"select='isnan(prev_selected_t)+gte(t-prev_selected_t\\,{intervalSeconds})',showinfo";
        var startInfo = CreateBaseStartInfo(executablePath);
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("info");
        startInfo.ArgumentList.Add("-xerror");
        startInfo.ArgumentList.Add("-protocol_whitelist");
        startInfo.ArgumentList.Add("file,pipe");
        startInfo.ArgumentList.Add("-copyts");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(filePath);
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:v:0");
        startInfo.ArgumentList.Add("-an");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add(filter);
        startInfo.ArgumentList.Add("-fps_mode");
        startInfo.ArgumentList.Add("passthrough");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("image2pipe");
        startInfo.ArgumentList.Add("-vcodec");
        startInfo.ArgumentList.Add("png");
        startInfo.ArgumentList.Add("pipe:1");
        return startInfo;
    }

    private static ProcessStartInfo CreateBaseStartInfo(string executablePath) =>
        new()
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };

    private static void StartProcess(Process process, string toolName)
    {
        try
        {
            if (!process.Start())
            {
                throw new IOException($"{toolName} could not be started.");
            }
        }
        catch (Win32Exception exception)
        {
            throw new IOException(
                $"{toolName} could not be started from the discovered executable path.",
                exception);
        }
    }

    private static async Task<string> ReadTimestampsAsync(
        StreamReader stderr,
        ChannelWriter<double> timestamps,
        CancellationToken cancellationToken)
    {
        try
        {
            var diagnostics = new Queue<string>();
            while (await stderr.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                AddDiagnostic(diagnostics, line);
                var match = PtsTimePattern.Match(line);
                if (match.Success &&
                    double.TryParse(
                        match.Groups["value"].Value,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var seconds) &&
                    double.IsFinite(seconds))
                {
                    await timestamps.WriteAsync(seconds, cancellationToken).ConfigureAwait(false);
                }
            }

            timestamps.TryComplete();
            return string.Join(Environment.NewLine, diagnostics);
        }
        catch (Exception exception)
        {
            timestamps.TryComplete(exception);
            throw;
        }
    }

    private static async Task<string> ReadDiagnosticsAsync(
        StreamReader stderr,
        CancellationToken cancellationToken)
    {
        var diagnostics = new Queue<string>();
        while (await stderr.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            AddDiagnostic(diagnostics, line);
        }

        return string.Join(Environment.NewLine, diagnostics);
    }

    private static void AddDiagnostic(Queue<string> diagnostics, string line)
    {
        diagnostics.Enqueue(line.Length > MaximumDiagnosticLineLength
            ? line[..MaximumDiagnosticLineLength]
            : line);
        if (diagnostics.Count > 8)
        {
            diagnostics.Dequeue();
        }
    }

    private static async Task<PngFrame?> ReadPngFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var signature = new byte[PngSignature.Length];
        var firstByte = new byte[1];
        if (await stream.ReadAsync(firstByte, cancellationToken).ConfigureAwait(false) == 0)
        {
            return null;
        }

        signature[0] = firstByte[0];
        try
        {
            await stream.ReadExactlyAsync(signature.AsMemory(1), cancellationToken).ConfigureAwait(false);
            if (!signature.AsSpan().SequenceEqual(PngSignature))
            {
                throw new InvalidDataException("FFmpeg returned an invalid PNG frame.");
            }

            using var image = new MemoryStream();
            image.Write(signature);
            var chunkHeader = new byte[8];
            var totalLength = signature.Length;
            var foundImageEnd = false;
            while (!foundImageEnd)
            {
                await stream.ReadExactlyAsync(chunkHeader, cancellationToken).ConfigureAwait(false);
                var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader);
                if (chunkLength > MaximumEncodedFrameBytes)
                {
                    throw new InvalidDataException("FFmpeg returned a PNG frame larger than the supported limit.");
                }

                totalLength = checked(totalLength + chunkHeader.Length + (int)chunkLength + sizeof(uint));
                if (totalLength > MaximumEncodedFrameBytes)
                {
                    throw new InvalidDataException("FFmpeg returned a PNG frame larger than the supported limit.");
                }

                image.Write(chunkHeader);
                var chunk = new byte[checked((int)chunkLength + sizeof(uint))];
                await stream.ReadExactlyAsync(chunk, cancellationToken).ConfigureAwait(false);
                image.Write(chunk);
                foundImageEnd = chunkHeader.AsSpan(4, 4).SequenceEqual("IEND"u8);
            }

            var bytes = image.GetBuffer();
            var length = checked((int)image.Length);
            if (length < 24 ||
                !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            {
                throw new InvalidDataException("FFmpeg returned a PNG frame without image dimensions.");
            }

            var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
            var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
            if (width <= 0 || height <= 0 || (long)width * height > MaximumFramePixelCount)
            {
                throw new InvalidDataException("FFmpeg returned invalid or unsupported PNG frame dimensions.");
            }

            return new PngFrame(bytes.AsMemory(0, length), width, height);
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException("FFmpeg returned a truncated PNG frame.", exception);
        }
    }

    private static async Task<T> WithTimeoutAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken userCancellationToken,
        CancellationToken operationToken,
        CancellationToken timeoutToken,
        string timeoutMessage)
    {
        try
        {
            return await operation(operationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            !userCancellationToken.IsCancellationRequested &&
            timeoutToken.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage);
        }
    }

    private static async Task WithTimeoutAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken userCancellationToken,
        CancellationToken operationToken,
        CancellationToken timeoutToken,
        string timeoutMessage)
    {
        try
        {
            await operation(operationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            !userCancellationToken.IsCancellationRequested &&
            timeoutToken.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage);
        }
    }

    private static async Task StopProcessAsync(Process process)
    {
        if (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }
        }

        if (!process.HasExited)
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task ObserveCancelledTaskAsync(Task task, CancellationToken cancellationToken)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static string? ResolveExecutable(string? configuredPath, string name)
    {
        if (configuredPath is not null)
        {
            return File.Exists(configuredPath) ? Path.GetFullPath(configuredPath) : null;
        }

        var executableName = OperatingSystem.IsWindows() ? $"{name}.exe" : name;
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var normalizedDirectory = directory.Trim().Trim('"');
            if (normalizedDirectory.Length == 0)
            {
                continue;
            }

            var candidate = Path.Combine(normalizedDirectory, executableName);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int GetInt32(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) &&
        property.TryGetInt32(out var value)
            ? value
            : 0;

    private static double GetDouble(JsonElement element, string propertyName) =>
        TryGetDouble(element, propertyName, out var value) ? value : double.NaN;

    private static bool TryGetDouble(JsonElement element, string propertyName, out double value)
    {
        value = 0;
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number)
        {
            return property.TryGetDouble(out value);
        }

        return property.ValueKind == JsonValueKind.String &&
               double.TryParse(
                   property.GetString(),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out value);
    }

    private sealed record PngFrame(ReadOnlyMemory<byte> Bytes, int Width, int Height);

    private sealed record VideoMetadata(string CodecName, TimeSpan StartTime, TimeSpan Duration);
}
