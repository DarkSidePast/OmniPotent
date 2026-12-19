namespace CheaterWatch.Application.Models;

public enum SupportedGame
{
    Roblox,
    RainbowSixSiege
}

public sealed record GameProcessInfo(
    SupportedGame Game,
    int ProcessId,
    DateTimeOffset StartedAtUtc)
{
    public IntPtr MainWindowHandle { get; init; }
}
