namespace CheaterWatch.Tests;

internal sealed class TemporaryTestDatabase : IDisposable
{
    private readonly string _directory;

    public TemporaryTestDatabase()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"cheaterwatch-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        DatabasePath = Path.Combine(_directory, "test.db");
    }

    public string DatabasePath { get; }

    public string GetPath(string fileName) => Path.Combine(_directory, fileName);

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }
}
