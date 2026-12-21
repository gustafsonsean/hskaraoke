using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace HSKaraoke.Server.Tests;

public sealed class HealthEndpointTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hsk-server-tests", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public HealthEndpointTests()
    {
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.UseSetting("HSKaraoke:DataDir", _dataDir).ConfigureServices(s => s.UseFakeVideoStats()));
    }

    [Fact]
    public async Task Fresh_install_creates_data_layout_migrates_and_reports_ok()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(new Uri("/health", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var root = json.RootElement;
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(0, root.GetProperty("database").GetProperty("songs").GetInt32());
        Assert.Empty(root.GetProperty("database").GetProperty("pendingMigrations").EnumerateArray());
        Assert.EndsWith("_AddImportAndMediaErrors", root.GetProperty("database").GetProperty("schema").GetString(), StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(_dataDir, "db", "karaoke.db")));
        foreach (var sub in new[] { "media", "spectra", "logs", "backups" })
            Assert.True(Directory.Exists(Path.Combine(_dataDir, sub)), sub);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); }
        catch (IOException) { /* log file may still be closing */ }
    }
}
