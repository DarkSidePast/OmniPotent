using CheaterWatch.Application.Models;

namespace CheaterWatch.Application;

public interface IGameProcessClassifier
{
    SupportedGame Game { get; }

    IReadOnlyList<string> ProcessNames { get; }

    bool IsMatch(
        string executablePath,
        string? companyName,
        string? productName,
        string localApplicationDataPath);
}
