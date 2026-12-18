using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace HSKaraoke.Core.Data;

/// <summary>Used only by `dotnet ef` to create migrations; never at runtime.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<KaraokeDbContext>
{
    public KaraokeDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<KaraokeDbContext>()
            .UseSqlite(DatabaseInitializer.ConnectionString("design-time.db"))
            .Options);
}
