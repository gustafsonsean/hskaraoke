using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using HSKaraoke.Core.Popularity;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Settings;
using HSKaraoke.Server.Media;
using HSKaraoke.Server.Security;

namespace HSKaraoke.Server.Api;

/// <summary>What the TV player needs from the server besides the queue.</summary>
internal sealed record PlayerConfig(string JoinUrl, string? HomeAssistantWebhookUrl, int HomeAssistantIdleSeconds);

/// <summary>
/// Host-editable settings (a whitelist; the admin password hash is never exposed) and the
/// player's configuration. Changing a setting pushes "settings-changed" so the player reloads it.
/// </summary>
internal static class SettingsApi
{
    public const string SettingsChanged = "settings-changed";

    private sealed record Rule(Func<JsonElement, string?> Validate, object Default);

    private static readonly Dictionary<string, Rule> Editable = new(StringComparer.Ordinal)
    {
        [SettingKeys.PublicUrl] = new(HttpUrl, ""),
        [SettingKeys.HomeAssistantWebhookUrl] = new(HttpUrl, ""),
        [SettingKeys.HomeAssistantIdleSeconds] = new(v => IntIn(v, 0, 3600), 15),
        [SettingKeys.GuestsCanReserveNext] = new(v => v.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "must be true or false", true),
        [SettingKeys.GuestsCanManageQueue] = new(v => v.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "must be true or false", false),
        [SettingKeys.GuestsCanAddYoutube] = new(v => v.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "must be true or false", true),
        [SettingKeys.YoutubeApiKey] = new(ApiKey, ""),
        [SettingKeys.SnapshotIntervalHours] = new(v => IntIn(v, 1, 168), PopularityService.DefaultIntervalHours),
        [SettingKeys.WeightGrowth] = new(Weight, HotWeights.Default.Growth),
        [SettingKeys.WeightRising] = new(Weight, HotWeights.Default.Rising),
        [SettingKeys.WeightLocal] = new(Weight, HotWeights.Default.Local),
    };

    /// <summary>Write-only: GET never returns the key, only whether one is set.</summary>
    public const string ApiKeyConfigured = "youtube.api_key_configured";

    public static void MapSettingsApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/player/config", async (HttpContext http, SettingsStore settings, CancellationToken ct) =>
        {
            var publicUrl = await settings.GetAsync<string?>(SettingKeys.PublicUrl, null, ct);
            var webhook = await settings.GetAsync<string?>(SettingKeys.HomeAssistantWebhookUrl, null, ct);
            return new PlayerConfig(
                string.IsNullOrWhiteSpace(publicUrl) ? GuessJoinUrl(http.Connection.LocalPort) : publicUrl,
                string.IsNullOrWhiteSpace(webhook) ? null : webhook,
                await settings.GetAsync(SettingKeys.HomeAssistantIdleSeconds, 15, ct));
        }).RequireAuthorization(AdminAuth.PlayerPolicy);

        var admin = app.MapGroup("/api/admin/settings").RequireAuthorization(AdminAuth.AdminPolicy);

        admin.MapGet("", async (SettingsStore settings, CancellationToken ct) =>
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, rule) in Editable)
                result[key] = await settings.GetAsync<JsonElement?>(key, null, ct) ?? (object)rule.Default;
            result[ApiKeyConfigured] = !string.IsNullOrWhiteSpace(await settings.GetAsync<string?>(SettingKeys.YoutubeApiKey, null, ct));
            result[SettingKeys.YoutubeApiKey] = "";
            return result;
        });

        // Body: { "<key>": value | null, ... }. null resets a setting to its default.
        admin.MapPut("", async (Dictionary<string, JsonElement> changes, SettingsStore settings, IKaraokeEvents events, PopularityWorker popularity, CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (key, value) in changes)
            {
                if (!Editable.TryGetValue(key, out var rule)) errors[key] = ["unknown setting"];
                else if (value.ValueKind != JsonValueKind.Null && rule.Validate(value) is { } error) errors[key] = [error];
            }
            if (errors.Count > 0) return Results.ValidationProblem(errors);

            foreach (var (key, value) in changes)
            {
                var empty = value.ValueKind == JsonValueKind.Null || (value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0);
                if (empty) await settings.RemoveAsync(key, ct);
                else await settings.SetAsync(key, value, ct);
            }
            // Never echo the API key in the event.
            events.Publish(SettingsChanged, new { keys = changes.Keys });
            if (changes.Keys.Any(k => k.StartsWith("popularity.", StringComparison.Ordinal) || k == SettingKeys.YoutubeApiKey)) popularity.Wake();
            return Results.NoContent();
        });
    }

    /// <summary>http://&lt;first LAN IPv4 with a gateway&gt;:port, falling back to the machine name.</summary>
    internal static string GuessJoinUrl(int port)
    {
        var host = Environment.MachineName;
        try
        {
            host = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .SelectMany(p => p.UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString() ?? host;
        }
        catch (NetworkInformationException) { /* keep the machine name */ }
        return port is 80 or 0 ? $"http://{host}/" : $"http://{host}:{port}/";
    }

    private static string? HttpUrl(JsonElement v) =>
        v.ValueKind == JsonValueKind.String
        && (v.GetString()!.Length == 0
            || (Uri.TryCreate(v.GetString(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            ? null
            : "must be an http:// or https:// address";

    private static string? Weight(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d >= 0 && d <= 5 ? null : "must be a number from 0 to 5";

    /// <summary>Google API keys are 39 characters of letters, digits, '-' and '_'; allow some slack.</summary>
    private static string? ApiKey(JsonElement v) =>
        v.ValueKind == JsonValueKind.String && v.GetString() is { } k && (k.Length == 0 || (k.Length is >= 20 and <= 100 && k.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            ? null
            : "doesn't look like a Google API key";

    private static string? IntIn(JsonElement v, int min, int max) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= min && n <= max ? null : $"must be a whole number from {min} to {max}";
}
