using CheaterWatch.Core.Abstractions;

namespace CheaterWatch.Infrastructure.Persistence;

public sealed class SqliteAppSettingsStore(SqliteDatabase database) : IAppSettingsStore, IAppSettingsValueStore
{
    public async Task<bool> GetBooleanAsync(
        string key,
        bool defaultValue,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var storedValue = await GetValueAsync(key, cancellationToken).ConfigureAwait(false);
        if (storedValue is null)
        {
            return defaultValue;
        }

        if (bool.TryParse(storedValue, out var result))
        {
            return result;
        }

        throw new InvalidDataException($"The stored value for setting '{key}' is not a valid boolean.");
    }

    public async Task SetBooleanAsync(
        string key,
        bool value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await SetValueAsync(key, value.ToString(), cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM AppSettings WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    public async Task SetValueAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        await SetValuesAsync(new Dictionary<string, string> { [key] = value }, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetValuesAsync(
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null))
        {
            throw new ArgumentException("Setting keys and values must be valid.", nameof(values));
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var (key, value) in values)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            command.CommandText =
                """
                INSERT INTO AppSettings (Key, Value)
                VALUES ($key, $value)
                ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value;
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
