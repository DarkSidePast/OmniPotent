using CheaterWatch.Application.Models;

namespace CheaterWatch.Application;

public sealed class RecordingOptions
{
    public bool RobloxEnabled { get; set; } = true;
    public bool RainbowSixSiegeEnabled { get; set; } = true;
    public bool AutoAnalyzeCompletedRecordings { get; set; }

    public bool IsEnabled(SupportedGame game) => game switch
    {
        SupportedGame.Roblox => RobloxEnabled,
        SupportedGame.RainbowSixSiege => RainbowSixSiegeEnabled,
        _ => false
    };
}
