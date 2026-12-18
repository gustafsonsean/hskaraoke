using System.Text.Json;
using HSKaraoke.Player.Server;
using Serilog;

namespace HSKaraoke.Player.Playback;

internal enum PlayerPhase
{
    /// <summary>Waiting for the first contact with the server.</summary>
    Starting,
    Idle,
    /// <summary>Asking the server for the next song.</summary>
    Requesting,
    /// <summary>"Next up" card before the video starts.</summary>
    Intro,
    Playing,
    /// <summary>Reporting the end of a song.</summary>
    Finishing,
}

internal enum LightsState
{
    Playing,
    Idle,
}

internal enum BannerKind
{
    None,
    UpNext,
    Error,
}

/// <summary>Everything the screen shows. Immutable; replaced on every change.</summary>
internal sealed record PlayerSnapshot(
    PlayerPhase Phase,
    QueueEntryDto? Current,
    IReadOnlyList<QueueEntryDto> Upcoming,
    BannerKind BannerKind,
    string? Banner,
    string? Toast,
    bool Online,
    string? JoinUrl,
    bool Paused);

/// <summary>The video engine as the controller sees it.</summary>
internal interface IMediaEngine
{
    void Play(string path);
    void Stop();
    void TogglePause();
    bool IsPaused { get; }
    TimeSpan? Position { get; }
    TimeSpan? Duration { get; }
}

internal sealed record PlayerTimings
{
    public TimeSpan Intro { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan UpNextBefore { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan Toast { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan ErrorBanner { get; init; } = TimeSpan.FromSeconds(6);
    public TimeSpan FinishRetry { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>No playback progress for this long (while not paused) counts as a failure.</summary>
    public TimeSpan Stall { get; init; } = TimeSpan.FromSeconds(20);
}

/// <summary>
/// The player's state machine: idle → requesting → intro → playing → finishing → idle.
/// Driven by server state/events, a UI timer (<see cref="TickAsync"/>) and media callbacks.
/// All methods must be called from one thread (the UI thread); a gate keeps async steps from interleaving.
///
/// Rules:
/// - Only a natural end of the video is reported as completed.
/// - If the server says the current entry is no longer playing (skipped/removed by a phone), stop.
/// - Songs play from local disk, so a server outage never interrupts a song; finishes are retried
///   until the server accepts them, and an entry finished locally is never replayed.
/// </summary>
internal sealed class PlayerController : IDisposable
{
    private const int RememberFinished = 64;
    private static readonly ILogger Log = Serilog.Log.ForContext<PlayerController>();

    private readonly IPlayerServer _server;
    private readonly IMediaEngine _media;
    private readonly TimeProvider _clock;
    private readonly PlayerTimings _t;
    private readonly Func<string, bool> _fileExists;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Entries this player has finished (id → completed), and finishes the server hasn't accepted yet.
    private readonly Dictionary<int, bool> _finished = [];
    private readonly Queue<int> _finishedOrder = new();
    private readonly Dictionary<int, bool> _pendingFinish = [];

    private PlayerPhase _phase = PlayerPhase.Starting;
    private QueueEntryDto? _current;
    private string? _mediaPath;
    private IReadOnlyList<QueueEntryDto> _upcoming = [];
    private BannerKind _bannerKind;
    private string? _banner;
    private DateTimeOffset _bannerUntil;
    private string? _toast;
    private DateTimeOffset _toastUntil;
    private bool _online;
    private string? _joinUrl;
    private DateTimeOffset _phaseSince;
    private DateTimeOffset _introEndsAt;
    private DateTimeOffset _nextFinishRetry;
    private TimeSpan? _lastPosition;
    private DateTimeOffset _lastProgressAt;

    public PlayerController(IPlayerServer server, IMediaEngine media, TimeProvider clock, PlayerTimings? timings = null, Func<string, bool>? fileExists = null)
    {
        _server = server;
        _media = media;
        _clock = clock;
        _t = timings ?? new PlayerTimings();
        _fileExists = fileExists ?? File.Exists;
        _phaseSince = Now;
        Snapshot = Build();
    }

    public PlayerSnapshot Snapshot { get; private set; }

    public event Action<PlayerSnapshot>? Changed;

    /// <summary>Lights the Home Assistant webhook should show; null until the first idle period ends.</summary>
    public LightsState? DesiredLights(TimeSpan idleDelay) => _phase switch
    {
        PlayerPhase.Intro or PlayerPhase.Playing or PlayerPhase.Finishing => LightsState.Playing,
        PlayerPhase.Requesting when _current is not null => LightsState.Playing,
        _ => Now - _phaseSince >= idleDelay ? LightsState.Idle : null,
    };

    private DateTimeOffset Now => _clock.GetUtcNow();

    public void Dispose() => _gate.Dispose();

    public void SetJoinUrl(string? url)
    {
        _joinUrl = url;
        Publish();
    }

    public void SetOnline(bool online)
    {
        if (_online == online) return;
        _online = online;
        Log.Information(online ? "Server connected" : "Server connection lost");
        Publish();
    }

    /// <summary>Reconciles with the server's view of the queue (on events and every few seconds).</summary>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            PlayerStateDto state;
            try { state = await _server.GetStateAsync(ct); }
            catch (Exception ex) when (IsTransient(ex))
            {
                SetOnline(false);
                if (_phase == PlayerPhase.Starting) GoIdle();
                return;
            }
            SetOnline(true);
            _upcoming = state.Upcoming;
            await RetryPendingFinishesAsync(ct);

            if (_current is not null && _phase is PlayerPhase.Intro or PlayerPhase.Playing
                && (state.Playing is null || state.Playing.Id != _current.Id))
            {
                Log.Information("Entry {Id} {Title} was stopped from the queue", _current.Id, _current.Song.TitleNative);
                _media.Stop();
                GoIdle();
            }
            if (_phase == PlayerPhase.Starting) GoIdle();
            if (_phase == PlayerPhase.Idle && (state.Playing is not null || state.Upcoming.Count > 0))
                await RequestNextCoreAsync(ct);
            Publish();
        }
        finally { _gate.Release(); }
    }

    /// <summary>A live event from the server. Every event triggers a sync.</summary>
    public async Task OnServerEventAsync(string type, JsonElement? data, CancellationToken ct = default)
    {
        if (type == "queue-added" && data is { } d)
        {
            var title = d.TryGetProperty("title", out var t) ? t.GetString() : null;
            var who = d.TryGetProperty("nickname", out var n) ? n.GetString() : null;
            var next = d.TryGetProperty("next", out var x) && x.ValueKind == JsonValueKind.True;
            ShowToast($"♪ {(next ? "UP NEXT" : "ADDED")}  {title}  ·  {who}");
        }
        if (type == "ping") return;
        await SyncAsync(ct);
    }

    /// <summary>Called every ~250 ms by the UI.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return;   // something else is in progress; try next tick
        try
        {
            var now = Now;
            var changed = false;

            if (_toast is not null && now >= _toastUntil) { _toast = null; changed = true; }
            if (_bannerKind == BannerKind.Error && now >= _bannerUntil) { ClearBanner(); changed = true; }

            if (_phase == PlayerPhase.Intro && now >= _introEndsAt) { await StartVideoAsync(ct); changed = true; }

            if (_phase == PlayerPhase.Playing)
            {
                changed |= UpdateUpNext();
                changed |= await CheckStallAsync(now, ct);
            }

            if (_pendingFinish.Count > 0 && now >= _nextFinishRetry) await RetryPendingFinishesAsync(ct);

            if (changed) Publish();
        }
        finally { _gate.Release(); }
    }

    /// <summary>mpv reached the natural end of the file.</summary>
    public async Task OnMediaEndedAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_phase != PlayerPhase.Playing || _current is null) return;
            Log.Information("Finished {Id} {Title}", _current.Id, _current.Song.TitleNative);
            await FinishCurrentAsync(completed: true, ct);
            await RequestNextCoreAsync(ct);
            Publish();
        }
        finally { _gate.Release(); }
    }

    /// <summary>mpv could not play the file.</summary>
    public async Task OnMediaErrorAsync(string? message, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_phase != PlayerPhase.Playing || _current is null) return;
            await FailCurrentAsync($"Couldn't play {_current.Song.TitleNative}. Skipping.", message, ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Skip key on the PC.</summary>
    public async Task SkipAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_current is null || _phase is not (PlayerPhase.Intro or PlayerPhase.Playing)) return;
            Log.Information("Skipped {Id} {Title} from the keyboard", _current.Id, _current.Song.TitleNative);
            _media.Stop();
            await FinishCurrentAsync(completed: false, ct);
            await RequestNextCoreAsync(ct);
            Publish();
        }
        finally { _gate.Release(); }
    }

    public void TogglePause()
    {
        if (_phase != PlayerPhase.Playing) return;
        _media.TogglePause();
        _lastProgressAt = Now;
        Publish();
    }

    // ---- internals (caller holds the gate) ------------------------------------------------------

    private async Task RequestNextCoreAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            SetPhase(PlayerPhase.Requesting);
            PlayerItemDto? item;
            try { item = await _server.NextAsync(ct); }
            catch (Exception ex) when (IsTransient(ex))
            {
                SetOnline(false);
                GoIdle();
                return;
            }
            if (item is null) { GoIdle(); return; }

            // The server still has an entry we already finished (it missed our report): report again.
            if (_finished.TryGetValue(item.Item.Id, out var completed))
            {
                await TryFinishAsync(item.Item.Id, completed, ct);
                continue;
            }
            StartIntro(item);
            return;
        }
        GoIdle();
    }

    private void StartIntro(PlayerItemDto item)
    {
        _current = item.Item;
        _mediaPath = item.MediaPath;
        _introEndsAt = Now + _t.Intro;
        if (_bannerKind == BannerKind.UpNext) ClearBanner();
        SetPhase(PlayerPhase.Intro);
        Log.Information("Next up {Id} {Title} for {Nickname}", _current.Id, _current.Song.TitleNative, _current.Nickname);
    }

    private async Task StartVideoAsync(CancellationToken ct)
    {
        if (_current is null) { GoIdle(); return; }
        if (string.IsNullOrEmpty(_mediaPath) || !_fileExists(_mediaPath))
        {
            await FailCurrentAsync($"The video for {_current.Song.TitleNative} is missing. Skipping.", "file not found", ct);
            return;
        }
        _media.Play(_mediaPath);
        _lastPosition = null;
        _lastProgressAt = Now;
        SetPhase(PlayerPhase.Playing);
    }

    private bool UpdateUpNext()
    {
        if (_bannerKind == BannerKind.Error) return false;
        var remaining = _media.Duration - _media.Position;
        var next = _upcoming.Count > 0 ? _upcoming[0] : null;
        if (next is not null && remaining is { } r && r > TimeSpan.Zero && r <= _t.UpNextBefore)
        {
            var text = $"UP NEXT   {next.Song.TitleNative}  ·  {next.Nickname}";
            if (_banner == text) return false;
            _bannerKind = BannerKind.UpNext;
            _banner = text;
            return true;
        }
        if (_bannerKind == BannerKind.UpNext) { ClearBanner(); return true; }
        return false;
    }

    private async Task<bool> CheckStallAsync(DateTimeOffset now, CancellationToken ct)
    {
        var position = _media.Position;
        if (_media.IsPaused || position != _lastPosition)
        {
            _lastPosition = position;
            _lastProgressAt = now;
            return false;
        }
        if (now - _lastProgressAt < _t.Stall) return false;
        await FailCurrentAsync($"{_current?.Song.TitleNative} stopped playing. Skipping.", "no progress", ct);
        return true;
    }

    private async Task FailCurrentAsync(string banner, string? detail, CancellationToken ct)
    {
        Log.Warning("Playback failed for {Id} {Path}: {Detail}", _current?.Id, _mediaPath, detail);
        _media.Stop();
        _bannerKind = BannerKind.Error;
        _banner = banner;
        _bannerUntil = Now + _t.ErrorBanner;
        await FinishCurrentAsync(completed: false, ct);
        await RequestNextCoreAsync(ct);
        Publish();
    }

    private async Task FinishCurrentAsync(bool completed, CancellationToken ct)
    {
        if (_current is null) return;
        var id = _current.Id;
        SetPhase(PlayerPhase.Finishing);
        Remember(id, completed);
        await TryFinishAsync(id, completed, ct);
        GoIdle();
    }

    private async Task TryFinishAsync(int id, bool completed, CancellationToken ct)
    {
        try
        {
            await _server.FinishAsync(id, completed, ct);
            _pendingFinish.Remove(id);
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            Log.Warning("Could not report the end of entry {Id}; will retry", id);
            SetOnline(false);
            _pendingFinish[id] = completed;
            _nextFinishRetry = Now + _t.FinishRetry;
        }
    }

    private async Task RetryPendingFinishesAsync(CancellationToken ct)
    {
        foreach (var (id, completed) in _pendingFinish.ToList()) await TryFinishAsync(id, completed, ct);
    }

    private void Remember(int id, bool completed)
    {
        if (_finished.TryAdd(id, completed)) _finishedOrder.Enqueue(id);
        while (_finishedOrder.Count > RememberFinished) _finished.Remove(_finishedOrder.Dequeue());
    }

    private void GoIdle()
    {
        _current = null;
        _mediaPath = null;
        if (_bannerKind == BannerKind.UpNext) ClearBanner();
        SetPhase(PlayerPhase.Idle);
    }

    private void SetPhase(PlayerPhase phase)
    {
        if (_phase == phase) return;
        // Requesting is a blip between songs: don't restart the idle timer (lights) for it.
        if (!(phase == PlayerPhase.Idle && _phase == PlayerPhase.Requesting && _current is null)) _phaseSince = Now;
        _phase = phase;
        Publish();
    }

    private void ShowToast(string text)
    {
        _toast = text;
        _toastUntil = Now + _t.Toast;
        Publish();
    }

    private void ClearBanner()
    {
        _bannerKind = BannerKind.None;
        _banner = null;
    }

    private void Publish()
    {
        var s = Build();
        if (s == Snapshot) return;
        Snapshot = s;
        Changed?.Invoke(s);
    }

    private PlayerSnapshot Build() =>
        new(_phase, _current, _upcoming, _bannerKind, _banner, _toast, _online, _joinUrl, _phase == PlayerPhase.Playing && _media.IsPaused);

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or IOException or JsonException;
}
