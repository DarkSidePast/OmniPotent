using System.ComponentModel;
using System.Diagnostics;
using CheaterWatch.Application;
using CheaterWatch.Application.Models;
using CheaterWatch.App.ViewModels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CheaterWatch.App;

public sealed class GameProcessMonitor(
    GameSessionTracker sessionTracker,
    IRecordingCoordinator recordingCoordinator,
    GameMonitoringOptions options,
    IEnumerable<IGameProcessClassifier> classifiers,
    GameMonitorStatus status,
    ILogger<GameProcessMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private readonly string _localApplicationDataPath =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await sessionTracker.RecoverInterruptedSessionsAsync(DateTimeOffset.UtcNow, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReconcileCurrentProcessesAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Game process monitoring failed during a scan");
                    await status.SetErrorAsync();
                }

                await Task.Delay(PollInterval, stoppingToken);
            }
        }
        finally
        {
            try
            {
                await sessionTracker.ReconcileAsync([], DateTimeOffset.UtcNow, CancellationToken.None);
            }
            finally
            {
                await recordingCoordinator.StopAsync(CancellationToken.None);
            }
        }
    }

    private async Task ReconcileCurrentProcessesAsync(CancellationToken cancellationToken)
    {
        var processes = FindSupportedProcesses();
        await sessionTracker.ReconcileAsync(processes, DateTimeOffset.UtcNow, cancellationToken);
        await recordingCoordinator.ReconcileAsync(
            processes,
            sessionTracker.ActiveSessions,
            cancellationToken);
        await status.UpdateAsync(
            options.RobloxEnabled,
            processes.Count(process => process.Game == SupportedGame.Roblox),
            options.RainbowSixSiegeEnabled,
            processes.Count(process => process.Game == SupportedGame.RainbowSixSiege));
    }

    private IReadOnlyList<GameProcessInfo> FindSupportedProcesses()
    {
        var matches = new List<GameProcessInfo>();
        foreach (var classifier in classifiers)
        {
            if (options.IsEnabled(classifier.Game))
            {
                foreach (var processName in classifier.ProcessNames)
                {
                    AddMatchingProcesses(classifier, processName, matches);
                }
            }
        }

        return matches;
    }

    private void AddMatchingProcesses(
        IGameProcessClassifier classifier,
        string processName,
        ICollection<GameProcessInfo> matches)
    {
        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                try
                {
                    var executablePath = process.MainModule?.FileName;
                    if (string.IsNullOrEmpty(executablePath))
                    {
                        continue;
                    }

                    var version = FileVersionInfo.GetVersionInfo(executablePath);
                    if (classifier.IsMatch(
                            executablePath,
                            version.CompanyName,
                            version.ProductName,
                            _localApplicationDataPath))
                    {
                        matches.Add(new GameProcessInfo(
                            classifier.Game,
                            process.Id,
                            new DateTimeOffset(process.StartTime).ToUniversalTime())
                        {
                            MainWindowHandle = process.MainWindowHandle
                        });
                    }
                }
                catch (Win32Exception exception)
                {
                    logger.LogDebug(exception, "Unable to inspect process {ProcessId}", process.Id);
                }
                catch (InvalidOperationException exception)
                {
                    logger.LogDebug(exception, "Process {ProcessId} exited during detection", process.Id);
                }
                catch (UnauthorizedAccessException exception)
                {
                    logger.LogDebug(exception, "Access denied while inspecting process {ProcessId}", process.Id);
                }
            }
        }
    }
}
