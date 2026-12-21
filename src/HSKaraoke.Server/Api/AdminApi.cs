using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Media;
using HSKaraoke.Server.Live;
using HSKaraoke.Server.Media;
using HSKaraoke.Server.Security;

namespace HSKaraoke.Server.Api;

internal sealed record CreateImportRequest(string Url);

/// <summary>Imports, library editing, pipeline status and the admin event stream. Admin only.</summary>
internal static class AdminApi
{
    private const long MaxSheetBytes = 10 * 1024 * 1024;

    public static void MapAdminApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(AdminAuth.AdminPolicy);

        // ---- Imports -------------------------------------------------------------------------------
        admin.MapGet("/imports", (ImportService imports, CancellationToken ct) => imports.ListJobsAsync(50, ct));

        admin.MapPost("/imports", async (CreateImportRequest req, ImportService imports, ImportWorker worker, CancellationToken ct) =>
        {
            if (!YoutubeUrls.TryParse(req.Url, out var source))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["url"] = ["paste a YouTube video, playlist or channel link"] });
            var job = await imports.CreateJobAsync(source, ct);
            worker.EnqueueListing(job.Id);
            return Results.Json(job, statusCode: StatusCodes.Status201Created);
        });

        admin.MapGet("/imports/{id:guid}", async (Guid id, ImportService imports, CancellationToken ct) =>
            await imports.GetJobAsync(id, ct) is { } job ? Results.Ok(job) : Results.NotFound());

        admin.MapPut("/imports/{id:guid}/items/{itemId:int}", async (Guid id, int itemId, ImportItemEdit edit, ImportService imports, CancellationToken ct) =>
            ToResult(await imports.UpdateItemAsync(id, itemId, edit, ct)));

        admin.MapPost("/imports/{id:guid}/commit", async (Guid id, ImportService imports, CancellationToken ct) =>
            ToResult(await imports.CommitAsync(id, ct)));

        // Cancels an open job, or removes a finished one from the list. Songs are never deleted.
        admin.MapDelete("/imports/{id:guid}", async (Guid id, ImportService imports, CancellationToken ct) =>
            ToResult(await imports.CancelOrDeleteAsync(id, ct), noContent: true));

        // ---- Library -------------------------------------------------------------------------------
        admin.MapGet("/songs", (string? q, MediaStatus? media, MetadataStatus? metadata, bool? enabled, int? provider, int? limit,
                LibraryEditor library, CancellationToken ct) =>
            library.ListAsync(new AdminSongQuery
            {
                Text = q, MediaStatus = media, MetadataStatus = metadata, Enabled = enabled, ProviderId = provider,
                Limit = limit ?? 500,
            }, ct));

        admin.MapGet("/songs/{id:int}", async (int id, LibraryEditor library, CancellationToken ct) =>
            await library.GetAsync(id, ct) is { } song ? Results.Ok(song) : Results.NotFound());

        admin.MapPut("/songs/{id:int}", async (int id, SongEdit edit, LibraryEditor library, CancellationToken ct) =>
        {
            var (song, error) = await library.UpdateAsync(id, edit, ct);
            if (song is not null) return Results.Ok(song);
            return error is null ? Results.NotFound() : Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
        });

        admin.MapPost("/songs/{id:int}/redownload", async (int id, MediaProcessor media, IMediaQueueSignal signal, CancellationToken ct) =>
        {
            if (!await media.RequeueAsync(id, ct)) return Results.NotFound();
            signal.Wake();
            return Results.Accepted();
        });

        // Deletes for good: the song, its queue entries and history, and its downloaded file.
        admin.MapDelete("/songs/{id:int}", async (int id, LibraryEditor library, CancellationToken ct) =>
            await library.DeleteAsync(id, ct) switch
            {
                SongDeleteResult.Deleted => Results.NoContent(),
                SongDeleteResult.NotFound => Results.NotFound(),
                SongDeleteResult.Playing => Results.Problem("That song is playing right now. Skip it first.", statusCode: StatusCodes.Status409Conflict),
                _ => Results.Problem("That song is downloading right now. Try again when it's done.", statusCode: StatusCodes.Status409Conflict),
            });

        admin.MapPost("/songs/delete-failed", async (LibraryEditor library, CancellationToken ct) =>
            new { deleted = await library.DeleteFailedAsync(ct) });

        // Spreadsheet round trip for bulk metadata edits (e.g. filled in by an LLM).
        admin.MapGet("/songs/export", async (LibraryEditor library, CancellationToken ct) =>
        {
            var file = new MemoryStream();
            await library.WriteSheetAsync(file, ct);
            file.Position = 0;
            return Results.File(file, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"hs-karaoke-library-{DateTime.Now:yyyy-MM-dd}.xlsx");
        });

        // The file is the raw request body (.xlsx or .csv). Without ?apply=true it is only a preview.
        // Form-style content types are refused so a cross-site form can't post here (the cookie is SameSite=Strict too).
        admin.MapPost("/songs/import", async (bool? apply, HttpRequest request, LibraryEditor library, CancellationToken ct) =>
        {
            var type = request.ContentType ?? "";
            if (type.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)
                || type.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
                || type.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase))
                return Results.Problem("Send the file itself as the request body.", statusCode: StatusCodes.Status415UnsupportedMediaType);
            if (request.ContentLength > MaxSheetBytes)
                return Results.Problem("That file is too large (10 MB max).", statusCode: StatusCodes.Status413PayloadTooLarge);

            using var body = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
            {
                if (body.Length + read > MaxSheetBytes)
                    return Results.Problem("That file is too large (10 MB max).", statusCode: StatusCodes.Status413PayloadTooLarge);
                body.Write(buffer, 0, read);
            }
            if (body.Length == 0) return Results.Problem("No file was sent.", statusCode: StatusCodes.Status400BadRequest);
            body.Position = 0;
            try { return Results.Ok(await library.ImportSheetAsync(body, apply ?? false, ct)); }
            catch (SpreadsheetException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
        });

        admin.MapGet("/providers", (LibraryEditor library, CancellationToken ct) => library.ProvidersAsync(ct));

        // ---- Pipeline ------------------------------------------------------------------------------
        admin.MapGet("/pipeline", async (MediaPipeline pipeline, LibraryEditor library, CancellationToken ct) => new
        {
            active = pipeline.Active,
            counts = await library.MediaCountsAsync(ct),
        });

        // ---- Live events (everything, including imports and pipeline progress) ---------------------
        admin.MapGet("/events", (EventBroadcaster events, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            return TypedResults.ServerSentEvents(events.StreamAsync(admin: true, http.RequestAborted));
        });
    }

    private static IResult ToResult<T>(ImportResult<T> result, bool noContent = false) => result.Error switch
    {
        ImportError.None => noContent ? Results.NoContent() : Results.Ok(result.Value),
        ImportError.NotFound => Results.NotFound(),
        ImportError.InvalidState => Results.Problem(result.Message, statusCode: StatusCodes.Status409Conflict),
        _ => Results.Problem(result.Message, statusCode: StatusCodes.Status400BadRequest),
    };
}
