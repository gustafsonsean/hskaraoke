using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Data;

public static class DatabaseInitializer
{
    /// <summary>Connection string for a SQLite file with the settings the app relies on.</summary>
    public static string ConnectionString(string databasePath) => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        ForeignKeys = true,
        Pooling = true,
        DefaultTimeout = 30,   // seconds; also how long a writer waits on a locked database
    }.ToString();

    /// <summary>
    /// Applies pending migrations and switches the database to WAL, so phones can read
    /// while imports and the player write. Safe to call on every start.
    /// </summary>
    public static async Task InitializeAsync(KaraokeDbContext db, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(db.Database.GetDbConnection().DataSource);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL;", ct);
    }
}
