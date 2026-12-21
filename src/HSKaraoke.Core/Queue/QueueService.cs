using System.Text.RegularExpressions;
using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Queue;

/// <summary>
/// Who is asking. Guests are identified only by a random per-browser token. <paramref name="ManagesQueue"/>:
/// the host lets every guest skip, move and remove any song (setting <c>guests.can_manage_queue</c>).
/// </summary>
public sealed record QueueCaller(string? GuestToken, bool IsAdmin = false, bool IsPlayer = false, bool ManagesQueue = false)
{
    public static readonly QueueCaller Player = new(null, IsPlayer: true);
    public static readonly QueueCaller Admin = new(null, IsAdmin: true);
    public bool IsStaff => IsAdmin || IsPlayer;
}

public sealed record QueueItem(int Id, int Position, QueueStatus Status, string Nickname, bool IsMine, DateTime CreatedAt, DateTime? StartedAt, SongSummary Song);

/// <summary>What the player needs to start a song: the entry plus the absolute media file path.</summary>
public sealed record PlayerItem(QueueItem Item, string? MediaPath);

public sealed record PlayerState(QueueItem? Playing, IReadOnlyList<QueueItem> Upcoming);

public enum QueueError
{
    None,
    SongNotFound,
    SongNotPlayable,
    EntryNotFound,
    NotAllowed,
    NextNotAllowed,
}

public readonly record struct QueueOutcome<T>(T? Value, QueueError Error)
{
    public bool Ok => Error == QueueError.None;
}

public static class QueueOutcome
{
    public static QueueOutcome<T> Success<T>(T value) => new(value, QueueError.None);
    public static QueueOutcome<T> Fail<T>(QueueError error) => new(default, error);
}

/// <summary>Receives queue changes so the server can push them to phones and the player.</summary>
public interface IKaraokeEvents
{
    void Publish(string type, object? data = null);
}

public sealed class NullKaraokeEvents : IKaraokeEvents
{
    public void Publish(string type, object? data = null) { }
}

/// <summary>Event names pushed to clients.</summary>
public static class QueueEvents
{
    public const string Added = "queue-added";
    public const string Removed = "queue-removed";
    public const string Reordered = "queue-reordered";
    public const string CurrentChanged = "current-changed";
}

/// <summary>Serializes queue mutations inside one server process (positions are renumbered on every change).</summary>
public sealed class QueueGate : IDisposable
{
    internal SemaphoreSlim Semaphore { get; } = new(1, 1);
    public void Dispose() => Semaphore.Dispose();
}

/// <summary>
/// The reservation queue. Guests reserve and remove their own entries; staff (admin, player) control everything.
/// Only a natural end of the song counts as a play.
/// </summary>
public sealed partial class QueueService(
    KaraokeDbContext db,
    SongCatalog catalog,
    SettingsStore settings,
    QueueGate gate,
    KaraokePaths paths,
    IKaraokeEvents events,
    TimeProvider clock)
{
    public const int MaxNicknameLength = 30;
    public const int UpcomingCount = 5;

    public async Task<IReadOnlyList<QueueItem>> GetQueueAsync(QueueCaller caller, CancellationToken ct = default)
    {
        var rows = await db.QueueEntries.AsNoTracking()
            .Where(e => e.Status == QueueStatus.Playing || e.Status == QueueStatus.Queued)
            .ToListAsync(ct);
        rows = [.. rows.OrderBy(e => e.Status == QueueStatus.Playing ? 0 : 1).ThenBy(e => e.Position).ThenBy(e => e.Id)];
        return await ToItemsAsync(rows, caller, ct);
    }

    public async Task<PlayerState> GetPlayerStateAsync(QueueCaller caller, CancellationToken ct = default)
    {
        var queue = await GetQueueAsync(caller, ct);
        return new PlayerState(
            queue.FirstOrDefault(q => q.Status == QueueStatus.Playing),
            [.. queue.Where(q => q.Status == QueueStatus.Queued).Take(UpcomingCount)]);
    }

    public async Task<QueueOutcome<QueueItem>> ReserveAsync(QueueCaller caller, int songId, string? nickname, bool next, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var song = await db.Songs.AsNoTracking().SingleOrDefaultAsync(s => s.Id == songId, ct);
        if (song is null || !song.IsEnabled) return QueueOutcome.Fail<QueueItem>(QueueError.SongNotFound);
        if (song.MediaStatus != MediaStatus.Ready) return QueueOutcome.Fail<QueueItem>(QueueError.SongNotPlayable);
        if (next && !caller.IsStaff && !await settings.GetAsync(SettingKeys.GuestsCanReserveNext, true, ct))
            return QueueOutcome.Fail<QueueItem>(QueueError.NextNotAllowed);

        QueueEntry entry;
        await gate.Semaphore.WaitAsync(ct);
        try
        {
            var queued = await QueuedAsync(ct);
            entry = new QueueEntry
            {
                SongId = songId,
                Nickname = CleanNickname(nickname),
                GuestToken = CleanToken(caller.GuestToken),
                Status = QueueStatus.Queued,
            };
            if (next) queued.Insert(0, entry);
            else queued.Add(entry);
            db.QueueEntries.Add(entry);
            Renumber(queued);
            await db.SaveChangesAsync(ct);
        }
        finally { gate.Semaphore.Release(); }

        var item = (await ToItemsAsync([entry], caller, ct))[0];
        events.Publish(QueueEvents.Added, new { id = item.Id, nickname = item.Nickname, title = item.Song.TitleNative, next });
        return QueueOutcome.Success<QueueItem>(item);
    }

    /// <summary>Removes a waiting entry, or stops the current song if it is the one playing.</summary>
    public async Task<QueueOutcome<bool>> RemoveAsync(QueueCaller caller, int entryId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        bool wasPlaying;
        await gate.Semaphore.WaitAsync(ct);
        try
        {
            var entry = await db.QueueEntries.SingleOrDefaultAsync(e => e.Id == entryId, ct);
            if (entry is null || entry.Status is not (QueueStatus.Queued or QueueStatus.Playing))
                return QueueOutcome.Fail<bool>(QueueError.EntryNotFound);
            if (!CanManage(caller, entry)) return QueueOutcome.Fail<bool>(QueueError.NotAllowed);

            wasPlaying = entry.Status == QueueStatus.Playing;
            if (wasPlaying) EndPlaying(entry, completed: false);
            else
            {
                entry.Status = QueueStatus.Removed;
                entry.EndedAt = Now;
            }
            Renumber(await QueuedAsync(ct));
            await db.SaveChangesAsync(ct);
        }
        finally { gate.Semaphore.Release(); }

        events.Publish(wasPlaying ? QueueEvents.CurrentChanged : QueueEvents.Removed, new { id = entryId, reason = wasPlaying ? "skip" : "removed" });
        return QueueOutcome.Success<bool>(wasPlaying);
    }

    /// <summary>Moves a waiting entry to a 1-based position (clamped). Staff, or guests when the host allows it.</summary>
    public async Task<QueueOutcome<int>> MoveAsync(QueueCaller caller, int entryId, int toPosition, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!caller.IsStaff && !caller.ManagesQueue) return QueueOutcome.Fail<int>(QueueError.NotAllowed);
        int position;
        await gate.Semaphore.WaitAsync(ct);
        try
        {
            var queued = await QueuedAsync(ct);
            var entry = queued.Find(e => e.Id == entryId);
            if (entry is null) return QueueOutcome.Fail<int>(QueueError.EntryNotFound);
            queued.Remove(entry);
            position = Math.Clamp(toPosition, 1, queued.Count + 1);
            queued.Insert(position - 1, entry);
            Renumber(queued);
            await db.SaveChangesAsync(ct);
        }
        finally { gate.Semaphore.Release(); }

        events.Publish(QueueEvents.Reordered, new { id = entryId, position });
        return QueueOutcome.Success<int>(position);
    }

    /// <summary>Stops the current song. Staff, or the guest who reserved it.</summary>
    public async Task<QueueOutcome<int?>> SkipAsync(QueueCaller caller, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        int id;
        await gate.Semaphore.WaitAsync(ct);
        try
        {
            var playing = await db.QueueEntries.FirstOrDefaultAsync(e => e.Status == QueueStatus.Playing, ct);
            if (playing is null) return QueueOutcome.Success<int?>(null);
            if (!CanManage(caller, playing)) return QueueOutcome.Fail<int?>(QueueError.NotAllowed);
            EndPlaying(playing, completed: false);
            await db.SaveChangesAsync(ct);
            id = playing.Id;
        }
        finally { gate.Semaphore.Release(); }

        events.Publish(QueueEvents.CurrentChanged, new { id, reason = "skip" });
        return QueueOutcome.Success<int?>(id);
    }

    /// <summary>
    /// Player: returns the playing entry, or promotes the first waiting one. Null when the queue is empty.
    /// </summary>
    public async Task<PlayerItem?> StartNextAsync(CancellationToken ct = default)
    {
        QueueEntry? entry;
        var started = false;
        await gate.Semaphore.WaitAsync(ct);
        try
        {
            entry = await db.QueueEntries.FirstOrDefaultAsync(e => e.Status == QueueStatus.Playing, ct);
            if (entry is null)
            {
                var queued = await QueuedAsync(ct);
                entry = queued.FirstOrDefault();
                if (entry is null) return null;
                entry.Status = QueueStatus.Playing;
                entry.StartedAt = Now;
                queued.RemoveAt(0);
                Renumber(queued);
                entry.Position = 0;
                await db.SaveChangesAsync(ct);
                started = true;
            }
        }
        finally { gate.Semaphore.Release(); }

        var item = (await ToItemsAsync([entry], QueueCaller.Player, ct))[0];
        var media = await db.Songs.AsNoTracking().Where(s => s.Id == entry.SongId).Select(s => s.MediaPath).SingleAsync(ct);
        if (started) events.Publish(QueueEvents.CurrentChanged, new { id = item.Id, reason = "started" });
        return new PlayerItem(item, media is null ? null : Path.GetFullPath(Path.Combine(paths.Media, media)));
    }

    /// <summary>Player: the song ended. <paramref name="completed"/> is true only for a natural end.</summary>
    public async Task<QueueOutcome<bool>> FinishAsync(int entryId, bool completed, CancellationToken ct = default)
    {
        await gate.Semaphore.WaitAsync(ct);
        try
        {
            var entry = await db.QueueEntries.SingleOrDefaultAsync(e => e.Id == entryId, ct);
            if (entry is null) return QueueOutcome.Fail<bool>(QueueError.EntryNotFound);
            // Already skipped or removed by someone else: nothing to record.
            if (entry.Status != QueueStatus.Playing) return QueueOutcome.Success<bool>(false);
            EndPlaying(entry, completed);
            await db.SaveChangesAsync(ct);
        }
        finally { gate.Semaphore.Release(); }

        events.Publish(QueueEvents.CurrentChanged, new { id = entryId, reason = completed ? "complete" : "stopped" });
        return QueueOutcome.Success<bool>(true);
    }

    public static string CleanNickname(string? nickname)
    {
        var name = Whitespace().Replace(nickname ?? "", " ").Trim();
        if (name.Length > MaxNicknameLength) name = name[..MaxNicknameLength].TrimEnd();
        return name.Length == 0 ? "Guest" : name;
    }

    private static string? CleanToken(string? token) =>
        string.IsNullOrWhiteSpace(token) || token.Length > 64 ? null : token.Trim();

    private static bool CanManage(QueueCaller caller, QueueEntry entry) =>
        caller.IsStaff || caller.ManagesQueue || (entry.GuestToken is not null && entry.GuestToken == CleanToken(caller.GuestToken));

    private void EndPlaying(QueueEntry entry, bool completed)
    {
        entry.Status = completed ? QueueStatus.Played : QueueStatus.Skipped;
        entry.EndedAt = Now;
        db.PlayHistory.Add(new PlayHistory { SongId = entry.SongId, Nickname = entry.Nickname, PlayedAt = entry.StartedAt ?? Now, Completed = completed });
    }

    private async Task<List<QueueEntry>> QueuedAsync(CancellationToken ct) =>
        [.. (await db.QueueEntries.Where(e => e.Status == QueueStatus.Queued).ToListAsync(ct)).OrderBy(e => e.Position).ThenBy(e => e.Id)];

    private static void Renumber(List<QueueEntry> queued)
    {
        for (var i = 0; i < queued.Count; i++) queued[i].Position = i + 1;
    }

    private async Task<IReadOnlyList<QueueItem>> ToItemsAsync(IReadOnlyList<QueueEntry> entries, QueueCaller caller, CancellationToken ct)
    {
        var songs = await catalog.GetManyAsync(entries.Select(e => e.SongId), ct);
        var token = CleanToken(caller.GuestToken);
        return [.. entries.Select(e => new QueueItem(
            e.Id, e.Position, e.Status, e.Nickname, token is not null && e.GuestToken == token, e.CreatedAt, e.StartedAt, songs[e.SongId]))];
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
