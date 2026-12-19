using System.IO;
using CheaterWatch.Application;
using CheaterWatch.Application.Models;

namespace CheaterWatch.Integrations.Siege;

public sealed class SiegeProcessClassifier : IGameProcessClassifier
{
    private static readonly IReadOnlyList<string> SupportedProcessNames =
        Array.AsReadOnly(new[] { "RainbowSix", "RainbowSix_Vulkan" });
    private static readonly HashSet<string> ExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "RainbowSix.exe",
        "RainbowSix_Vulkan.exe"
    };

    public SupportedGame Game => SupportedGame.RainbowSixSiege;

    public IReadOnlyList<string> ProcessNames => SupportedProcessNames;

    public bool IsMatch(
        string executablePath,
        string? companyName,
        string? productName,
        string localApplicationDataPath) =>
        IsGame(executablePath, companyName, productName);

    public static bool IsGame(
        string executablePath,
        string? companyName,
        string? productName) =>
        ExecutableNames.Contains(Path.GetFileName(executablePath)) &&
        companyName?.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase) == true &&
        productName?.Contains("Rainbow Six Siege", StringComparison.OrdinalIgnoreCase) == true;
}
