using System.Net.Http.Json;
using Serilog;

namespace HSKaraoke.Player.Playback;

/// <summary>
/// Tells Home Assistant whether a song is playing, via the webhook URL from the server settings.
/// Body: <c>{"state":"playing"|"idle","source":"hs-karaoke"}</c> (same as v3.4, so existing
/// automations keep working). One request at a time, at most one attempt per 5 s, and a state is
/// only considered sent once Home Assistant accepted it.
/// </summary>
internal sealed class HomeAssistantNotifier(HttpClient http, TimeProvider clock)
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);
    private static readonly ILogger Log = Serilog.Log.ForContext<HomeAssistantNotifier>();

    private Uri? _url;
    private LightsState? _sent;
    private Task? _inFlight;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;

    public Uri? WebhookUrl
    {
        get => _url;
        set
        {
            if (_url == value) return;
            _url = value;
            _sent = null;   // a new target hasn't heard anything yet
        }
    }

    public LightsState? LastSent => _sent;

    /// <summary>Call every tick with the desired state. Returns the request started, if any (for tests).</summary>
    public Task? Update(LightsState? desired)
    {
        if (_url is null || desired is null || desired == _sent) return null;
        if (_inFlight is { IsCompleted: false }) return null;
        var now = clock.GetUtcNow();
        if (now - _lastAttempt < MinInterval) return null;
        _lastAttempt = now;
        return _inFlight = SendAsync(_url, desired.Value);
    }

    private async Task SendAsync(Uri url, LightsState state)
    {
        var value = state == LightsState.Playing ? "playing" : "idle";
        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            using var r = await http.PostAsJsonAsync(url, new { state = value, source = "hs-karaoke" }, cts.Token);
            r.EnsureSuccessStatusCode();
            if (url == _url) _sent = state;
            Log.Information("Home Assistant lights: {State}", value);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Warning("Home Assistant webhook ({State}) failed: {Error}", value, ex.Message);
        }
    }
}
