using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using HSKaraoke.Core;
using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Queue;
using HSKaraoke.Server.Api;
using HSKaraoke.Server.Live;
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
builder.Services.AddKaraokeCore(paths);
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
