using System.Text.Json;
using HSKaraoke.Player.Playback;

namespace HSKaraoke.Player.Tests;

public sealed class PlayerControllerTests : IDisposable
{
    private readonly ManualClock _clock = new();
    private readonly FakeServer _server = new();
    private readonly FakeMedia _media = new();
    private readonly HashSet<string> _missing = [];
    private readonly PlayerController _c;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PlayerControllerTests() =>
        _c = new PlayerController(_server, _media, _clock, new PlayerTimings(), path => !_missing.Contains(path));

    public void Dispose() => _c.Dispose();

    [Fact]
    public async Task Starts_idle_then_shows_the_intro_and_plays_after_it()
    {
        await _c.SyncAsync(Ct);
        Assert.Equal(PlayerPhase.Idle, _c.Snapshot.Phase);
        Assert.True(_c.Snapshot.Online);

        _server.Add(1, "밤편지");
        await _c.SyncAsync(Ct);
        Assert.Equal(PlayerPhase.Intro, _c.Snapshot.Phase);
        Assert.Equal("밤편지", _c.Snapshot.Current!.Song.TitleNative);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await _c.TickAsync(Ct);
        Assert.Empty(_media.Played);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await _c.TickAsync(Ct);
        Assert.Equal(PlayerPhase.Playing, _c.Snapshot.Phase);
        Assert.Equal(["C:/media/1.mp4"], _media.Played);
    }

    [Fact]
    public async Task Natural_end_is_reported_as_completed_and_the_next_song_follows()
    {
        _server.Add(1, "One");
        _server.Add(2, "Two", "Bob");
        await PlayFirstAsync();

        await _c.OnMediaEndedAsync(Ct);

        Assert.Equal([(1, true)], _server.Finished);
        Assert.Equal(PlayerPhase.Intro, _c.Snapshot.Phase);
        Assert.Equal(2, _c.Snapshot.Current!.Id);
    }

    [Fact]
    public async Task Song_skipped_from_a_phone_stops_playback()
    {
        _server.Add(1, "One");
        await PlayFirstAsync();

        _server.Playing = null;   // a guest skipped it on the server
        await _c.SyncAsync(Ct);

        Assert.Equal(1, _media.Stops);
        Assert.Equal(PlayerPhase.Idle, _c.Snapshot.Phase);
        Assert.Empty(_server.Finished);   // the server already ended it
    }

    [Fact]
    public async Task Keyboard_skip_reports_an_incomplete_play()
    {
        _server.Add(1, "One");
        await PlayFirstAsync();

        await _c.SkipAsync(Ct);

        Assert.Equal([(1, false)], _server.Finished);
        Assert.Equal(PlayerPhase.Idle, _c.Snapshot.Phase);
    }

    [Fact]
    public async Task Up_next_banner_appears_in_the_last_20_seconds_when_someone_is_waiting()
    {
        _server.Add(1, "One");
        _server.Add(2, "Two", "Bob");
        await PlayFirstAsync();
        await _c.SyncAsync(Ct);   // learn about the upcoming entry

        _media.Position = TimeSpan.FromSeconds(150);
        await TickAsync();
        Assert.Equal(BannerKind.None, _c.Snapshot.BannerKind);

        _media.Position = TimeSpan.FromSeconds(165);
        await TickAsync();
        Assert.Equal(BannerKind.UpNext, _c.Snapshot.BannerKind);
        Assert.Equal("UP NEXT   Two  ·  Bob", _c.Snapshot.Banner);

        await _c.OnMediaEndedAsync(Ct);
        Assert.Equal(BannerKind.None, _c.Snapshot.BannerKind);
    }

    [Fact]
    public async Task Missing_video_shows_an_error_and_moves_on()
    {
        _server.Add(1, "Broken", path: "C:/media/missing.mp4");
        _server.Add(2, "Fine");
        _missing.Add("C:/media/missing.mp4");
        await _c.SyncAsync(Ct);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await _c.TickAsync(Ct);

        Assert.Empty(_media.Played);
        Assert.Equal([(1, false)], _server.Finished);
        Assert.Equal(BannerKind.Error, _c.Snapshot.BannerKind);
        Assert.Contains("Broken", _c.Snapshot.Banner, StringComparison.Ordinal);
        Assert.Equal(2, _c.Snapshot.Current!.Id);

        _clock.Advance(TimeSpan.FromSeconds(7));
        await _c.TickAsync(Ct);
        Assert.Equal(BannerKind.None, _c.Snapshot.BannerKind);
    }

    [Fact]
    public async Task Playback_errors_and_stalls_count_as_failed_plays()
    {
        _server.Add(1, "Decoder error");
        _server.Add(2, "Stalls");
        await PlayFirstAsync();
        await _c.OnMediaErrorAsync("unsupported codec", Ct);
        Assert.Equal([(1, false)], _server.Finished);

        _clock.Advance(TimeSpan.FromSeconds(2));
        await _c.TickAsync(Ct);
        Assert.Equal(PlayerPhase.Playing, _c.Snapshot.Phase);
        // Position never moves for 20 s.
        for (var i = 0; i < 22; i++) await TickAsync();
        Assert.Equal([(1, false), (2, false)], _server.Finished);
    }

    [Fact]
    public async Task Pausing_does_not_trip_the_stall_watchdog()
    {
        _server.Add(1, "One");
        await PlayFirstAsync();
        _c.TogglePause();
        Assert.True(_c.Snapshot.Paused);

        for (var i = 0; i < 40; i++) await TickAsync();

        Assert.Empty(_server.Finished);
        Assert.Equal(PlayerPhase.Playing, _c.Snapshot.Phase);
    }

    [Fact]
    public async Task Server_outage_does_not_interrupt_the_song_and_its_end_is_reported_later()
    {
        _server.Add(1, "One");
        _server.Add(2, "Two");
        await PlayFirstAsync();

        _server.Offline = true;
        await _c.SyncAsync(Ct);
        Assert.False(_c.Snapshot.Online);
        Assert.Equal(PlayerPhase.Playing, _c.Snapshot.Phase);
        Assert.Equal(0, _media.Stops);

        await _c.OnMediaEndedAsync(Ct);   // finish fails: remembered
        Assert.Empty(_server.Finished);
        Assert.Equal(PlayerPhase.Idle, _c.Snapshot.Phase);

        _server.Offline = false;
        await _c.SyncAsync(Ct);   // retries the finish first, so entry 1 is never replayed
        Assert.Equal([(1, true)], _server.Finished);
        Assert.Equal(2, _c.Snapshot.Current!.Id);
    }

    [Fact]
    public async Task An_entry_finished_locally_is_reported_again_instead_of_replayed()
    {
        _server.Add(1, "One");
        await PlayFirstAsync();
        _server.FinishFails = true;
        await _c.OnMediaEndedAsync(Ct);
        _server.FinishFails = false;

        // The server still thinks entry 1 is playing; asking for the next song must not restart it.
        await _c.SyncAsync(Ct);

        Assert.Single(_media.Played);
        Assert.Equal([(1, true)], _server.Finished);
        Assert.Equal(PlayerPhase.Idle, _c.Snapshot.Phase);
    }

    [Fact]
    public async Task Queue_added_events_show_a_toast_for_four_seconds()
    {
        await _c.SyncAsync(Ct);
        using var data = JsonDocument.Parse("""{"id":5,"nickname":"Bob","title":"Dynamite","next":false}""");

        await _c.OnServerEventAsync("queue-added", data.RootElement, Ct);
        Assert.Equal("♪ ADDED  Dynamite  ·  Bob", _c.Snapshot.Toast);

        _clock.Advance(TimeSpan.FromSeconds(4));
        await _c.TickAsync(Ct);
        Assert.Null(_c.Snapshot.Toast);
    }

    [Fact]
    public async Task Lights_follow_playback_and_go_idle_after_the_delay()
    {
        var delay = TimeSpan.FromSeconds(15);
        await _c.SyncAsync(Ct);
        Assert.Null(_c.DesiredLights(delay));
        _clock.Advance(delay);
        Assert.Equal(LightsState.Idle, _c.DesiredLights(delay));

        _server.Add(1, "One");
        await _c.SyncAsync(Ct);
        Assert.Equal(LightsState.Playing, _c.DesiredLights(delay));   // intro counts as playing

        await _c.OnMediaEndedAsync(Ct);   // not playing yet: ignored
        _clock.Advance(TimeSpan.FromSeconds(2));
        await _c.TickAsync(Ct);
        await _c.OnMediaEndedAsync(Ct);
        Assert.Null(_c.DesiredLights(delay));   // between songs: hold the scene
        _clock.Advance(delay);
        Assert.Equal(LightsState.Idle, _c.DesiredLights(delay));
    }

    private async Task PlayFirstAsync()
    {
        await _c.SyncAsync(Ct);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await _c.TickAsync(Ct);
        Assert.Equal(PlayerPhase.Playing, _c.Snapshot.Phase);
    }

    private Task TickAsync()
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        return _c.TickAsync(Ct);
    }
}
