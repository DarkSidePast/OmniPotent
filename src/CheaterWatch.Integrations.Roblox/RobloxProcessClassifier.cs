using System.IO;
using CheaterWatch.Application;
using CheaterWatch.Application.Models;

namespace CheaterWatch.Integrations.Roblox;

public sealed class RobloxProcessClassifier : IGameProcessClassifier
{
    private static readonly IReadOnlyList<string> SupportedProcessNames =
        Array.AsReadOnly(new[] { "RobloxPlayerBeta" });

    public SupportedGame Game => SupportedGame.Roblox;

    public IReadOnlyList<string> ProcessNames => SupportedProcessNames;

    public bool IsMatch(
        string executablePath,
        string? companyName,
        string? productName,
        string localApplicationDataPath) =>
        IsPlayer(executablePath, companyName, productName, localApplicationDataPath);

    public static bool IsPlayer(
        string executablePath,
        string? companyName,
        string? productName,
        string localApplicationDataPath)
    {
        if (!string.Equals(Path.GetFileName(executablePath), "RobloxPlayerBeta.exe", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(companyName?.Trim(), "Roblox Corporation", StringComparison.OrdinalIgnoreCase) ||
            productName?.Contains("Roblox", StringComparison.OrdinalIgnoreCase) != true)
        {
            return false;
        }

        var versionsPath = Path.GetFullPath(Path.Combine(localApplicationDataPath, "Roblox", "Versions"));
        var fullExecutablePath = Path.GetFullPath(executablePath);
        var relativePath = Path.GetRelativePath(versionsPath, fullExecutablePath);
        if (Path.IsPathRooted(relativePath) ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            string.Equals(relativePath, "..", StringComparison.Ordinal))
        {
            return false;
        }

        var versionDirectory = Path.GetDirectoryName(relativePath);
        return versionDirectory is not null &&
            versionDirectory.StartsWith("version-", StringComparison.OrdinalIgnoreCase) &&
            !versionDirectory.Contains(Path.DirectorySeparatorChar) &&
            !versionDirectory.Contains(Path.AltDirectorySeparatorChar);
    }
}
