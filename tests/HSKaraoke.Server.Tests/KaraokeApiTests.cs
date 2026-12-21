using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HSKaraoke.Server.Tests;

public sealed class KaraokeApiTests : IAsyncLifetime
{
    private const string Password = "correct horse battery";
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hsk-server-tests", Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program> _factory = null!;
    private int _songA, _songB;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("HSKaraoke:DataDir", _dataDir)
            .ConfigureServices(s => s.AddSingleton<IStartupFilter, TestRemoteAddress>().UseFakeVideoStats()));
        _ = _factory.Server; // start + migrate

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KaraokeDbContext>();
        _songA = await AddSongAsync(db, "달리기", "Dalligi", "고윤정");
        _songB = await AddSongAsync(db, "Sunny Day", null, "안유진");
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); }
        catch (IOException) { /* log file may still be closing */ }
    }

    [Fact]
    public async Task Guests_reserve_see_their_entries_and_cannot_touch_others()
    {
        using var alice = Guest("alice");
        using var bob = Guest("bob");

        var created = await alice.PostAsJsonAsync("/api/queue", new { songId = _songA, nickname = "Alice", next = false }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var entry = await Json(created);
        Assert.Equal("Alice", entry.GetProperty("nickname").GetString());
        Assert.Equal("queued", entry.GetProperty("status").GetString());
        Assert.Equal("Dalligi", entry.GetProperty("song").GetProperty("titleLatin").GetString());
        var id = entry.GetProperty("id").GetInt32();

        var bobView = await Json(await bob.GetAsync(new Uri("/api/queue", UriKind.Relative), Ct));
        Assert.False(bobView[0].GetProperty("isMine").GetBoolean());

        Assert.Equal(HttpStatusCode.Forbidden, (await bob.DeleteAsync(new Uri($"/api/queue/{id}", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/queue/{id}/move", new { position = 1 }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await alice.DeleteAsync(new Uri($"/api/queue/{id}", UriKind.Relative), Ct)).StatusCode);
    }

    [Fact]
    public async Task Unknown_songs_give_problem_details()
    {
        using var alice = Guest("alice");
        var r = await alice.PostAsJsonAsync("/api/queue", new { songId = 9999, nickname = "Alice" }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal("That song is not in the library.", (await Json(r)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Player_endpoints_need_the_local_pc_or_an_admin()
    {
        using var remote = Guest("x");
        Assert.Equal(HttpStatusCode.Unauthorized, (await remote.PostAsync(new Uri("/api/player/next", UriKind.Relative), null, Ct)).StatusCode);

        using var local = Local();
        Assert.Equal(HttpStatusCode.NoContent, (await local.PostAsync(new Uri("/api/player/next", UriKind.Relative), null, Ct)).StatusCode);

        await remote.PostAsJsonAsync("/api/queue", new { songId = _songB, nickname = "Remote" }, Ct);
        var next = await Json(await local.PostAsync(new Uri("/api/player/next", UriKind.Relative), null, Ct));
        Assert.Equal("playing", next.GetProperty("item").GetProperty("status").GetString());
        Assert.EndsWith("Sunny Day.mp4", next.GetProperty("mediaPath").GetString(), StringComparison.Ordinal);

        var id = next.GetProperty("item").GetProperty("id").GetInt32();
        var finish = await local.PostAsJsonAsync($"/api/player/{id}/finish", new { completed = true }, Ct);
        Assert.True((await Json(finish)).GetProperty("recorded").GetBoolean());

        var song = await Json(await remote.GetAsync(new Uri($"/api/songs/{_songB}", UriKind.Relative), Ct));
        Assert.Equal(1, song.GetProperty("plays").GetInt32());
    }

    [Fact]
    public async Task Host_can_let_every_guest_skip_reorder_and_remove()
    {
        using var alice = Guest("alice");
        using var bob = Guest("bob");
        var a = (await Json(await alice.PostAsJsonAsync("/api/queue", new { songId = _songA, nickname = "Alice" }, Ct))).GetProperty("id").GetInt32();
        var b = (await Json(await alice.PostAsJsonAsync("/api/queue", new { songId = _songB, nickname = "Alice" }, Ct))).GetProperty("id").GetInt32();

        // Off by default: Bob can't touch Alice's songs.
        Assert.False((await Json(await bob.GetAsync(new Uri("/api/me", UriKind.Relative), Ct))).GetProperty("canManageQueue").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync($"/api/queue/{b}/move", new { position = 1 }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.DeleteAsync(new Uri($"/api/queue/{a}", UriKind.Relative), Ct)).StatusCode);

        using var host = Local();
        await host.PostAsJsonAsync("/api/admin/setup", new { password = Password }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, (await host.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object> { ["guests.can_manage_queue"] = true }, Ct)).StatusCode);

        Assert.True((await Json(await bob.GetAsync(new Uri("/api/me", UriKind.Relative), Ct))).GetProperty("canManageQueue").GetBoolean());
        var moved = await bob.PostAsJsonAsync($"/api/queue/{b}/move", new { position = 1 }, Ct);
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(1, (await Json(moved)).GetProperty("position").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await host.PostAsync(new Uri("/api/player/next", UriKind.Relative), null, Ct)).StatusCode);   // B starts
        var skipped = await bob.PostAsync(new Uri("/api/queue/skip", UriKind.Relative), null, Ct);
        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bob.DeleteAsync(new Uri($"/api/queue/{a}", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(0, (await Json(await bob.GetAsync(new Uri("/api/queue", UriKind.Relative), Ct))).GetArrayLength());

        // Off again: back to own songs only.
        await host.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object> { ["guests.can_manage_queue"] = false }, Ct);
        var c = (await Json(await alice.PostAsJsonAsync("/api/queue", new { songId = _songA, nickname = "Alice" }, Ct))).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.DeleteAsync(new Uri($"/api/queue/{c}", UriKind.Relative), Ct)).StatusCode);
    }

    [Fact]
    public async Task Admin_password_is_set_up_locally_once_then_used_to_log_in()
    {
        using var remote = Guest("x");
        Assert.False((await Json(await remote.GetAsync(new Uri("/api/me", UriKind.Relative), Ct))).GetProperty("adminConfigured").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await remote.PostAsJsonAsync("/api/admin/setup", new { password = Password }, Ct)).StatusCode);

        using var local = Local();
        Assert.Equal(HttpStatusCode.BadRequest, (await local.PostAsJsonAsync("/api/admin/setup", new { password = "short" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await local.PostAsJsonAsync("/api/admin/setup", new { password = Password }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await local.PostAsJsonAsync("/api/admin/setup", new { password = "another password" }, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await remote.PostAsJsonAsync("/api/admin/login", new { password = "wrong password" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await remote.PostAsJsonAsync("/api/admin/login", new { password = Password }, Ct)).StatusCode);
        var me = await Json(await remote.GetAsync(new Uri("/api/me", UriKind.Relative), Ct));
        Assert.True(me.GetProperty("isAdmin").GetBoolean());

        // Admin can reorder and drive the player from a phone.
        using var alice = Guest("alice");
        var a = await Json(await alice.PostAsJsonAsync("/api/queue", new { songId = _songA, nickname = "A" }, Ct));
        await alice.PostAsJsonAsync("/api/queue", new { songId = _songB, nickname = "A" }, Ct);
        var moved = await remote.PostAsJsonAsync($"/api/queue/{a.GetProperty("id").GetInt32()}/move", new { position = 2 }, Ct);
        Assert.Equal(2, (await Json(moved)).GetProperty("position").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await remote.PostAsync(new Uri("/api/player/next", UriKind.Relative), null, Ct)).StatusCode);

        await remote.PostAsync(new Uri("/api/admin/logout", UriKind.Relative), null, Ct);
        Assert.False((await Json(await remote.GetAsync(new Uri("/api/me", UriKind.Relative), Ct))).GetProperty("isAdmin").GetBoolean());
    }

    [Fact]
    public async Task Event_stream_says_hello_then_pushes_queue_changes()
    {
        using var phone = Guest("phone");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        using var response = await phone.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));

        Assert.Equal("hello", await NextEventAsync(reader));
        using var alice = Guest("alice");
        await alice.PostAsJsonAsync("/api/queue", new { songId = _songA, nickname = "Alice" }, Ct);
        Assert.Equal("queue-added", await NextEventAsync(reader));
    }

    [Fact]
    public async Task Pages_and_catalog_are_served_with_security_headers()
    {
        using var client = Guest("x");
        var page = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("script-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);

        var hits = await Json(await client.GetAsync(new Uri("/api/songs?q=dalligi", UriKind.Relative), Ct));
        Assert.Equal(_songA, hits[0].GetProperty("id").GetInt32());
        var facets = await Json(await client.GetAsync(new Uri("/api/facets", UriKind.Relative), Ct));
        Assert.Equal(2, facets.GetProperty("genres")[0].GetProperty("count").GetInt32());
    }

    private HttpClient Guest(string token)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Guest-Token", token);
        return c;
    }

    private HttpClient Local()
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(TestRemoteAddress.Header, "127.0.0.1");
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonElement.Parse(await r.Content.ReadAsStringAsync(Ct));

    private static async Task<string?> NextEventAsync(StreamReader reader)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) return line["event: ".Length..];
        }
        return null;
    }

    private static async Task<int> AddSongAsync(KaraokeDbContext db, string title, string? latin, string artist)
    {
        var song = new Song { TitleNative = title, TitleLatin = latin, Genre = "OST", MediaPath = $"youtube/{title}.mp4", MediaStatus = MediaStatus.Ready };
        song.Artists.Add(new SongArtist { Artist = new Artist { NameNative = artist }, Role = ArtistRole.Primary });
        db.Songs.Add(song);
        await db.SaveChangesAsync(Ct);
        await new SearchIndex(db).ReindexSongAsync(song.Id, Ct);
        return song.Id;
    }

    /// <summary>TestServer has no remote address; tests choose one with a header.</summary>
    private sealed class TestRemoteAddress : IStartupFilter
    {
        public const string Header = "X-Test-Remote-Address";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nxt) =>
            {
                if (IPAddress.TryParse(http.Request.Headers[Header].FirstOrDefault(), out var ip)) http.Connection.RemoteIpAddress = ip;
                return nxt(http);
            });
            next(app);
        };
    }
}
