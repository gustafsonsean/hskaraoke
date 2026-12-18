using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Search;
using HSKaraoke.Core.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HSKaraoke.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers the database, search index and settings store for an installation.</summary>
    public static IServiceCollection AddKaraokeCore(this IServiceCollection services, KaraokePaths paths)
    {
        services.AddSingleton(paths);
        services.AddDbContext<KaraokeDbContext>(o => o.UseSqlite(DatabaseInitializer.ConnectionString(paths.Database)));
        services.AddScoped<SearchIndex>();
        services.AddScoped<SettingsStore>();
        return services;
    }
}
