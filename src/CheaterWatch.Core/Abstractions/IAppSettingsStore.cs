namespace CheaterWatch.Core.Abstractions;

public interface IAppSettingsStore
{
    Task<bool> GetBooleanAsync(
        string key,
        bool defaultValue,
        CancellationToken cancellationToken = default);

    Task SetBooleanAsync(
        string key,
        bool value,
        CancellationToken cancellationToken = default);
}
