using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Metadata;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Search;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Import;

public sealed record ImportJobSummary(
    Guid Id, ImportKind Kind, string SourceUrl, string? Title, ImportJobStatus Status,
    int Total, int Done, int Failed, string? Message, DateTime CreatedAt, DateTime? FinishedAt);

public sealed record ImportItemView(
    int Id, string YoutubeVideoId, string? RawTitle, ImportItemAction Action, ImportItemStatus Status,
    string? Error, int? SongId, ImportDraft? Draft);

public sealed record ImportJobDetail(ImportJobSummary Job, IReadOnlyList<ImportItemView> Items);

public enum ImportError
{
    None,
    NotFound,
    InvalidState,
    Invalid,
}

public sealed record ImportResult<T>(T? Value, ImportError Error, string? Message = null)
{
    public bool Ok => Error == ImportError.None;
}

public static class ImportResult
{
    public static ImportResult<T> Success<T>(T value) => new(value, ImportError.None);
    public static ImportResult<T> Fail<T>(ImportError error, string? message = null) => new(default, error, message);
}

/// <summary>Live-update event names for the admin pages.</summary>
public static class AdminEvents
{
    public const string ImportChanged = "import-changed";
    public const string LibraryChanged = "library-changed";
    public const string PipelineProgress = "pipeline-progress";
}

/// <summary>Wakes the media pipeline when new songs are waiting for download.</summary>
public interface IMediaQueueSignal
{
    void Wake();
}

public sealed class NullMediaQueueSignal : IMediaQueueSignal
{
    public void Wake() { }
}

/// <summary>
/// Serializes review edits, commits and cancels inside one server process: an edit rewrites the
/// item's whole draft, so two concurrent edits of one row would otherwise lose one of them.
/// </summary>
public sealed class ImportGate : IDisposable
{
    internal SemaphoreSlim Semaphore { get; } = new(1, 1);
    public void Dispose() => Semaphore.Dispose();
}

/// <summary>
/// YouTube imports: list a playlist/channel/video into a job of review items (each with a parsed
/// <see cref="ImportDraft"/>), let the admin edit or skip rows, then commit them as songs whose media
/// is still Pending (the media pipeline downloads them afterwards). Committing is idempotent.
/// </summary>
public sealed class ImportService(
    KaraokeDbContext db,
    SearchIndex search,
    IKaraokeEvents events,
    IMediaQueueSignal media,
    ImportGate gate,
    TimeProvider clock)
{
    public const int MaxItemsPerJob = 2000;
    private const string FeaturedSeparators = "feat.|ft.|featuring";

    public static string ThumbnailFor(string videoId) => $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

    // ---------------------------------------------------------------- queries

    public async Task<IReadOnlyList<ImportJobSummary>> ListJobsAsync(int limit = 50, CancellationToken ct = default)
    {
        var jobs = await db.ImportJobs.AsNoTracking().ToListAsync(ct);
        return [.. jobs.OrderByDescending(j => j.CreatedAt).Take(Math.Clamp(limit, 1, 500)).Select(Summary)];
    }

    public async Task<ImportJobDetail?> GetJobAsync(Guid id, CancellationToken ct = default)
    {
        var job = await db.ImportJobs.AsNoTracking().Include(j => j.Items).SingleOrDefaultAsync(j => j.Id == id, ct);
        return job is null ? null : new ImportJobDetail(Summary(job), [.. job.Items.OrderBy(i => i.Id).Select(View)]);
    }

    /// <summary>Jobs a restarted server must pick up again: listings that never finished, commits cut short.</summary>
    public async Task<(IReadOnlyList<Guid> Listing, IReadOnlyList<Guid> Importing)> UnfinishedJobsAsync(CancellationToken ct = default)
    {
        var open = await db.ImportJobs.AsNoTracking()
            .Where(j => j.Status == ImportJobStatus.Pending || j.Status == ImportJobStatus.Listing || j.Status == ImportJobStatus.Importing)
            .Select(j => new { j.Id, j.Status }).ToListAsync(ct);
        return ([.. open.Where(j => j.Status != ImportJobStatus.Importing).Select(j => j.Id)],
                [.. open.Where(j => j.Status == ImportJobStatus.Importing).Select(j => j.Id)]);
    }

    // ---------------------------------------------------------------- create + list

    public async Task<ImportJobSummary> CreateJobAsync(YoutubeSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var job = new ImportJob
        {
            Id = Guid.NewGuid(),
            Kind = source.Kind,
            SourceUrl = source.Url,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.ImportJobs.Add(job);
        await db.SaveChangesAsync(ct);
        events.Publish(AdminEvents.ImportChanged, new { id = job.Id });
        return Summary(job);
    }

    /// <summary>Lists the job's source and builds its review items. Safe to call again after a restart.</summary>
    public async Task RunListingAsync(Guid jobId, IYoutubeLister lister, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lister);
        var job = await db.ImportJobs.Include(j => j.Items).SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || job.Status is not (ImportJobStatus.Pending or ImportJobStatus.Listing)) return;
        if (!YoutubeUrls.TryParse(job.SourceUrl, out var source))
        {
            await FailAsync(job, "unrecognised source URL", ct);
            return;
        }

        job.Status = ImportJobStatus.Listing;
        job.Message = null;
        await db.SaveChangesAsync(ct);
        events.Publish(AdminEvents.ImportChanged, new { id = job.Id });

        Listing listing;
        try
        {
            listing = await lister.ListAsync(source, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // left in Listing; picked up again on the next start
        }
#pragma warning disable CA1031 // any lister failure ends the job with its message
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await FailAsync(job, ex.Message, ct);
            return;
        }

        // The admin may have cancelled while yt-dlp was running.
        await db.Entry(job).ReloadAsync(ct);
        if (job.Status != ImportJobStatus.Listing) return;

        if (listing.Videos.Count == 0)
        {
            await FailAsync(job, "no videos found", ct);
            return;
        }

        db.ImportItems.RemoveRange(job.Items);
        job.Items.Clear();
        foreach (var item in await BuildItemsAsync(listing, ct)) job.Items.Add(item);
        job.Title = Truncate(listing.Title, 500);
        job.Total = job.Items.Count;
        job.Status = ImportJobStatus.AwaitingReview;
        job.Message = listing.Videos.Count > MaxItemsPerJob ? $"only the first {MaxItemsPerJob} videos were listed" : null;
        await db.SaveChangesAsync(ct);
        events.Publish(AdminEvents.ImportChanged, new { id = job.Id });
    }

    private async Task<List<ImportItem>> BuildItemsAsync(Listing listing, CancellationToken ct)
    {
        var videos = listing.Videos.Take(MaxItemsPerJob).ToList();
        var ids = videos.Select(v => v.Id).ToList();
        var existing = await db.Songs.AsNoTracking()
            .Where(s => s.YoutubeVideoId != null && ids.Contains(s.YoutubeVideoId))
            .ToDictionaryAsync(s => s.YoutubeVideoId!, s => s.Id, ct);
        var providers = await db.Providers.AsNoTracking().ToListAsync(ct);
        var newProviders = new Dictionary<string, (string Name, string Pattern)>(StringComparer.Ordinal);

        var items = new List<ImportItem>();
        foreach (var v in videos)
        {
            var channelId = v.ChannelId ?? listing.ChannelId;
            // Prefer the playlist's channel name (often the English one) when the video is from that channel.
            var channelName = (channelId is not null && channelId == listing.ChannelId ? listing.ChannelName : null) ?? v.ChannelName ?? listing.ChannelName;

            var provider = channelId is null ? null : providers.FirstOrDefault(p => p.YoutubeChannelId == channelId);
            string pattern, providerName;
            if (provider is not null)
            {
                pattern = provider.TitlePattern ?? TitleParser.PatternFor(provider.Name, v.Title);
                providerName = provider.Name;
            }
            else
            {
                var key = channelId ?? channelName ?? "";
                if (!newProviders.TryGetValue(key, out var np))
                {
                    var p = TitleParser.PatternFor(channelName, v.Title);
                    var known = TitleParser.KnownPatterns.FirstOrDefault(k => k.Value == p && p != TitleParser.GenericPattern).Key;
                    np = (Truncate(known ?? channelName ?? "YouTube", 200)!, p);
                    newProviders[key] = np;
                }
                (providerName, pattern) = np;
                // A provider of that name may already exist without a channel id (created by hand).
                provider = providers.FirstOrDefault(p => string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));
                if (provider?.TitlePattern is { } own) pattern = own;
            }

            var parsed = TitleParser.Parse(v.Title, pattern, provider?.DefaultLanguage);
            var reasons = parsed.ReviewReasons.ToList();
            if (v.Unavailable) reasons.Insert(0, "video is private or deleted");

            var draft = new ImportDraft
            {
                TitleNative = parsed.TitleNative,
                TitleLatin = parsed.TitleLatin,
                Language = parsed.Language,
                Genre = parsed.IsOst ? "OST" : null,
                Artists = [.. parsed.Artists.Select(a => new DraftArtist(a.NameNative, a.NameLatin, a.Role))],
                ReviewReasons = reasons,
                Alias = parsed.Alias,
                Source = parsed.Source,
                DurationSeconds = v.DurationSeconds,
                ViewCount = v.ViewCount,
                ChannelName = channelName,
                ChannelId = channelId,
                ProviderId = provider?.Id,
                ProviderName = providerName,
                ProviderPattern = pattern,
            };

            var duplicateOf = existing.GetValueOrDefault(v.Id);
            items.Add(new ImportItem
            {
                YoutubeVideoId = v.Id,
                RawTitle = Truncate(v.Title, 500),
                ParsedJson = draft.ToJson(),
                Action = duplicateOf != 0 ? ImportItemAction.Duplicate : v.Unavailable ? ImportItemAction.Skip : ImportItemAction.Import,
                SongId = duplicateOf == 0 ? null : duplicateOf,
            });
        }
        return items;
    }

    // ---------------------------------------------------------------- review

    public async Task<ImportResult<ImportItemView>> UpdateItemAsync(Guid jobId, int itemId, ImportItemEdit edit, CancellationToken ct = default)
    {
        await gate.Semaphore.WaitAsync(ct);
        try { return await UpdateItemCoreAsync(jobId, itemId, edit, ct); }
        finally { gate.Semaphore.Release(); }
    }

    private async Task<ImportResult<ImportItemView>> UpdateItemCoreAsync(Guid jobId, int itemId, ImportItemEdit edit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var item = await db.ImportItems.Include(i => i.Job).SingleOrDefaultAsync(i => i.Id == itemId && i.JobId == jobId, ct);
        if (item is null) return ImportResult.Fail<ImportItemView>(ImportError.NotFound);
        if (item.Job.Status != ImportJobStatus.AwaitingReview)
            return ImportResult.Fail<ImportItemView>(ImportError.InvalidState, "the job is not awaiting review");
        if (item.Action == ImportItemAction.Duplicate)
            return ImportResult.Fail<ImportItemView>(ImportError.InvalidState, "this video is already in the library");
        if (edit.Action == ImportItemAction.Duplicate)
            return ImportResult.Fail<ImportItemView>(ImportError.Invalid, "action must be import or skip");

        var draft = ImportDraft.FromJson(item.ParsedJson) ?? new ImportDraft { TitleNative = item.RawTitle ?? item.YoutubeVideoId };
        var fieldsChanged = edit.TitleNative is not null || edit.TitleLatin is not null || edit.TitleEnglish is not null
                            || edit.Language is not null || edit.Genre is not null || edit.Artists is not null;
        if (fieldsChanged)
        {
            if (edit.TitleNative is not null && string.IsNullOrWhiteSpace(edit.TitleNative))
                return ImportResult.Fail<ImportItemView>(ImportError.Invalid, "title is required");
            var artists = edit.Artists?.Select(a => a with { NameNative = a.NameNative?.Trim() ?? "", NameLatin = Clean(a.NameLatin) }).ToList();
            if (artists is not null && (artists.Count > 20 || artists.Any(a => a.NameNative.Length is 0 or > 300)))
                return ImportResult.Fail<ImportItemView>(ImportError.Invalid, "each artist needs a name (at most 20 artists)");

            // Empty string clears an optional field; null leaves it alone.
            draft = draft with
            {
                TitleNative = edit.TitleNative?.Trim() is { } t ? Truncate(t, 500)! : draft.TitleNative,
                TitleLatin = edit.TitleLatin is null ? draft.TitleLatin : Truncate(Clean(edit.TitleLatin), 500),
                TitleEnglish = edit.TitleEnglish is null ? draft.TitleEnglish : Truncate(Clean(edit.TitleEnglish), 500),
                Language = edit.Language is null ? draft.Language : Truncate(Clean(edit.Language), 20),
                Genre = edit.Genre is null ? draft.Genre : Truncate(Clean(edit.Genre), 100),
                Artists = artists ?? draft.Artists,
                Edited = true,
            };
            item.ParsedJson = draft.ToJson();
        }
        if (edit.Action is { } action) item.Action = action;

        await db.SaveChangesAsync(ct);
        events.Publish(AdminEvents.ImportChanged, new { id = jobId, itemId });
        return ImportResult.Success(View(item));
    }

    // ---------------------------------------------------------------- commit

    /// <summary>
    /// Creates songs for every item marked Import (providers and artists are found or created),
    /// skips the rest, and wakes the media pipeline. Re-running after an interruption only
    /// processes items still Pending, and a video already in the library is linked, not duplicated.
    /// </summary>
    public async Task<ImportResult<ImportJobSummary>> CommitAsync(Guid jobId, CancellationToken ct = default)
    {
        await gate.Semaphore.WaitAsync(ct);
        try { return await CommitCoreAsync(jobId, ct); }
        finally { gate.Semaphore.Release(); }
    }

    private async Task<ImportResult<ImportJobSummary>> CommitCoreAsync(Guid jobId, CancellationToken ct)
    {
        var job = await db.ImportJobs.SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return ImportResult.Fail<ImportJobSummary>(ImportError.NotFound);
        if (job.Status is not (ImportJobStatus.AwaitingReview or ImportJobStatus.Importing))
            return ImportResult.Fail<ImportJobSummary>(ImportError.InvalidState, $"the job is {job.Status}");

        job.Status = ImportJobStatus.Importing;
        await db.SaveChangesAsync(ct);
        events.Publish(AdminEvents.ImportChanged, new { id = job.Id });

        var pending = await db.ImportItems.Where(i => i.JobId == jobId && i.Status == ImportItemStatus.Pending)
            .OrderBy(i => i.Id).Select(i => i.Id).ToListAsync(ct);
        var created = 0;
        foreach (var itemId in pending)
        {
            ct.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            var item = await db.ImportItems.SingleAsync(i => i.Id == itemId, ct);
            try
            {
                if (await CommitItemAsync(item, ct)) created++;
            }
            catch (DbUpdateException ex)
            {
                db.ChangeTracker.Clear();
                item = await db.ImportItems.SingleAsync(i => i.Id == itemId, ct);
                item.Status = ImportItemStatus.Failed;
                item.Error = Truncate(ex.InnerException?.Message ?? ex.Message, 2000);
                await db.SaveChangesAsync(ct);
            }
        }

        db.ChangeTracker.Clear();
        job = await db.ImportJobs.SingleAsync(j => j.Id == jobId, ct);
        var statuses = await db.ImportItems.Where(i => i.JobId == jobId).Select(i => i.Status).ToListAsync(ct);
        job.Done = statuses.Count(s => s == ImportItemStatus.Imported);
        job.Failed = statuses.Count(s => s == ImportItemStatus.Failed);
        job.Status = ImportJobStatus.Done;
        job.FinishedAt = clock.GetUtcNow().UtcDateTime;
        job.Message = job.Failed > 0 ? $"{job.Failed} item(s) failed" : null;
        await db.SaveChangesAsync(ct);

        events.Publish(AdminEvents.ImportChanged, new { id = job.Id });
        if (created > 0)
        {
            events.Publish(AdminEvents.LibraryChanged, new { importJob = job.Id, added = created });
            media.Wake();
        }
        return ImportResult.Success(Summary(job));
    }

    /// <summary>
    /// Puts one video straight into the library (a guest's "add from YouTube"): a one-item job committed at once,
    /// so it still shows in the import history. Returns the song id, or the existing song's id if the video is
    /// already in the library. The media pipeline downloads it afterwards.
    /// </summary>
    public async Task<ImportResult<int>> AddVideoAsync(ListedVideo video, string note, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (!YoutubeUrls.IsVideoId(video.Id)) return ImportResult.Fail<int>(ImportError.Invalid, "not a YouTube video");
        if (video.Unavailable) return ImportResult.Fail<int>(ImportError.Invalid, "that video is private or deleted");

        var existing = await db.Songs.AsNoTracking().Where(s => s.YoutubeVideoId == video.Id).Select(s => (int?)s.Id).FirstOrDefaultAsync(ct);
        if (existing is { } id) return ImportResult.Success(id);

        var job = new ImportJob
        {
            Id = Guid.NewGuid(),
            Kind = ImportKind.SingleVideo,
            SourceUrl = YoutubeUrls.VideoUrl(video.Id),
            Title = Truncate(note, 500),
            Status = ImportJobStatus.AwaitingReview,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        foreach (var item in await BuildItemsAsync(new Listing(video.Title, video.ChannelName, video.ChannelId, [video]), ct)) job.Items.Add(item);
        job.Total = job.Items.Count;
        db.ImportJobs.Add(job);
        await db.SaveChangesAsync(ct);

        var committed = await CommitAsync(job.Id, ct);
        if (!committed.Ok) return ImportResult.Fail<int>(committed.Error, committed.Message);
        var result = await db.ImportItems.AsNoTracking().Where(i => i.JobId == job.Id).Select(i => new { i.SongId, i.Error }).SingleAsync(ct);
        return result.SongId is { } songId
            ? ImportResult.Success(songId)
            : ImportResult.Fail<int>(ImportError.Invalid, result.Error ?? "the video could not be added");
    }

    /// <returns>True when a new song was created.</returns>
    private async Task<bool> CommitItemAsync(ImportItem item, CancellationToken ct)
    {
        if (item.Action != ImportItemAction.Import)
        {
            item.Status = ImportItemStatus.Skipped;
            await db.SaveChangesAsync(ct);
            return false;
        }

        var existingId = await db.Songs.Where(s => s.YoutubeVideoId == item.YoutubeVideoId).Select(s => (int?)s.Id).FirstOrDefaultAsync(ct);
        if (existingId is { } id)
        {
            item.Status = ImportItemStatus.Imported;
            item.SongId = id;
            await db.SaveChangesAsync(ct);
            return false;
        }

        var draft = ImportDraft.FromJson(item.ParsedJson) ?? new ImportDraft { TitleNative = item.RawTitle ?? item.YoutubeVideoId };
        var song = new Song
        {
            TitleNative = draft.TitleNative,
            TitleLatin = draft.TitleLatin,
            TitleEnglish = draft.TitleEnglish,
            Language = draft.Language,
            Genre = draft.Genre,
            Provider = await FindOrCreateProviderAsync(draft, ct),
            YoutubeVideoId = item.YoutubeVideoId,
            YoutubeTitleRaw = item.RawTitle,
            DurationSeconds = draft.DurationSeconds,
            ThumbnailUrl = ThumbnailFor(item.YoutubeVideoId),
            MediaStatus = MediaStatus.Pending,
            MetadataStatus = draft.Edited ? MetadataStatus.Verified
                : draft.ReviewReasons.Count > 0 ? MetadataStatus.NeedsReview
                : MetadataStatus.Auto,
        };
        await ArtistCredits.ApplyAsync(db, song, draft.Artists, authoritative: draft.Edited, ct);
        db.Songs.Add(song);
        await db.SaveChangesAsync(ct);

        if (draft.ViewCount is { } views)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            db.ViewSnapshots.Add(new ViewSnapshot { SongId = song.Id, CapturedAt = now, ViewCount = views });
            db.SongStats.Add(new SongStats { SongId = song.Id, ViewsLatest = views, ComputedAt = now });
        }
        item.Status = ImportItemStatus.Imported;
        item.SongId = song.Id;
        item.Error = null;
        await db.SaveChangesAsync(ct);
        await search.ReindexSongAsync(song.Id, ct);
        return true;
    }

    private async Task<Provider?> FindOrCreateProviderAsync(ImportDraft draft, CancellationToken ct)
    {
        Provider? p = null;
        if (draft.ProviderId is { } pid) p = await db.Providers.FindAsync([pid], ct);
        if (p is null && draft.ChannelId is { } cid) p = await db.Providers.FirstOrDefaultAsync(x => x.YoutubeChannelId == cid, ct);
        if (p is null && draft.ProviderName is { } name)
        {
            // Few providers exist; compare in memory for a culture-independent, case-insensitive match.
            p = db.Providers.Local.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? (await db.Providers.ToListAsync(ct)).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (p is null && draft.ProviderName is null) return null;

        p ??= db.Providers.Add(new Provider
        {
            Name = draft.ProviderName!,
            YoutubeChannelId = draft.ChannelId,
            TitlePattern = draft.ProviderPattern,
            FeaturedSeparators = FeaturedSeparators,
        }).Entity;
        p.YoutubeChannelId ??= draft.ChannelId;
        p.TitlePattern ??= draft.ProviderPattern;
        return p;
    }

    // ---------------------------------------------------------------- cancel / delete

    /// <summary>Cancels an open job, or removes a finished one from the history. Songs are never touched.</summary>
    public async Task<ImportResult<bool>> CancelOrDeleteAsync(Guid jobId, CancellationToken ct = default)
    {
        await gate.Semaphore.WaitAsync(ct);
        try { return await CancelOrDeleteCoreAsync(jobId, ct); }
        finally { gate.Semaphore.Release(); }
    }

    private async Task<ImportResult<bool>> CancelOrDeleteCoreAsync(Guid jobId, CancellationToken ct)
    {
        var job = await db.ImportJobs.SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return ImportResult.Fail<bool>(ImportError.NotFound);
        switch (job.Status)
        {
            case ImportJobStatus.Importing:
                return ImportResult.Fail<bool>(ImportError.InvalidState, "the job is importing");
            case ImportJobStatus.Pending or ImportJobStatus.Listing or ImportJobStatus.AwaitingReview:
                job.Status = ImportJobStatus.Cancelled;
                job.FinishedAt = clock.GetUtcNow().UtcDateTime;
                break;
            default:
                db.ImportJobs.Remove(job);
                break;
        }
        await db.SaveChangesAsync(ct);
        events.Publish(AdminEvents.ImportChanged, new { id = jobId });
        return ImportResult.Success(true);
    }

    // ---------------------------------------------------------------- helpers

    private async Task FailAsync(ImportJob job, string message, CancellationToken ct)
    {
        job.Status = ImportJobStatus.Failed;
        job.Message = Truncate(message, 2000);
        job.FinishedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        events.Publish(AdminEvents.ImportChanged, new { id = job.Id });
    }

    private static ImportJobSummary Summary(ImportJob j) =>
        new(j.Id, j.Kind, j.SourceUrl, j.Title, j.Status, j.Total, j.Done, j.Failed, j.Message, j.CreatedAt, j.FinishedAt);

    private static ImportItemView View(ImportItem i) =>
        new(i.Id, i.YoutubeVideoId, i.RawTitle, i.Action, i.Status, i.Error, i.SongId, ImportDraft.FromJson(i.ParsedJson));

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    internal static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
