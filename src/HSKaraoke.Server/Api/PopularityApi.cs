using HSKaraoke.Core.Popularity;
using HSKaraoke.Core.Settings;
using HSKaraoke.Server.Media;
using HSKaraoke.Server.Security;

namespace HSKaraoke.Server.Api;

/// <summary>The public HOT chart and the admin's view of the snapshot schedule.</summary>
internal static class PopularityApi
{
    public static void MapPopularityApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/hot", (int? limit, PopularityService popularity, CancellationToken ct) =>
            popularity.ChartAsync(limit ?? 50, ct));

        var admin = app.MapGroup("/api/admin/popularity").RequireAuthorization(AdminAuth.AdminPolicy);

        admin.MapGet("", async (PopularityService popularity, PopularityWorker worker, SettingsStore settings, CancellationToken ct) => new
        {
            lastRun = await popularity.LastRunAsync(ct),
            nextRunAt = worker.NextRunAt,
            running = worker.Running,
            lastError = worker.LastError,
            apiKeyConfigured = !string.IsNullOrWhiteSpace(await settings.GetAsync<string?>(SettingKeys.YoutubeApiKey, null, ct)),
            weights = await popularity.WeightsAsync(ct),
        });

        admin.MapPost("/run", (PopularityWorker worker) =>
        {
            worker.RunNow();
            return Results.Accepted();
        });
    }
}
