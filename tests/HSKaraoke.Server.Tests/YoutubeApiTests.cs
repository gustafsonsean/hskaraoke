using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HSKaraoke.Server.Tests;

/// <summary>Guest YouTube search + add, and admin song deletion, with YouTube and the download tools faked.</summary>
public sealed class YoutubeApiTests : IAsyncDisposable
{
    private const string Good1 = "GOODVIDEO01", Good2 = "GOODVIDEO02", TooLong = "LONGVIDEO01", Private = "PRIVVIDEO01", Live = "LIVEVIDEO01";
    private const string Pasted = "PASTEDVID01", Broken = "BROKENVID01";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hsk-server-tests", Guid.NewGuid().ToString("N"));
    private readonly string _password = "test-" + Guid.NewGuid().ToString("N"); // throwaway, per test run
    private readonly FakeSearch _search = new();
    private readonly WebApplicationFactory<Program> _factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public YoutubeApiTests() =>
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("HSKaraoke:DataDir", _dataDir)
            .ConfigureServices(s =>
            {
                s.AddSingleton<IStartupFilter, LocalOnly>();
                s.RemoveAll<IYoutubeSearch>();
                s.RemoveAll<IYoutubeLister>();
                s.RemoveAll<IMediaTools>();
                s.AddSingleton<IYoutubeSearch>(_search);
                s.AddSingleton<IYoutubeLister>(new FakeLister(_search));
                s.AddSingleton<IMediaTools, FakeTools>();
                s.UseFakeVideoStats();
            }));

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); }
        catch (IOException) { /* log file may still be closing */ }
        catch (UnauthorizedAccessException) { /* same */ }
    }

    [Fact]
    public async Task Guest_search_adds_karaoke_and_keeps_only_suitable_videos()
    {
        using var guest = _factory.CreateClient();
        var hits = await Json(await guest.GetAsync(new Uri("/api/youtube/search?q=Wicked%20Defying%20gravbitty", UriKind.Relative), Ct));

        Assert.Equal("Wicked Defying gravbitty karaoke", _search.LastQuery);
        Assert.Equal([Good1, Good2, Broken], hits.EnumerateArray().Select(h => h.GetProperty("videoId").GetString()));
        Assert.Equal("https://i.ytimg.com/vi/GOODVIDEO01/hqdefault.jpg", hits[0].GetProperty("thumbnail").GetString());
        Assert.Equal(JsonValueKind.Null, hits[0].GetProperty("songId").ValueKind);

        // "karaoke" isn't added twice, and the same search is answered from the cache.
        await guest.GetAsync(new Uri("/api/youtube/search?q=defying+gravity+KARAOKE", UriKind.Relative), Ct);
        Assert.Equal("defying gravity KARAOKE", _search.LastQuery);
        var calls = _search.Calls;
        await guest.GetAsync(new Uri("/api/youtube/search?q=defying+gravity+KARAOKE", UriKind.Relative), Ct);
        Assert.Equal(calls, _search.Calls);

        Assert.Equal(HttpStatusCode.BadRequest, (await guest.GetAsync(new Uri("/api/youtube/search?q=a", UriKind.Relative), Ct)).StatusCode);
    }

    [Fact]
    public async Task Guest_adds_a_search_hit_it_downloads_and_shows_up()
    {
        using var guest = _factory.CreateClient();
        using var events = await guest.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/events"), HttpCompletionOption.ResponseHeadersRead, Ct);
        using var reader = new StreamReader(await events.Content.ReadAsStreamAsync(Ct));
        Assert.Equal("hello", (await NextEventAsync(reader)).Type);

        await guest.GetAsync(new Uri("/api/youtube/search?q=defying+gravity", UriKind.Relative), Ct);
        var add = await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = Good1, nickname = "Elphaba" }, Ct);
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var added = await Json(add);
        var songId = added.GetProperty("songId").GetInt32();
        Assert.True(added.GetProperty("added").GetBoolean());
        Assert.False(added.GetProperty("playable").GetBoolean());
        Assert.Equal(0, _search.ListCalls);   // details came from the search, not a second YouTube call

        // The pipeline downloads it and tells every phone.
        (string? Type, string? Data) e;
        do e = await NextEventAsync(reader); while (e.Type is not null and not "song-media");
        Assert.Equal("song-media", e.Type);
        var payload = JsonElement.Parse(e.Data!).GetProperty("data");
        Assert.Equal(songId, payload.GetProperty("songId").GetInt32());
        Assert.True(payload.GetProperty("ready").GetBoolean());

        var song = await Json(await guest.GetAsync(new Uri($"/api/songs/{songId}", UriKind.Relative), Ct));
        Assert.True(song.GetProperty("playable").GetBoolean());
        Assert.Equal("Defying Gravity", song.GetProperty("titleNative").GetString());

        // Adding again returns the same song; search marks it as in the library.
        var again = await Json(await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = Good1 }, Ct));
        Assert.Equal(songId, again.GetProperty("songId").GetInt32());
        Assert.False(again.GetProperty("added").GetBoolean());
        Assert.True(again.GetProperty("playable").GetBoolean());
        var hits = await Json(await guest.GetAsync(new Uri("/api/youtube/search?q=defying+gravity", UriKind.Relative), Ct));
        Assert.Equal(songId, hits[0].GetProperty("songId").GetInt32());
        Assert.True(hits[0].GetProperty("playable").GetBoolean());

        // The host sees where it came from in the import history.
        using var admin = await AdminAsync();
        var jobs = await Json(await admin.GetAsync(new Uri("/api/admin/imports", UriKind.Relative), Ct));
        Assert.Equal("Added from a phone by Elphaba", jobs[0].GetProperty("title").GetString());
    }

    [Fact]
    public async Task Guest_can_paste_a_link_but_not_add_unsuitable_videos()
    {
        using var guest = _factory.CreateClient();
        var pasted = await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = $"https://youtu.be/{Pasted}?si=x" }, Ct);
        Assert.Equal(HttpStatusCode.Created, pasted.StatusCode);
        Assert.Equal(1, _search.ListCalls);

        Assert.Equal(HttpStatusCode.BadRequest, (await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = TooLong }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = "not a video" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = "https://www.youtube.com/playlist?list=PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Host_can_turn_it_off_for_guests()
    {
        using var admin = await AdminAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object> { ["guests.can_add_youtube"] = false }, Ct)).StatusCode);

        using var guest = _factory.CreateClient();
        Assert.False((await Json(await guest.GetAsync(new Uri("/api/me", UriKind.Relative), Ct))).GetProperty("canAddYoutube").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync(new Uri("/api/youtube/search?q=defying+gravity", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = Good1 }, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(new Uri("/api/youtube/search?q=defying+gravity", UriKind.Relative), Ct)).StatusCode);
    }

    [Fact]
    public async Task Searches_are_rate_limited_per_phone()
    {
        using var guest = _factory.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
            codes.Add((await guest.GetAsync(new Uri($"/api/youtube/search?q=song+{i}", UriKind.Relative), Ct)).StatusCode);
        Assert.All(codes.Take(10), c => Assert.Equal(HttpStatusCode.OK, c));
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[10]);
    }

    [Fact]
    public async Task Host_deletes_songs_and_failed_downloads()
    {
        using var guest = _factory.CreateClient();
        await guest.GetAsync(new Uri("/api/youtube/search?q=defying+gravity", UriKind.Relative), Ct);
        var keep = (await Json(await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = Good1 }, Ct))).GetProperty("songId").GetInt32();
        var drop = (await Json(await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = Good2 }, Ct))).GetProperty("songId").GetInt32();
        var broken = (await Json(await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = Broken }, Ct))).GetProperty("songId").GetInt32();

        using var admin = await AdminAsync();
        await WaitForAsync(async () =>
        {
            var songs = await Json(await admin.GetAsync(new Uri("/api/admin/songs", UriKind.Relative), Ct));
            return songs.EnumerateArray().All(s => s.GetProperty("mediaStatus").GetString() is "ready" or "failed");
        });

        // Guests don't see the failed one.
        var visible = await Json(await guest.GetAsync(new Uri("/api/songs", UriKind.Relative), Ct));
        Assert.DoesNotContain(visible.EnumerateArray(), s => s.GetProperty("id").GetInt32() == broken);

        // Queued songs can be deleted (the entry goes too); the file is removed.
        var reserved = await guest.PostAsJsonAsync("/api/queue", new { songId = drop, nickname = "Glinda", next = false }, Ct);
        Assert.Equal(HttpStatusCode.Created, reserved.StatusCode);
        var file = Path.Combine(_dataDir, "media", "youtube", Good2 + ".mp4");
        Assert.True(File.Exists(file));

        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.DeleteAsync(new Uri($"/api/admin/songs/{drop}", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(new Uri($"/api/admin/songs/{drop}", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync(new Uri($"/api/admin/songs/{drop}", UriKind.Relative), Ct)).StatusCode);
        Assert.False(File.Exists(file));
        Assert.Equal(0, (await Json(await guest.GetAsync(new Uri("/api/queue", UriKind.Relative), Ct))).GetArrayLength());

        var removed = await Json(await admin.PostAsync(new Uri("/api/admin/songs/delete-failed", UriKind.Relative), null, Ct));
        Assert.Equal(1, removed.GetProperty("deleted").GetInt32());
        var left = await Json(await admin.GetAsync(new Uri("/api/admin/songs", UriKind.Relative), Ct));
        Assert.Equal([keep], left.EnumerateArray().Select(s => s.GetProperty("id").GetInt32()));

        // A deleted video can be added again.
        Assert.Equal(HttpStatusCode.Created, (await guest.PostAsJsonAsync("/api/youtube/add", new { videoId = Good2 }, Ct)).StatusCode);
    }

    private async Task<HttpClient> AdminAsync()
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(LocalOnly.Header, "1");
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/admin/setup", new { password = _password }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/admin/login", new { password = _password }, Ct)).StatusCode);
        return c;
    }

    private static async Task WaitForAsync(Func<Task<bool>> probe)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await probe()) return;
            await Task.Delay(100, Ct);
        }
        throw new TimeoutException("condition not reached in 10 s");
    }

    private static async Task<(string? Type, string? Data)> NextEventAsync(StreamReader reader)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string? type = null;
        try
        {
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.StartsWith("event: ", StringComparison.Ordinal)) type = line["event: ".Length..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal) && type is not null) return (type, line["data: ".Length..]);
            }
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested) { }
        return (null, null);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonElement.Parse(await r.Content.ReadAsStringAsync(Ct));

    private static ListedVideo Video(string id, string title, int? seconds, bool unavailable = false) =>
        new(id, title, "Sing King", "UCsingking", seconds, 5000, unavailable);

    private sealed class FakeSearch : IYoutubeSearch
    {
        public string? LastQuery { get; private set; }
        public int Calls { get; private set; }
        public int ListCalls { get; set; }

        public Task<IReadOnlyList<ListedVideo>> SearchAsync(string query, int count, CancellationToken ct)
        {
            LastQuery = query;
            Calls++;
            return Task.FromResult<IReadOnlyList<ListedVideo>>(
            [
                Video(Good1, "Wicked - Defying Gravity (Karaoke Version)", 340),
                Video(TooLong, "Wicked full soundtrack karaoke", 7200),
                Video(Private, "[Private video]", 300, unavailable: true),
                Video(Live, "Karaoke live stream", null),
                Video(Good2, "Defying Gravity - Wicked (Piano Karaoke)", 330),
                Video(Broken, "Defying Gravity (Lower Key)", 320),
            ]);
        }
    }

    /// <summary>Single-video lookups (pasted links); counts calls through the shared search fake.</summary>
    private sealed class FakeLister(FakeSearch counter) : IYoutubeLister
    {
        public Task<Listing> ListAsync(YoutubeSource source, CancellationToken ct)
        {
            var v = source.Id switch
            {
                Pasted => Video(Pasted, "Popular (Karaoke Version)", 220),
                TooLong => Video(TooLong, "Wicked full soundtrack karaoke", 7200),
                Broken => Video(Broken, "Defying Gravity (Lower Key)", 320),
                _ => Video(source.Id, "Some song", 200),
            };
            counter.ListCalls++;
            return Task.FromResult(new Listing(v.Title, v.ChannelName, v.ChannelId, [v]));
        }
    }

    private sealed class FakeTools : IMediaTools
    {
        public async Task<DownloadResult> DownloadAsync(string videoId, string mediaDir, string infoDir, Action<double> onProgress, CancellationToken ct)
        {
            if (videoId == Broken) throw new InvalidOperationException("ERROR: Video unavailable");
            Directory.CreateDirectory(mediaDir);
            onProgress(100);
            var file = Path.Combine(mediaDir, videoId + ".mp4");
            await File.WriteAllTextAsync(file, "fake", ct);
            return new DownloadResult(file, null);
        }

        public Task<MediaProbe> ProbeAsync(string file, CancellationToken ct) => Task.FromResult(new MediaProbe(true, true, 200, "mp4", "h264", "aac", 720));

        public Task<double?> MeasureLoudnessAsync(string file, CancellationToken ct) => Task.FromResult<double?>(-10.0);
    }

    /// <summary>Requests with the header come from 127.0.0.1 (TestServer has no remote address).</summary>
    private sealed class LocalOnly : IStartupFilter
    {
        public const string Header = "X-Test-Local";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nxt) =>
            {
                if (http.Request.Headers.ContainsKey(Header)) http.Connection.RemoteIpAddress = IPAddress.Loopback;
                return nxt(http);
            });
            next(app);
        };
    }
}
