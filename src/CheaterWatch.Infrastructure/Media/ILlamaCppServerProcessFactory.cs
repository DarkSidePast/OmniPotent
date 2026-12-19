namespace CheaterWatch.Infrastructure.Media;

public interface ILlamaCppServerProcessFactory
{
    ILlamaCppServerProcess Start(
        string executablePath,
        IReadOnlyList<string> arguments,
        Action<string> standardOutput,
        Action<string> standardError);
}

public interface ILlamaCppServerProcess : IAsyncDisposable
{
    int ProcessId { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken = default);
    bool TryCloseMainWindow();
    void KillEntireProcessTree();
}
