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

/// <summary>Import → review → commit → background download, with yt-dlp/ffmpeg replaced by fakes.</summary>
public sealed class AdminApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hsk-server-tests", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _password = "test-" + Guid.NewGuid().ToString("N"); // throwaway, per test run

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Listing Playlist = new("Party list", "Some Karaoke", "UCsome",
    [
        new("AAAAAAAAAA1", "IU - Through the Night", "Some Karaoke", "UCsome", 254, 1234, false),
        new("AAAAAAAAAA2", "BTS - Dynamite", "Some Karaoke", "UCsome", 199, 999, false),
    ]);

    public AdminApiTests() =>
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("HSKaraoke:DataDir", _dataDir)
            .ConfigureServices(s =>
            {
                s.AddSingleton<IStartupFilter, LocalOnly>();
                s.RemoveAll<IYoutubeLister>();
                s.RemoveAll<IMediaTools>();
                s.AddSingleton<IYoutubeLister>(new FakeLister(Playlist));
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

    private async Task<HttpClient> AdminAsync()
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(LocalOnly.Header, "1");
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/admin/setup", new { password = _password }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/admin/login", new { password = _password }, Ct)).StatusCode);
        return c;
    }

    [Fact]
    public async Task Admin_endpoints_require_login()
    {
        using var anon = _factory.CreateClient();
        foreach (var url in new[] { "/api/admin/imports", "/api/admin/songs", "/api/admin/pipeline", "/api/admin/providers", "/api/admin/events" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(new Uri(url, UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/admin/imports", new { url = "PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Playlist_import_review_commit_and_download()
    {
        using var admin = await AdminAsync();

        var bad = await admin.PostAsJsonAsync("/api/admin/imports", new { url = "https://example.com/watch?v=AAAAAAAAAA1" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var created = await admin.PostAsJsonAsync("/api/admin/imports", new { url = "https://www.youtube.com/playlist?list=PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P" }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var jobId = (await Json(created)).GetProperty("id").GetString();

        // Listing runs in the background.
        var job = await WaitForAsync(async () =>
        {
            var j = await Json(await admin.GetAsync(new Uri($"/api/admin/imports/{jobId}", UriKind.Relative), Ct));
            return j.GetProperty("job").GetProperty("status").GetString() == "awaitingReview" ? j : (JsonElement?)null;
        });
        var items = job.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("Through the Night", items[0].GetProperty("draft").GetProperty("titleNative").GetString());

        var itemId = items[1].GetProperty("id").GetInt32();
        var edit = await admin.PutAsJsonAsync($"/api/admin/imports/{jobId}/items/{itemId}", new
        {
            titleEnglish = "Dynamite",
            artists = new[] { new { nameNative = "방탄소년단", nameLatin = "BTS", role = "primary" } },
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.True((await Json(edit)).GetProperty("draft").GetProperty("edited").GetBoolean());

        var commit = await admin.PostAsync(new Uri($"/api/admin/imports/{jobId}/commit", UriKind.Relative), null, Ct);
        Assert.Equal(HttpStatusCode.OK, commit.StatusCode);
        Assert.Equal(2, (await Json(commit)).GetProperty("done").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync(new Uri($"/api/admin/imports/{jobId}/commit", UriKind.Relative), null, Ct)).StatusCode);

        // The pipeline downloads both with the fake tools.
        var songs = await WaitForAsync(async () =>
        {
            var s = await Json(await admin.GetAsync(new Uri("/api/admin/songs", UriKind.Relative), Ct));
            return s.EnumerateArray().All(x => x.GetProperty("mediaStatus").GetString() == "ready") ? s : (JsonElement?)null;
        });
        Assert.Equal(2, songs.GetArrayLength());
        var dynamite = songs.EnumerateArray().Single(s => s.GetProperty("youtubeVideoId").GetString() == "AAAAAAAAAA2");
        Assert.Equal(-10.0, dynamite.GetProperty("loudnessLufs").GetDouble());
        Assert.Equal("verified", dynamite.GetProperty("metadataStatus").GetString());

        // Guests can now reserve it.
        var guestSongs = await Json(await admin.GetAsync(new Uri("/api/songs?q=dynamite", UriKind.Relative), Ct));
        Assert.True(guestSongs[0].GetProperty("playable").GetBoolean());

        // Edit in the library, hide it, re-download.
        var id = dynamite.GetProperty("id").GetInt32();
        var put = await admin.PutAsJsonAsync($"/api/admin/songs/{id}", new
        {
            titleNative = "Dynamite", titleLatin = (string?)null, titleEnglish = (string?)null, language = "en", genre = "K-Pop",
            releaseYear = 2020, providerId = dynamite.GetProperty("providerId").GetInt32(), isEnabled = false,
            artists = new[] { new { nameNative = "BTS", nameLatin = (string?)null, role = "primary" } },
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.False((await Json(put)).GetProperty("isEnabled").GetBoolean());
        Assert.Equal(0, (await Json(await admin.GetAsync(new Uri("/api/songs?q=dynamite", UriKind.Relative), Ct))).GetArrayLength());
        var badPut = await admin.PutAsJsonAsync($"/api/admin/songs/{id}", new { titleNative = "", isEnabled = true, artists = Array.Empty<object>() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badPut.StatusCode);

        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync(new Uri($"/api/admin/songs/{id}/redownload", UriKind.Relative), null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(new Uri("/api/admin/songs/9999/redownload", UriKind.Relative), null, Ct)).StatusCode);

        var providers = await Json(await admin.GetAsync(new Uri("/api/admin/providers", UriKind.Relative), Ct));
        Assert.Equal("Some Karaoke", providers[0].GetProperty("name").GetString());
        var pipeline = await Json(await admin.GetAsync(new Uri("/api/admin/pipeline", UriKind.Relative), Ct));
        Assert.True(pipeline.TryGetProperty("counts", out _));

        // Finished jobs can be removed from the list.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(new Uri($"/api/admin/imports/{jobId}", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(new Uri($"/api/admin/imports/{jobId}", UriKind.Relative), Ct)).StatusCode);
    }

    [Fact]
    public async Task Import_events_reach_the_admin_stream_but_not_guests()
    {
        using var admin = await AdminAsync();
        using var guest = _factory.CreateClient();

        using var adminResponse = await admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/admin/events"), HttpCompletionOption.ResponseHeadersRead, Ct);
        using var guestResponse = await guest.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/events"), HttpCompletionOption.ResponseHeadersRead, Ct);
        using var adminReader = new StreamReader(await adminResponse.Content.ReadAsStreamAsync(Ct));
        using var guestReader = new StreamReader(await guestResponse.Content.ReadAsStreamAsync(Ct));
        Assert.Equal("hello", await NextEventAsync(adminReader));
        Assert.Equal("hello", await NextEventAsync(guestReader));

        await admin.PostAsJsonAsync("/api/admin/imports", new { url = "PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P" }, Ct);
        Assert.Equal("import-changed", await NextEventAsync(adminReader));
        Assert.Null(await NextEventAsync(guestReader, TimeSpan.FromSeconds(1)));
    }

    private static async Task<JsonElement> WaitForAsync(Func<Task<JsonElement?>> probe)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await probe() is { } result) return result;
            await Task.Delay(100, Ct);
        }
        throw new TimeoutException("condition not reached in 10 s");
    }

    private static async Task<string?> NextEventAsync(StreamReader reader, TimeSpan? wait = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(wait ?? TimeSpan.FromSeconds(10));
        try
        {
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
                if (line.StartsWith("event: ", StringComparison.Ordinal)) return line["event: ".Length..];
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested) { }
        return null;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonElement.Parse(await r.Content.ReadAsStringAsync(Ct));

    private sealed class FakeLister(Listing listing) : IYoutubeLister
    {
        public Task<Listing> ListAsync(YoutubeSource source, CancellationToken ct) => Task.FromResult(listing);
    }

    private sealed class FakeTools : IMediaTools
    {
        public async Task<DownloadResult> DownloadAsync(string videoId, string mediaDir, string infoDir, Action<double> onProgress, CancellationToken ct)
        {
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
