using System.Globalization;
using System.Reflection;
using HSKaraoke.Core;
using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using Microsoft.EntityFrameworkCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// ---- Paths ---------------------------------------------------------------------------------
var options = builder.Configuration.GetSection(KaraokeOptions.Section).Get<KaraokeOptions>() ?? new KaraokeOptions();
var paths = KaraokePaths.From(options, builder.Environment.ContentRootPath);
paths.EnsureCreated();

// ---- Logging: console + daily rolling files in {DataDir}/logs, 14 days kept ----------------
builder.Services.AddSerilog((_, log) => log
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .WriteTo.File(Path.Combine(paths.Logs, "server-.log"), formatProvider: CultureInfo.InvariantCulture,
        rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"));

// ---- Services ------------------------------------------------------------------------------
builder.Services.AddKaraokeCore(paths);

var app = builder.Build();

// ---- Database: migrate + WAL on every start ------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<KaraokeDbContext>();
    await DatabaseInitializer.InitializeAsync(db);
    ServerLog.Started(app.Logger, AppVersion.Value, paths.DataDir);
}

app.UseSerilogRequestLogging();

// ---- Endpoints -----------------------------------------------------------------------------
app.MapGet("/health", async (KaraokeDbContext db, CancellationToken ct) =>
{
    var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
    var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
    return Results.Ok(new
    {
        status = pending.Count == 0 ? "ok" : "degraded",
        version = AppVersion.Value,
        database = new
        {
            schema = applied.LastOrDefault(),
            pendingMigrations = pending,
            songs = await db.Songs.CountAsync(ct),
        },
    });
});

await app.RunAsync();

internal static partial class ServerLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "HS Karaoke {Version} started; data directory {DataDir}")]
    public static partial void Started(Microsoft.Extensions.Logging.ILogger logger, string version, string dataDir);
}

internal static class AppVersion
{
    public static readonly string Value =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "unknown";
}

/// <summary>Exposed for WebApplicationFactory-based tests.</summary>
public partial class Program;
