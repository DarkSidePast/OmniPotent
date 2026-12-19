namespace CheaterWatch.Application;

public static class GameplayAnalysisProviderIds
{
    public const string SmolVlm2 = "llama.cpp-local-vision";
    public const string SmolVlm2Model = "SmolVLM2-2.2B-Instruct-Q4_K_M.gguf";
    public const string PixelDiffV1 = "local-visual-analysis";
}

public sealed record GameplayAnalysisProviderDescriptor(
    string ProviderId,
    string ModelId,
    string DisplayName,
    bool IsAi,
    bool IsAvailable,
    string? UnavailableReason);

public interface IGameplayAnalysisProviderDisplayInfo
{
    string DisplayName { get; }
    bool IsAi { get; }
}

public interface IGameplayAnalysisProviderSelector
{
    event EventHandler? SelectionChanged;

    string SelectedProviderId { get; }

    IReadOnlyList<GameplayAnalysisProviderDescriptor> GetProviders();

    void SelectProvider(string providerId);
}
