using CheaterWatch.Application;
using CheaterWatch.Application.Models;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;
using CheaterWatch.Integrations.Roblox;
using CheaterWatch.Integrations.Siege;

namespace CheaterWatch.Tests;

public sealed class GameDetectionTests
{
    [Fact]
    public void RobloxClassifierRequiresPlayerIdentityAndInstalledVersionPath()
    {
        var localAppData = Path.Combine(Path.GetTempPath(), "CheaterWatch", "LocalAppData");
        var playerPath = Path.Combine(
            localAppData,
            "Roblox",
            "Versions",
            "version-0123456789abcdef",
            "RobloxPlayerBeta.exe");

        Assert.True(RobloxProcessClassifier.IsPlayer(
            playerPath,
            "Roblox Corporation",
            "Roblox Player",
            localAppData));
        Assert.False(RobloxProcessClassifier.IsPlayer(
            playerPath.Replace("RobloxPlayerBeta.exe", "RobloxStudioBeta.exe", StringComparison.Ordinal),
            "Roblox Corporation",
            "Roblox Studio",
            localAppData));
        Assert.False(RobloxProcessClassifier.IsPlayer(
            Path.Combine(localAppData, "Downloads", "RobloxPlayerBeta.exe"),
            "Roblox Corporation",
            "Roblox Player",
            localAppData));
        Assert.False(RobloxProcessClassifier.IsPlayer(
            playerPath,
            "Unknown Publisher",
            "Roblox Player",
            localAppData));
    }

    [Theory]
    [InlineData("RainbowSix.exe")]
    [InlineData("RainbowSix_Vulkan.exe")]
    public void SiegeClassifierRequiresKnownExecutableAndProductIdentity(string executableName)
    {
        Assert.True(SiegeProcessClassifier.IsGame(
            Path.Combine("D:\\Games\\Siege", executableName),
            "Ubisoft Entertainment",
            "Tom Clancy's Rainbow Six Siege"));
        Assert.False(SiegeProcessClassifier.IsGame(
            Path.Combine("D:\\Ubisoft\\Ubisoft Game Launcher", executableName),
            "Ubisoft Entertainment",
            "Ubisoft Connect"));
        Assert.False(SiegeProcessClassifier.IsGame(
            @"D:\Games\Siege\UbisoftConnect.exe",
            "Ubisoft Entertainment",
            "Tom Clancy's Rainbow Six Siege"));
    }

    [Fact]
    public void IntegrationClassifiersExposeTheirDetectionRulesThroughTheSharedContract()
    {
        IGameProcessClassifier roblox = new RobloxProcessClassifier();
        IGameProcessClassifier siege = new SiegeProcessClassifier();

        Assert.Equal(SupportedGame.Roblox, roblox.Game);
        Assert.Equal("RobloxPlayerBeta", Assert.Single(roblox.ProcessNames));
        Assert.True(roblox.IsMatch(
            @"C:\Users\player\AppData\Local\Roblox\Versions\version-0123456789abcdef\RobloxPlayerBeta.exe",
            "Roblox Corporation",
            "Roblox Player",
            @"C:\Users\player\AppData\Local"));
        Assert.Equal(SupportedGame.RainbowSixSiege, siege.Game);
        Assert.Equal(new[] { "RainbowSix", "RainbowSix_Vulkan" }, siege.ProcessNames);
        Assert.True(siege.IsMatch(
            @"D:\Games\Siege\RainbowSix.exe",
            "Ubisoft Entertainment",
            "Tom Clancy's Rainbow Six Siege",
            @"C:\Users\player\AppData\Local"));
    }

    [Fact]
    public async Task TrackerCreatesOneSessionForMultipleProcessesAndEndsItOnce()
    {
        var repository = new InMemorySessionRepository();
        var tracker = new GameSessionTracker(repository);
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        GameProcessInfo[] processes =
        [
            new(SupportedGame.Roblox, 100, startedAt),
            new(SupportedGame.Roblox, 101, startedAt.AddSeconds(5))
        ];

        await tracker.ReconcileAsync(processes, DateTimeOffset.UtcNow);
        await tracker.ReconcileAsync(processes, DateTimeOffset.UtcNow.AddSeconds(2));

        var session = Assert.Single(repository.Sessions);
        Assert.Equal(startedAt, session.StartedAtUtc);
        Assert.Equal("Windows process monitoring", session.DetectionSource);
        Assert.Null(session.EndedAtUtc);

        var endedAt = DateTimeOffset.UtcNow;
        await tracker.ReconcileAsync([], endedAt);

        Assert.Equal(endedAt, Assert.Single(repository.Sessions).EndedAtUtc);
        Assert.Empty(tracker.ActiveSessions);
    }

    [Fact]
    public async Task TrackerClosesSessionsLeftOpenByAnInterruptedApplication()
    {
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var session = new SessionRecord(
            Guid.NewGuid(),
            "Roblox",
            null,
            startedAt,
            null)
        {
            DetectionSource = "Windows process monitoring"
        };
        var repository = new InMemorySessionRepository();
        await repository.AddAsync(session);
        var recoveredAt = DateTimeOffset.UtcNow;

        await new GameSessionTracker(repository).RecoverInterruptedSessionsAsync(recoveredAt);

        Assert.Equal(recoveredAt, Assert.Single(repository.Sessions).EndedAtUtc);
    }

    [Fact]
    public async Task TrackerDoesNotKeepAnActiveSessionWhenPersistenceFails()
    {
        var repository = new InMemorySessionRepository { FailNextAdd = true };
        var tracker = new GameSessionTracker(repository);
        var processes = new[] { new GameProcessInfo(SupportedGame.Roblox, 100, DateTimeOffset.UtcNow) };

        await Assert.ThrowsAsync<IOException>(() =>
            tracker.ReconcileAsync(processes, DateTimeOffset.UtcNow));
        Assert.Empty(tracker.ActiveSessions);

        await tracker.ReconcileAsync(processes, DateTimeOffset.UtcNow);
        Assert.Single(tracker.ActiveSessions);
        Assert.Single(repository.Sessions);
    }

    private sealed class InMemorySessionRepository : ISessionRepository
    {
        public List<SessionRecord> Sessions { get; } = [];
        public bool FailNextAdd { get; set; }

        public Task<IReadOnlyList<SessionRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SessionRecord>>(Sessions.ToArray());

        public Task<IReadOnlyList<SessionRecord>> GetOpenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SessionRecord>>(
                Sessions.Where(session => session.EndedAtUtc is null).ToArray());

        public Task AddAsync(SessionRecord session, CancellationToken cancellationToken = default)
        {
            if (FailNextAdd)
            {
                FailNextAdd = false;
                throw new IOException("Simulated storage failure.");
            }

            Sessions.Add(session);
            return Task.CompletedTask;
        }

        public Task<bool> EndAsync(
            Guid sessionId,
            DateTimeOffset endedAtUtc,
            CancellationToken cancellationToken = default)
        {
            var index = Sessions.FindIndex(session => session.Id == sessionId);
            if (index < 0 || Sessions[index].EndedAtUtc is not null)
            {
                return Task.FromResult(false);
            }

            Sessions[index] = Sessions[index] with { EndedAtUtc = endedAtUtc };
            return Task.FromResult(true);
        }
    }
}
