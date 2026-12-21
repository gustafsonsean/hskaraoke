using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HSKaraoke.Server.Tests;

public sealed class SettingsApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hsk-server-tests", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public SettingsApiTests() =>
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("HSKaraoke:DataDir", _dataDir)
            .ConfigureServices(s => s.AddSingleton<IStartupFilter, LocalOnly>().UseFakeVideoStats()));

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); }
        catch (IOException) { /* log file may still be closing */ }
    }

    [Fact]
    public async Task Host_edits_whitelisted_settings_and_the_player_sees_them()
    {
        using var local = _factory.CreateClient();
        local.DefaultRequestHeaders.Add(LocalOnly.Header, "1");

        var config = await Json(await local.GetAsync(new Uri("/api/player/config", UriKind.Relative), Ct));
        Assert.StartsWith("http://", config.GetProperty("joinUrl").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, config.GetProperty("homeAssistantWebhookUrl").ValueKind);
        Assert.Equal(15, config.GetProperty("homeAssistantIdleSeconds").GetInt32());

        using var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(new Uri("/api/admin/settings", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(new Uri("/api/player/config", UriKind.Relative), Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await local.PostAsJsonAsync("/api/admin/setup", new { password = "correct horse battery" }, Ct)).StatusCode);

        var bad = await local.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object?>
        {
            ["home_assistant.webhook_url"] = "ftp://nope",
            ["home_assistant.idle_seconds"] = -1,
            ["admin.password_hash"] = "x",
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var errors = (await Json(bad)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("admin.password_hash", out _));
        Assert.True(errors.TryGetProperty("home_assistant.webhook_url", out _));
        Assert.True(errors.TryGetProperty("home_assistant.idle_seconds", out _));

        var ok = await local.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object?>
        {
            ["server.public_url"] = "http://karaoke.lan:8080/",
            ["home_assistant.webhook_url"] = "http://ha.lan:8123/api/webhook/abc",
            ["home_assistant.idle_seconds"] = 30,
            ["guests.can_reserve_next"] = false,
        }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);

        var settings = await Json(await local.GetAsync(new Uri("/api/admin/settings", UriKind.Relative), Ct));
        Assert.False(settings.GetProperty("guests.can_reserve_next").GetBoolean());
        Assert.False(settings.TryGetProperty("admin.password_hash", out _));

        config = await Json(await local.GetAsync(new Uri("/api/player/config", UriKind.Relative), Ct));
        Assert.Equal("http://karaoke.lan:8080/", config.GetProperty("joinUrl").GetString());
        Assert.Equal("http://ha.lan:8123/api/webhook/abc", config.GetProperty("homeAssistantWebhookUrl").GetString());
        Assert.Equal(30, config.GetProperty("homeAssistantIdleSeconds").GetInt32());

        // Empty string or null resets to the default.
        await local.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, object?> { ["home_assistant.webhook_url"] = "", ["guests.can_reserve_next"] = null }, Ct);
        settings = await Json(await local.GetAsync(new Uri("/api/admin/settings", UriKind.Relative), Ct));
        Assert.Equal("", settings.GetProperty("home_assistant.webhook_url").GetString());
        Assert.True(settings.GetProperty("guests.can_reserve_next").GetBoolean());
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
