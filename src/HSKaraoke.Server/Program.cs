using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using HSKaraoke.Core;
using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Media;
using HSKaraoke.Core.Popularity;
using HSKaraoke.Core.Queue;
using HSKaraoke.Server.Api;
using HSKaraoke.Server.Live;
using HSKaraoke.Server.Media;
using HSKaraoke.Server.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;
using Serilog;

// Services start in System32 (Windows) or / (systemd); content files live next to the executable.
var runningAsService = WindowsServiceHelpers.IsWindowsService() || SystemdHelpers.IsSystemdService();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = runningAsService ? AppContext.BaseDirectory : null,
});

// ---- Hosting: Windows Service / systemd when installed as one; no-ops under `dotnet run` ----
builder.Services.AddWindowsService(o => o.ServiceName = "HSKaraoke");
builder.Services.AddSystemd();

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
builder.Services.AddSingleton<EventBroadcaster>();
builder.Services.AddSingleton<IKaraokeEvents>(sp => sp.GetRequiredService<EventBroadcaster>());
builder.Services.AddSingleton<MediaPipeline>();
builder.Services.AddSingleton<IMediaQueueSignal>(sp => sp.GetRequiredService<MediaPipeline>());
builder.Services.AddKaraokeCore(paths);

// External tools (yt-dlp, deno, ffmpeg): {app}/tools by default, PATH as a fallback.
var toolOptions = builder.Configuration.GetSection(MediaToolOptions.Section).Get<MediaToolOptions>() ?? new MediaToolOptions();
builder.Services.AddSingleton(toolOptions);
builder.Services.AddSingleton(MediaToolPaths.Resolve(toolOptions, builder.Environment.ContentRootPath));
builder.Services.AddSingleton<ExternalMediaTools>();
builder.Services.AddSingleton<IMediaTools>(sp => sp.GetRequiredService<ExternalMediaTools>());
builder.Services.AddSingleton<IYoutubeLister>(sp => sp.GetRequiredService<ExternalMediaTools>());
builder.Services.AddSingleton<IYoutubeSearch>(sp => sp.GetRequiredService<ExternalMediaTools>());
builder.Services.AddGuestYoutube();
builder.Services.AddSingleton<ImportWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ImportWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MediaPipeline>());

// Popularity: YouTube view counts (Data API when a key is set, else yt-dlp) every few hours.
builder.Services.AddSingleton<IVideoStatsProvider>(sp => new VideoStatsProvider(
    new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, sp.GetRequiredService<MediaToolPaths>()));
builder.Services.AddSingleton<PopularityWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PopularityWorker>());
builder.Services.AddKaraokeAuth();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

// Cookie keys survive restarts (admins stay logged in); encrypted with DPAPI on Windows.
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("HSKaraoke")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(paths.DataDir, "keys")));
if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);

var app = builder.Build();

// ---- Database: migrate + WAL on every start ------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<KaraokeDbContext>();
    await DatabaseInitializer.InitializeAsync(db);
    ServerLog.Started(app.Logger, AppVersion.Value, paths.DataDir);
}

app.UseSerilogRequestLogging();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (http, next) =>
{
    var h = http.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' https://i.ytimg.com data:; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";
    await next(http);
});
// "/admin" → "/admin/" so the page's relative links resolve (routing would also match "/admin/", so not an endpoint).
app.Use((http, next) =>
{
    if (http.Request.Path.Value == "/admin")
    {
        http.Response.Redirect("/admin/");
        return Task.CompletedTask;
    }
    return next(http);
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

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

app.MapAdminAuth();
app.MapKaraokeApi();
app.MapSettingsApi();
app.MapAdminApi();
app.MapPopularityApi();
app.MapYoutubeApi();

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
