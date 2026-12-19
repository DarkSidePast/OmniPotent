using System.Diagnostics;
using System.Security.Cryptography;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Media;
using Xunit.Abstractions;

namespace CheaterWatch.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FfmpegPathCollection
{
    public const string Name = "FFmpeg PATH discovery";
}

[Collection(FfmpegPathCollection.Name)]
public sealed class FfmpegFrameExtractionServiceTests
{
    private readonly ITestOutputHelper _output;

    public FfmpegFrameExtractionServiceTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ExecutablesAreDiscoveredOnPath()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllBytes(Path.Combine(directory.Path, ExecutableName("ffmpeg")), []);
        File.WriteAllBytes(Path.Combine(directory.Path, ExecutableName("ffprobe")), []);
        var originalPath = Environment.GetEnvironmentVariable("PATH");

        try
        {
            Environment.SetEnvironmentVariable("PATH", directory.Path);

            var service = new FfmpegFrameExtractionService();

            Assert.True(service.IsAvailable);
            Assert.Null(service.UnavailableReason);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }

    [Fact]
    public void MissingExecutablesAreReportedSeparately()
    {
        using var directory = new TemporaryDirectory();
        var ffmpegPath = Path.Combine(directory.Path, ExecutableName("ffmpeg"));
        var ffprobePath = Path.Combine(directory.Path, ExecutableName("ffprobe"));
        File.WriteAllBytes(ffmpegPath, []);
        File.WriteAllBytes(ffprobePath, []);
        var missingFfmpeg = new FfmpegFrameExtractionService(
            Path.Combine(directory.Path, "missing-ffmpeg.exe"),
            ffprobePath);
        var missingFfprobe = new FfmpegFrameExtractionService(
            ffmpegPath,
            Path.Combine(directory.Path, "missing-ffprobe.exe"));

        Assert.False(missingFfmpeg.IsAvailable);
        Assert.Contains("FFmpeg was not found", missingFfmpeg.UnavailableReason);
        Assert.False(missingFfprobe.IsAvailable);
        Assert.Contains("FFprobe was not found", missingFfprobe.UnavailableReason);
    }

    [Fact]
    public async Task ValidSyntheticRecordingIsProbedAndExtractedWithSourceTimestamps()
    {
        if (!TryGetTools(out var ffmpegPath))
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var recordingPath = Path.Combine(directory.Path, "synthetic.mp4");
        await CreateSyntheticRecordingAsync(
            ffmpegPath,
            recordingPath,
            TimeSpan.FromSeconds(2),
            timestampStartOffset: TimeSpan.FromSeconds(5));
        var originalHash = await HashFileAsync(recordingPath);
        var evidence = CreateEvidence(recordingPath);
        var service = new FfmpegFrameExtractionService();

        var frames = await CollectFramesAsync(
            service.ExtractFramesAsync(evidence, TimeSpan.FromMilliseconds(500)));

        Assert.InRange(frames.Count, 3, 5);
        Assert.All(frames, frame =>
        {
            Assert.Equal(320, frame.Width);
            Assert.Equal(180, frame.Height);
            Assert.Equal("image/png", frame.MediaType);
            Assert.Equal(evidence.CapturedAtUtc + frame.RecordingOffset, frame.CapturedAtUtc);
            Assert.Equal(
                new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 },
                frame.EncodedImage.Span[..8].ToArray());
            Assert.InRange(frame.RecordingOffset, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        });

        Assert.InRange(frames[0].RecordingOffset, TimeSpan.Zero, TimeSpan.FromMilliseconds(50));
        for (var index = 1; index < frames.Count; index++)
        {
            var interval = frames[index].RecordingOffset - frames[index - 1].RecordingOffset;
            Assert.InRange(interval, TimeSpan.FromMilliseconds(450), TimeSpan.FromMilliseconds(550));
        }

        Assert.Equal(originalHash, await HashFileAsync(recordingPath));
        Assert.Equal([recordingPath], Directory.GetFiles(directory.Path));
    }

    [Fact]
    public async Task MalformedRecordingFailsWithoutChangingOrLeavingFilesBesideEvidence()
    {
        if (!TryGetTools(out _))
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var recordingPath = Path.Combine(directory.Path, "malformed.mp4");
        var contents = new byte[] { 1, 2, 3, 4, 5 };
        await File.WriteAllBytesAsync(recordingPath, contents);
        var service = new FfmpegFrameExtractionService();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CollectFramesAsync(service.ExtractFramesAsync(
                CreateEvidence(recordingPath),
                TimeSpan.FromMilliseconds(250))));

        Assert.Equal(contents, await File.ReadAllBytesAsync(recordingPath));
        Assert.Equal([recordingPath], Directory.GetFiles(directory.Path));
    }

    [Fact]
    public async Task CancellationStopsExtractionAndKeepsEvidenceIntact()
    {
        if (!TryGetTools(out var ffmpegPath))
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var recordingPath = Path.Combine(directory.Path, "cancellation.mp4");
        await CreateSyntheticRecordingAsync(ffmpegPath, recordingPath, TimeSpan.FromSeconds(5));
        var originalHash = await HashFileAsync(recordingPath);
        using var cancellation = new CancellationTokenSource();
        var service = new FfmpegFrameExtractionService();
        await using var frames = service.ExtractFramesAsync(
                CreateEvidence(recordingPath),
                TimeSpan.FromMilliseconds(10),
                cancellation.Token)
            .GetAsyncEnumerator();

        Assert.True(await frames.MoveNextAsync());
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await frames.MoveNextAsync());
        Assert.Equal(originalHash, await HashFileAsync(recordingPath));
        Assert.Equal([recordingPath], Directory.GetFiles(directory.Path));
    }

    private static async Task CreateSyntheticRecordingAsync(
        string ffmpegPath,
        string recordingPath,
        TimeSpan duration,
        TimeSpan timestampStartOffset = default)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in new[]
                 {
                     "-hide_banner",
                     "-loglevel",
                     "error",
                     "-f",
                     "lavfi",
                     "-i",
                     "testsrc=size=320x180:rate=10",
                     "-t",
                     duration.TotalSeconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                     "-c:v",
                     "mpeg4",
                     "-q:v",
                     "3",
                     "-pix_fmt",
                     "yuv420p",
                     "-y",
                     "-output_ts_offset",
                     timestampStartOffset.TotalSeconds.ToString(
                         "R",
                         System.Globalization.CultureInfo.InvariantCulture),
                     recordingPath
                 })
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        Assert.True(process.Start());
        var diagnosticTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            throw;
        }

        var diagnostic = await diagnosticTask;
        Assert.True(process.ExitCode == 0, $"Synthetic MP4 creation failed: {diagnostic}");
    }

    private static async Task<List<GameplayFrame>> CollectFramesAsync(
        IAsyncEnumerable<GameplayFrame> source,
        CancellationToken cancellationToken = default)
    {
        var frames = new List<GameplayFrame>();
        await foreach (var frame in source.WithCancellation(cancellationToken))
        {
            frames.Add(frame);
        }

        return frames;
    }

    private static async Task<byte[]> HashFileAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await SHA256.HashDataAsync(stream);
    }

    private bool TryGetTools(out string ffmpegPath)
    {
        var service = new FfmpegFrameExtractionService();
        if (!service.IsAvailable)
        {
            _output.WriteLine($"Integration case not executed: {service.UnavailableReason}");
            ffmpegPath = string.Empty;
            return false;
        }

        ffmpegPath = FindExecutable("ffmpeg") ??
                     throw new InvalidOperationException("FFmpeg disappeared from PATH during the test.");
        return true;
    }

    private static string? FindExecutable(string name)
    {
        var executableName = OperatingSystem.IsWindows() ? $"{name}.exe" : name;
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim().Trim('"'), executableName);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static EvidenceRecord CreateEvidence(string path)
    {
        var capturedAtUtc = DateTimeOffset.UtcNow;
        return new EvidenceRecord(
            Guid.NewGuid(),
            Path.GetFileName(path),
            path,
            "Synthetic test recording",
            capturedAtUtc,
            capturedAtUtc,
            null);
    }

    private static string ExecutableName(string name) =>
        OperatingSystem.IsWindows() ? $"{name}.exe" : name;

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("cheaterwatch-ffmpeg-test-").FullName;

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
