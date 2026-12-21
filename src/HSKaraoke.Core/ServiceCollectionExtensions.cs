using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Media;
using HSKaraoke.Core.Popularity;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Search;
using HSKaraoke.Core.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
        services.AddScoped<SongCatalog>();
        services.AddScoped<QueueService>();
        services.AddSingleton<QueueGate>();
        services.AddScoped<ImportService>();
        services.AddSingleton<ImportGate>();
        services.AddScoped<LibraryEditor>();
        services.AddScoped<PopularityService>();
        services.AddScoped<MediaProcessor>();
        services.TryAddSingleton<IMediaQueueSignal, NullMediaQueueSignal>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IKaraokeEvents, NullKaraokeEvents>();
        return services;
    }
}
