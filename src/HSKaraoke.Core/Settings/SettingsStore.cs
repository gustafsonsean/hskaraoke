using System.Text.Json;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Settings;

/// <summary>Well-known keys for admin-editable settings.</summary>
public static class SettingKeys
{
    /// <summary>URL encoded in the TV's QR code; must be reachable from guests' phones.</summary>
    public const string PublicUrl = "server.public_url";
    public const string HomeAssistantWebhookUrl = "home_assistant.webhook_url";
    public const string HomeAssistantIdleSeconds = "home_assistant.idle_seconds";
    public const string YoutubeApiKey = "youtube.api_key";
    public const string SnapshotIntervalHours = "popularity.snapshot_interval_hours";

    /// <summary>Hotness weights: absolute weekly growth, growth relative to size, local plays + reserves.</summary>
    public const string WeightGrowth = "popularity.weight_growth";
    public const string WeightRising = "popularity.weight_rising";
    public const string WeightLocal = "popularity.weight_local";

    /// <summary>Internal: local date of the last rank roll-over (yesterday's ranks drive the ▲▼ arrows).</summary>
    public const string RankDay = "popularity.rank_day";

    /// <summary>Internal: report of the last view-count snapshot run.</summary>
    public const string LastSnapshotRun = "popularity.last_run";
    public const string GuestsCanReserveNext = "guests.can_reserve_next";

    /// <summary>Guests may search YouTube and add videos that aren't in the library yet.</summary>
    public const string GuestsCanAddYoutube = "guests.can_add_youtube";

    /// <summary>Every guest may skip, reorder and remove any queued song (a party of friends). Off by default.</summary>
    public const string GuestsCanManageQueue = "guests.can_manage_queue";

    /// <summary>PBKDF2 hash of the admin password (never the password itself).</summary>
    public const string AdminPasswordHash = "admin.password_hash";
}

/// <summary>
/// Typed key/value settings stored as JSON in the <c>settings</c> table.
/// Secrets (API key, webhook URL) live here too; the database file must therefore be readable
/// only by the service account. Encrypting them at rest is a Phase 3 follow-up.
/// </summary>
public sealed class SettingsStore(KaraokeDbContext db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<T> GetAsync<T>(string key, T defaultValue, CancellationToken ct = default)
    {
        var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Key == key, ct);
        if (row is null) return defaultValue;
        try { return JsonSerializer.Deserialize<T>(row.Value, Json) ?? defaultValue; }
        catch (JsonException) { return defaultValue; }
    }

    public async Task SetAsync<T>(string key, T value, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(value, Json);
        var row = await db.Settings.SingleOrDefaultAsync(s => s.Key == key, ct);
        if (row is null) db.Settings.Add(new Setting { Key = key, Value = json });
        else row.Value = json;
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> RemoveAsync(string key, CancellationToken ct = default) =>
        await db.Settings.Where(s => s.Key == key).ExecuteDeleteAsync(ct) > 0;
}
