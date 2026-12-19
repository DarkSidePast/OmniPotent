namespace CheaterWatch.Application;

public sealed class GameplayAnalysisOptions
{
    public bool Enabled { get; set; }
    public TimeSpan FrameSampleInterval { get; set; } = TimeSpan.FromMilliseconds(250);
    public string SelectedProviderId { get; set; } = GameplayAnalysisProviderIds.PixelDiffV1;
}
