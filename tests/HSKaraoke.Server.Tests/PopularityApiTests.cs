using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Popularity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HSKaraoke.Server.Tests;

public sealed class PopularityApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hsk-server-tests", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;
    private readonly FakeVideoStats _stats = new();
    private readonly string _password = "test-" + Guid.NewGuid().ToString("N");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PopularityApiTests() =>
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("HSKaraoke:DataDir", _dataDir)
            .ConfigureServices(s => s.AddSingleton<IStartupFilter, LocalOnly>().UseFakeVideoStats(_stats)));

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); }
        catch (IOException) { /* log file may still be closing */ }
        catch (UnauthorizedAccessException) { /* same */ }
    }

    [Fact]
    public async Task Snapshot_on_demand_fills_the_public_hot_chart()
    {
        using var admin = await AdminAsync();
        using var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(new Uri("/api/admin/popularity", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync(new Uri("/api/admin/popularity/run", UriKind.Relative), null, Ct)).StatusCode);

        var (small, big) = (await AddSongAsync("Small", "CCCCCCCCCC1"), await AddSongAsync("Big", "CCCCCCCCCC2"));
        _stats.Set(new() { ["CCCCCCCCCC1"] = new(1_000, null), ["CCCCCCCCCC2"] = new(2_000_000, 10) });

        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync(new Uri("/api/admin/popularity/run", UriKind.Relative), null, Ct)).StatusCode);
        var status = await WaitForAsync(async () =>
        {
            var s = await Json(await admin.GetAsync(new Uri("/api/admin/popularity", UriKind.Relative), Ct));
            return s.GetProperty("lastRun").ValueKind == JsonValueKind.Object && s.GetProperty("lastRun").GetProperty("updated").GetInt32() == 2 ? s : (JsonElement?)null;
        });
        Assert.Equal("yt-dlp", status.GetProperty("lastRun").GetProperty("source").GetString());
        Assert.False(status.GetProperty("apiKeyConfigured").GetBoolean());

        var chart = await Json(await anon.GetAsync(new Uri("/api/hot", UriKind.Relative), Ct));
        Assert.Equal("views", chart.GetProperty("mode").GetString());
        var entries = chart.GetProperty("entries");
        Assert.Equal(2, entries.GetArrayLength());
        Assert.Equal(big, entries[0].GetProperty("song").GetProperty("id").GetInt32());
        Assert.Equal(small, entries[1].GetProperty("song").GetProperty("id").GetInt32());
        Assert.Equal(7, entries[0].GetProperty("daily").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, entries[0].GetProperty("prevRank").ValueKind);
    }

    [Fact]
    public async Task Api_key_is_write_only_and_settings_are_validated()
    {
        using var admin = await AdminAsync();
        var key = "AIza" + Guid.NewGuid().ToString("N") + "xyz"; // throwaway test value, 39 chars like a real key

        var bad = await admin.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object?>
        {
            ["youtube.api_key"] = "not a key!",
            ["popularity.weight_growth"] = -1,
            ["popularity.snapshot_interval_hours"] = 0,
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var errors = (await Json(bad)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("youtube.api_key", out var keyError));
        Assert.DoesNotContain("not a key", keyError.ToString(), StringComparison.Ordinal);
        Assert.True(errors.TryGetProperty("popularity.weight_growth", out _));
        Assert.True(errors.TryGetProperty("popularity.snapshot_interval_hours", out _));

        var ok = await admin.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object?>
        {
            ["youtube.api_key"] = key,
            ["popularity.weight_local"] = 0.5,
            ["popularity.snapshot_interval_hours"] = 12,
        }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);

        var raw = await (await admin.GetAsync(new Uri("/api/admin/settings", UriKind.Relative), Ct)).Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(key, raw, StringComparison.Ordinal);
        var settings = JsonElement.Parse(raw);
        Assert.True(settings.GetProperty("youtube.api_key_configured").GetBoolean());
        Assert.Equal(0.5, settings.GetProperty("popularity.weight_local").GetDouble());
        Assert.Equal(12, settings.GetProperty("popularity.snapshot_interval_hours").GetInt32());

        // The next snapshot uses the key.
        await AddSongAsync("Any", "CCCCCCCCCC3");
        _stats.Set(new() { ["CCCCCCCCCC3"] = new(10, null) });
        await admin.PostAsync(new Uri("/api/admin/popularity/run", UriKind.Relative), null, Ct);
        await WaitForAsync(async () =>
        {
            var s = await Json(await admin.GetAsync(new Uri("/api/admin/popularity", UriKind.Relative), Ct));
            return s.GetProperty("lastRun").ValueKind == JsonValueKind.Object && s.GetProperty("lastRun").GetProperty("source").GetString() == "youtube-api" ? s : (JsonElement?)null;
        });
        Assert.Equal(key, _stats.LastApiKey);

        // null removes it.
        await admin.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object?> { ["youtube.api_key"] = null }, Ct);
        settings = await Json(await admin.GetAsync(new Uri("/api/admin/settings", UriKind.Relative), Ct));
        Assert.False(settings.GetProperty("youtube.api_key_configured").GetBoolean());
    }

    private async Task<HttpClient> AdminAsync()
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(LocalOnly.Header, "1");
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/admin/setup", new { password = _password }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/admin/login", new { password = _password }, Ct)).StatusCode);
        return c;
    }

    private async Task<int> AddSongAsync(string title, string videoId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KaraokeDbContext>();
        var song = db.Songs.Add(new Song { TitleNative = title, YoutubeVideoId = videoId, MediaStatus = MediaStatus.Ready }).Entity;
        await db.SaveChangesAsync(Ct);
        return song.Id;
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

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonElement.Parse(await r.Content.ReadAsStringAsync(Ct));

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
