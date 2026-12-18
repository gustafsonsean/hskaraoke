using HSKaraoke.Core.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Tests;

/// <summary>A fresh, fully migrated SQLite file per test, deleted afterwards.</summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public string Directory { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hsk-tests", Guid.NewGuid().ToString("N"));
    public string DbPath => System.IO.Path.Combine(Directory, "db", "karaoke.db");

    public static async Task<TestDatabase> CreateAsync()
    {
        var t = new TestDatabase();
        await using var db = t.NewContext();
        await DatabaseInitializer.InitializeAsync(db, TestContext.Current.CancellationToken);
        return t;
    }

    public KaraokeDbContext NewContext() =>
        new(new DbContextOptionsBuilder<KaraokeDbContext>()
            .UseSqlite(DatabaseInitializer.ConnectionString(DbPath))
            .Options);

    public async ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        await Task.Yield();
        try { System.IO.Directory.Delete(Directory, recursive: true); }
        catch (IOException) { /* best effort on Windows if a handle lingers */ }
    }
}
