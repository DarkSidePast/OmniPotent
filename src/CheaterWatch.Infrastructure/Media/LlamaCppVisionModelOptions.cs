namespace CheaterWatch.Infrastructure.Media;

public sealed record LlamaCppVisionModelOptions
{
    public Uri Endpoint { get; set; } = new("http://127.0.0.1:9330");
    public string? ModelName { get; set; }
    public int MaximumFramesPerRequest { get; set; } = 2;
    public int MaximumImageBytes { get; set; } = 8 * 1024 * 1024;
    public int MaximumTotalImageBytes { get; set; } = 16 * 1024 * 1024;
    public int MaximumResponseBytes { get; set; } = 1024 * 1024;
    public int MaximumRequestRetries { get; set; } = 1;
    public int MaximumOutputTokens { get; set; } = 256;
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(10);
}
