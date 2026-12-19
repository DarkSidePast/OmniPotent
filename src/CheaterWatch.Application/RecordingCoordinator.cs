using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Application;

public sealed class RecordingCoordinator(
    IGameCaptureProvider captureProvider,
    IEvidenceRepository evidenceRepository,
    RecordingOptions options,
    string recordingsDirectory,
    IGameplayAnalysisService? gameplayAnalysisService = null) : IRecordingCoordinator
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<SupportedGame, ActiveRecording> _recordings = [];
    private readonly HashSet<Guid> _suppressedSessions = [];

    public event Action<RecordingSnapshot>? StateChanged;

    public async Task ReconcileAsync(
        IReadOnlyCollection<GameProcessInfo> processes,
        IReadOnlyDictionary<SupportedGame, SessionRecord> activeSessions,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var activeSessionIds = activeSessions.Values.Select(session => session.Id).ToHashSet();
            _suppressedSessions.RemoveWhere(sessionId => !activeSessionIds.Contains(sessionId));

            await FinalizeInactiveRecordingsAsync(activeSessions, cancellationToken).ConfigureAwait(false);
            await StartEligibleRecordingsAsync(processes, activeSessions, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var (game, recording) in _recordings.ToArray())
            {
                _suppressedSessions.Add(recording.Session.Id);
                await FinalizeAsync(recording, cancellationToken).ConfigureAwait(false);
                _recordings.Remove(game);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FinalizeInactiveRecordingsAsync(
        IReadOnlyDictionary<SupportedGame, SessionRecord> activeSessions,
        CancellationToken cancellationToken)
    {
        foreach (var (game, recording) in _recordings.ToArray())
        {
            var sessionIsActive = activeSessions.TryGetValue(game, out var session) &&
                session.Id == recording.Session.Id;
            if (!sessionIsActive || !options.IsEnabled(game))
            {
                await FinalizeAsync(recording, cancellationToken).ConfigureAwait(false);
                _recordings.Remove(game);
                if (!sessionIsActive)
                {
                    _suppressedSessions.Remove(recording.Session.Id);
                }
            }
        }
    }

    private async Task StartEligibleRecordingsAsync(
        IReadOnlyCollection<GameProcessInfo> processes,
        IReadOnlyDictionary<SupportedGame, SessionRecord> activeSessions,
        CancellationToken cancellationToken)
    {
        foreach (var (game, session) in activeSessions)
        {
            if (!options.IsEnabled(game) ||
                _recordings.ContainsKey(game) ||
                _suppressedSessions.Contains(session.Id))
            {
                continue;
            }

            var process = processes.FirstOrDefault(candidate =>
                candidate.Game == game && candidate.MainWindowHandle != IntPtr.Zero);
            if (process is null)
            {
                continue;
            }

            await StartAsync(session, process.MainWindowHandle, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StartAsync(
        SessionRecord session,
        IntPtr windowHandle,
        CancellationToken cancellationToken)
    {
        var game = GetSupportedGame(session);
        var recordingId = Guid.NewGuid();
        var temporaryPath = Path.Combine(recordingsDirectory, $"{recordingId:N}.partial.mp4");
        var finalPath = Path.Combine(recordingsDirectory, $"{recordingId:N}.mp4");
        Publish(new RecordingSnapshot(game, session.Id, RecordingState.Starting, null, null, null));

        try
        {
            Directory.CreateDirectory(recordingsDirectory);
            var capture = await captureProvider.StartAsync(windowHandle, temporaryPath, cancellationToken)
                .ConfigureAwait(false);
            var startedAtUtc = DateTimeOffset.UtcNow;
            var recording = new ActiveRecording(session, capture, temporaryPath, finalPath, startedAtUtc);
            _recordings.Add(game, recording);
            Publish(new RecordingSnapshot(game, session.Id, RecordingState.Recording, startedAtUtc, finalPath, null));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDelete(temporaryPath);
            throw;
        }
        catch (Exception exception)
        {
            _suppressedSessions.Add(session.Id);
            TryDelete(temporaryPath);
            Publish(new RecordingSnapshot(game, session.Id, RecordingState.Failed, null, null, exception.Message));
        }
    }

    private async Task FinalizeAsync(ActiveRecording recording, CancellationToken cancellationToken)
    {
        var game = GetSupportedGame(recording.Session);
        Publish(new RecordingSnapshot(game, recording.Session.Id, RecordingState.Finalizing, recording.StartedAtUtc, recording.FinalPath, null));
        try
        {
            await StopAndDisposeCaptureAsync(recording.Capture, cancellationToken).ConfigureAwait(false);

            var fileInfo = new FileInfo(recording.TemporaryPath);
            if (!fileInfo.Exists || fileInfo.Length == 0)
            {
                throw new InvalidDataException("Capture finalized without producing a non-empty video file.");
            }

            await ValidateMp4Async(recording.TemporaryPath, cancellationToken).ConfigureAwait(false);
            var hash = await CalculateSha256Async(recording.TemporaryPath, cancellationToken).ConfigureAwait(false);
            File.Move(recording.TemporaryPath, recording.FinalPath);
            fileInfo = new FileInfo(recording.FinalPath);
            var finalizedAtUtc = DateTimeOffset.UtcNow;
            var evidence = new EvidenceRecord(
                Guid.NewGuid(),
                fileInfo.Name,
                fileInfo.FullName,
                EvidenceSources.AutomaticGameWindowRecording,
                recording.StartedAtUtc,
                finalizedAtUtc,
                $"{recording.Session.Game} session recording")
            {
                SessionId = recording.Session.Id,
                Sha256 = hash,
                FileSizeBytes = fileInfo.Length,
                DurationSeconds = Math.Max(0, (finalizedAtUtc - recording.StartedAtUtc).TotalSeconds)
            };
            await evidenceRepository.AddAsync(evidence, cancellationToken).ConfigureAwait(false);
            var analysisMessage = await AnalyzeCompletedRecordingAsync(evidence, cancellationToken)
                .ConfigureAwait(false);
            Publish(new RecordingSnapshot(
                game,
                recording.Session.Id,
                RecordingState.Stopped,
                recording.StartedAtUtc,
                recording.FinalPath,
                analysisMessage));
        }

        catch (Exception exception)
        {
            _suppressedSessions.Add(recording.Session.Id);
            TryDelete(recording.TemporaryPath);
            TryDelete(recording.FinalPath);
            Publish(new RecordingSnapshot(game, recording.Session.Id, RecordingState.Failed, recording.StartedAtUtc, null, exception.Message));
        }
    }

    private async Task<string?> AnalyzeCompletedRecordingAsync(
        EvidenceRecord evidence,
        CancellationToken cancellationToken)
    {
        if (!options.AutoAnalyzeCompletedRecordings)
        {
            return null;
        }

        if (gameplayAnalysisService is null)
        {
            return "Auto-analysis unavailable; the recording was saved.";
        }

        try
        {
            var result = await gameplayAnalysisService.AnalyzeEvidenceAsync(evidence, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return result.Status == GameplayAnalysisStatus.Completed
                ? null
                : $"Recording saved; auto-analysis did not run: {result.Message}";
        }
        catch (Exception exception)
        {
            return $"Recording saved; auto-analysis failed: {exception.Message}";
        }
    }

    private static async Task<string> CalculateSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static SupportedGame GetSupportedGame(SessionRecord session) =>
        session.Game == "Roblox" ? SupportedGame.Roblox : SupportedGame.RainbowSixSiege;

    private static async Task StopAndDisposeCaptureAsync(
        IGameCaptureSession capture,
        CancellationToken cancellationToken)
    {
        try
        {
            await capture.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await capture.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task ValidateMp4Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        var header = new byte[16];
        var hasFileType = false;
        var hasMovie = false;
        var hasMediaData = false;

        while (stream.Position < stream.Length)
        {
            var boxStart = stream.Position;
            if (stream.Length - boxStart < 8)
            {
                throw new InvalidDataException("The finalized MP4 has a truncated box header.");
            }

            await stream.ReadExactlyAsync(header.AsMemory(0, 8), cancellationToken).ConfigureAwait(false);
            var boxSize = BinaryPrimitives.ReadUInt32BigEndian(header);
            var boxType = Encoding.ASCII.GetString(header, 4, 4);
            var headerSize = 8L;
            long parsedSize = boxSize;
            if (boxSize == 1)
            {
                await stream.ReadExactlyAsync(header.AsMemory(8, 8), cancellationToken).ConfigureAwait(false);
                parsedSize = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8, 8));
                headerSize = 16;
            }
            else if (boxSize == 0)
            {
                parsedSize = stream.Length - boxStart;
            }

            if (parsedSize < headerSize || parsedSize > stream.Length - boxStart)
            {
                throw new InvalidDataException("The finalized MP4 contains an invalid box size.");
            }

            hasFileType |= boxType == "ftyp";
            hasMovie |= boxType == "moov";
            hasMediaData |= boxType == "mdat";
            stream.Position = boxStart + parsedSize;
        }

        if (!hasFileType || !hasMovie || !hasMediaData)
        {
            throw new InvalidDataException("The finalized file is missing required MP4 video structures.");
        }
    }

    private void Publish(RecordingSnapshot snapshot) => StateChanged?.Invoke(snapshot);

    private static void TryDelete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private sealed record ActiveRecording(
        SessionRecord Session,
        IGameCaptureSession Capture,
        string TemporaryPath,
        string FinalPath,
        DateTimeOffset StartedAtUtc);
}
