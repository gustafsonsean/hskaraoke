using HSKaraoke.Core.Library;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Settings;
using HSKaraoke.Server.Live;
using HSKaraoke.Server.Security;

namespace HSKaraoke.Server.Api;

/// <summary>REST endpoints for phones and the player, plus the live event stream.</summary>
internal static class KaraokeApi
{
    public static void MapKaraokeApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        // ---- Who am I ------------------------------------------------------------------------
        api.MapGet("/me", async (HttpContext http, SettingsStore settings, CancellationToken ct) => new
        {
            isAdmin = AdminAuth.IsAdmin(http),
            isLocal = AdminAuth.IsLocal(http),
            adminConfigured = await AdminAuth.IsConfiguredAsync(settings, ct),
            canReserveNext = AdminAuth.IsAdmin(http) || await settings.GetAsync(SettingKeys.GuestsCanReserveNext, true, ct),
            canManageQueue = AdminAuth.IsAdmin(http) || await settings.GetAsync(SettingKeys.GuestsCanManageQueue, false, ct),
            canAddYoutube = AdminAuth.IsAdmin(http) || await settings.GetAsync(SettingKeys.GuestsCanAddYoutube, true, ct),
        });

        // ---- Library -------------------------------------------------------------------------
        api.MapGet("/songs", async (SongCatalog catalog, CancellationToken ct,
            string? q, string? genre, string? language, string? provider, int? artist, string? sort, int? limit) =>
        {
            var query = new SongQuery
            {
                Text = q,
                Genre = genre,
                Language = language,
                Provider = provider,
                ArtistId = artist,
                Sort = Enum.TryParse<SongSort>(sort, ignoreCase: true, out var s) ? s : SongSort.Default,
                Limit = limit ?? 250,
            };
            return await catalog.ListAsync(query, ct);
        });

        api.MapGet("/songs/{id:int}", async (int id, SongCatalog catalog, CancellationToken ct) =>
            await catalog.GetAsync(id, ct) is { } song ? Results.Ok(song) : Results.Problem("Song not found.", statusCode: 404));

        api.MapGet("/facets", (SongCatalog catalog, CancellationToken ct) => catalog.FacetsAsync(ct));

        api.MapGet("/artists/{id:int}", async (int id, SongCatalog catalog, CancellationToken ct) =>
            await catalog.GetArtistAsync(id, ct) is { } page ? Results.Ok(page) : Results.Problem("Artist not found.", statusCode: 404));

        // ---- Queue (guests and admin) ----------------------------------------------------------
        api.MapGet("/queue", (HttpContext http, QueueService queue, CancellationToken ct) =>
            queue.GetQueueAsync(AdminAuth.Caller(http), ct));

        api.MapPost("/queue", async (ReserveRequest req, HttpContext http, QueueService queue, CancellationToken ct) =>
            ToResult(await queue.ReserveAsync(AdminAuth.Caller(http), req.SongId, req.Nickname, req.Next, ct), created: true));

        // Remove, move and skip: the guest's own songs, or anything when the host lets guests manage the queue.
        api.MapDelete("/queue/{id:int}", async (int id, HttpContext http, QueueService queue, SettingsStore settings, CancellationToken ct) =>
            ToResult(await queue.RemoveAsync(await AdminAuth.QueueCallerAsync(http, settings, ct), id, ct), v => new { wasPlaying = v }));

        api.MapPost("/queue/{id:int}/move", async (int id, MoveRequest req, HttpContext http, QueueService queue, SettingsStore settings, CancellationToken ct) =>
            ToResult(await queue.MoveAsync(await AdminAuth.QueueCallerAsync(http, settings, ct), id, req.Position, ct), v => new { position = v }));

        api.MapPost("/queue/skip", async (HttpContext http, QueueService queue, SettingsStore settings, CancellationToken ct) =>
            ToResult(await queue.SkipAsync(await AdminAuth.QueueCallerAsync(http, settings, ct), ct), v => new { skipped = v }));

        // ---- Player (same PC, or admin) --------------------------------------------------------
        var player = api.MapGroup("/player");

        player.MapGet("/state", (HttpContext http, QueueService queue, CancellationToken ct) =>
            queue.GetPlayerStateAsync(AdminAuth.Caller(http), ct));

        player.MapPost("/next", async (QueueService queue, CancellationToken ct) =>
            await queue.StartNextAsync(ct) is { } item ? Results.Ok(item) : Results.NoContent())
            .RequireAuthorization(AdminAuth.PlayerPolicy);

        player.MapPost("/{id:int}/finish", async (int id, FinishRequest req, QueueService queue, CancellationToken ct) =>
            ToResult(await queue.FinishAsync(id, req.Completed, ct), v => new { recorded = v }))
            .RequireAuthorization(AdminAuth.PlayerPolicy);

        // ---- Live events -------------------------------------------------------------------------
        api.MapGet("/events", (EventBroadcaster events, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            return TypedResults.ServerSentEvents(events.StreamAsync(admin: false, http.RequestAborted));
        });
    }

    private static IResult ToResult<T>(QueueOutcome<T> outcome, Func<T?, object>? shape = null, bool created = false)
    {
        if (outcome.Ok)
        {
            object? body = shape is null ? outcome.Value : shape(outcome.Value);
            return created ? Results.Json(body, statusCode: StatusCodes.Status201Created) : Results.Ok(body);
        }
        var (status, message) = outcome.Error switch
        {
            QueueError.SongNotFound => (404, "That song is not in the library."),
            QueueError.SongNotPlayable => (409, "That song hasn't been downloaded yet."),
            QueueError.EntryNotFound => (404, "That queue entry is gone."),
            QueueError.NextNotAllowed => (403, "Reserving next is turned off."),
            _ => (403, "Only the person who reserved it, or the host, can do that."),
        };
        return Results.Problem(message, statusCode: status);
    }
}

internal sealed record ReserveRequest(int SongId, string? Nickname, bool Next);

internal sealed record MoveRequest(int Position);

internal sealed record FinishRequest(bool Completed);
