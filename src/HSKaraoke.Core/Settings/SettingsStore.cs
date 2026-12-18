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
    public const string GuestsCanReserveNext = "guests.can_reserve_next";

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
