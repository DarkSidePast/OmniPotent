using CheaterWatch.Application.Models;

namespace CheaterWatch.Application;

public sealed class GameMonitoringOptions
{
    private int _robloxEnabled;
    private int _rainbowSixSiegeEnabled;

    public bool RobloxEnabled
    {
        get => Volatile.Read(ref _robloxEnabled) != 0;
        set => Volatile.Write(ref _robloxEnabled, value ? 1 : 0);
    }

    public bool RainbowSixSiegeEnabled
    {
        get => Volatile.Read(ref _rainbowSixSiegeEnabled) != 0;
        set => Volatile.Write(ref _rainbowSixSiegeEnabled, value ? 1 : 0);
    }

    public bool IsEnabled(SupportedGame game) => game switch
    {
        SupportedGame.Roblox => RobloxEnabled,
        SupportedGame.RainbowSixSiege => RainbowSixSiegeEnabled,
        _ => false
    };
}
