namespace CheaterWatch.Core.Abstractions;

public interface IGameCaptureProvider
{
    Task<IGameCaptureSession> StartAsync(
        IntPtr windowHandle,
        string outputPath,
        CancellationToken cancellationToken = default);
}

public interface IGameCaptureSession : IAsyncDisposable
{
    Task StopAsync(CancellationToken cancellationToken = default);
}
