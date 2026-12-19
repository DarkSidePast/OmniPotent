namespace CheaterWatch.Infrastructure.Media;

public sealed record LlamaCppEngineSettings
{
    public string ExecutablePath { get; init; } = string.Empty;
    public string MainModelPath { get; init; } = string.Empty;
    public string ProjectorPath { get; init; } = string.Empty;
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 9330;
    public int ContextSize { get; init; } = 4096;
    public int GpuLayerCount { get; init; } = -1;
    public int StartupTimeoutSeconds { get; init; } = 120;
    public int VisionRequestTimeoutSeconds { get; init; } = 600;
}

public enum LlamaCppEngineState
{
    Stopped,
    Starting,
    Ready,
    Stopping,
    Failed
}

public sealed record LlamaCppEngineStatus(
    LlamaCppEngineState State,
    string Message,
    string? ModelId,
    bool OwnsProcess)
{
    public bool IsReady => State == LlamaCppEngineState.Ready;
}
