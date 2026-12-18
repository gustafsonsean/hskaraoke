using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;

namespace HSKaraoke.Player.Server;

internal sealed record ArtistDto(int Id, string NameNative, string? NameLatin, string Role);

internal sealed record SongDto(int Id, string TitleNative, string? TitleLatin, string? TitleEnglish, string? Language,
    string? Provider, int? DurationSeconds, IReadOnlyList<ArtistDto> Artists);

internal sealed record QueueEntryDto(int Id, int Position, string Status, string Nickname, SongDto Song);

internal sealed record PlayerItemDto(QueueEntryDto Item, string? MediaPath);

internal sealed record PlayerStateDto(QueueEntryDto? Playing, IReadOnlyList<QueueEntryDto> Upcoming);

internal sealed record PlayerConfigDto(string JoinUrl, string? HomeAssistantWebhookUrl, int HomeAssistantIdleSeconds);

/// <summary>The server calls the player makes. Abstracted for tests.</summary>
internal interface IPlayerServer
{
    Task<PlayerStateDto> GetStateAsync(CancellationToken ct);

    /// <summary>The playing entry, or the next one promoted to playing; null when the queue is empty.</summary>
    Task<PlayerItemDto?> NextAsync(CancellationToken ct);

    Task FinishAsync(int entryId, bool completed, CancellationToken ct);

    Task<PlayerConfigDto> GetConfigAsync(CancellationToken ct);
}

internal sealed class KaraokeServerClient(HttpClient http) : IPlayerServer
{
    /// <summary>The server pings every 20 s; this much silence means the connection is dead.</summary>
    public static readonly TimeSpan EventSilenceLimit = TimeSpan.FromSeconds(45);

    private static readonly ILogger Log = Serilog.Log.ForContext<KaraokeServerClient>();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>REST calls never hang the player: each gets this long.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    public async Task<PlayerStateDto> GetStateAsync(CancellationToken ct)
    {
        using var cts = Limit(ct);
        return await http.GetFromJsonAsync<PlayerStateDto>("api/player/state", Json, cts.Token) ?? new PlayerStateDto(null, []);
    }

    public async Task<PlayerItemDto?> NextAsync(CancellationToken ct)
    {
        using var cts = Limit(ct);
        using var r = await http.PostAsync(new Uri("api/player/next", UriKind.Relative), null, cts.Token);
        r.EnsureSuccessStatusCode();
        return r.StatusCode == HttpStatusCode.NoContent ? null : await r.Content.ReadFromJsonAsync<PlayerItemDto>(Json, cts.Token);
    }

    public async Task FinishAsync(int entryId, bool completed, CancellationToken ct)
    {
        using var cts = Limit(ct);
        using var r = await http.PostAsJsonAsync($"api/player/{entryId}/finish", new { completed }, Json, cts.Token);
        if (r.StatusCode == HttpStatusCode.NotFound) return;   // entry already gone: nothing to record
        r.EnsureSuccessStatusCode();
    }

    public async Task<PlayerConfigDto> GetConfigAsync(CancellationToken ct)
    {
        using var cts = Limit(ct);
        return await http.GetFromJsonAsync<PlayerConfigDto>("api/player/config", Json, cts.Token)
            ?? throw new InvalidOperationException("Empty player config");
    }

    private static CancellationTokenSource Limit(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        return cts;
    }

    /// <summary>
    /// Listens to /api/events until cancelled, reconnecting with backoff. <paramref name="onEvent"/>
    /// gets (type, data); <paramref name="onConnection"/> reports online/offline changes.
    /// </summary>
    public async Task RunEventsAsync(Func<string, JsonElement?, Task> onEvent, Action<bool> onConnection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onEvent);
        ArgumentNullException.ThrowIfNull(onConnection);
        var delay = TimeSpan.FromSeconds(1);
        var online = false;
        while (!ct.IsCancellationRequested)
        {
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                silence.CancelAfter(EventSilenceLimit);
                using var request = new HttpRequestMessage(HttpMethod.Get, "api/events");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, silence.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(silence.Token);
                var parser = SseParser.Create(stream, (type, bytes) => Parse(bytes));
                await foreach (var item in parser.EnumerateAsync(silence.Token))
                {
                    silence.CancelAfter(EventSilenceLimit);
                    if (!online) { online = true; onConnection(true); }
                    delay = TimeSpan.FromSeconds(1);
                    await onEvent(item.EventType, item.Data);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                Log.Debug(ex, "Event stream dropped");
            }
            if (online) { online = false; onConnection(false); }
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromSeconds(Math.Min(5, delay.TotalSeconds * 2));
        }
    }

    /// <summary>Event payloads are { type, revision, data }; handlers only need data.</summary>
    private static JsonElement? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return null;
        var root = JsonElement.Parse(bytes);
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) && d.ValueKind != JsonValueKind.Null ? d.Clone() : null;
    }
}
