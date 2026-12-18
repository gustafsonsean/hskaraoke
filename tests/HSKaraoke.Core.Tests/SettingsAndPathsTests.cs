using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Settings;

namespace HSKaraoke.Core.Tests;

public class SettingsStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Missing_key_returns_default_then_round_trips_typed_values()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();
        var store = new SettingsStore(db);

        Assert.Equal(15, await store.GetAsync(SettingKeys.HomeAssistantIdleSeconds, 15, Ct));

        await store.SetAsync(SettingKeys.HomeAssistantIdleSeconds, 30, Ct);
        await store.SetAsync(SettingKeys.PublicUrl, "http://192.168.1.50:8080", Ct);
        await store.SetAsync(SettingKeys.GuestsCanReserveNext, false, Ct);

        await using var db2 = t.NewContext();
        var store2 = new SettingsStore(db2);
        Assert.Equal(30, await store2.GetAsync(SettingKeys.HomeAssistantIdleSeconds, 15, Ct));
        Assert.Equal("http://192.168.1.50:8080", await store2.GetAsync<string?>(SettingKeys.PublicUrl, null, Ct));
        Assert.False(await store2.GetAsync(SettingKeys.GuestsCanReserveNext, true, Ct));
    }

    [Fact]
    public async Task Set_overwrites_and_remove_deletes()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();
        var store = new SettingsStore(db);

        await store.SetAsync("k", "one", Ct);
        await store.SetAsync("k", "two", Ct);
        Assert.Equal("two", await store.GetAsync("k", "", Ct));

        Assert.True(await store.RemoveAsync("k", Ct));
        Assert.Equal("default", await store.GetAsync("k", "default", Ct));
    }

    [Fact]
    public async Task Unreadable_value_falls_back_to_default()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();
        var store = new SettingsStore(db);
        await store.SetAsync("k", "not a number", Ct);
        Assert.Equal(7, await store.GetAsync("k", 7, Ct));
    }
}

public class KaraokePathsTests
{
    [Fact]
    public void Relative_data_dir_resolves_against_base_and_lays_out_subfolders()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hsk-base");
        var p = KaraokePaths.From(new KaraokeOptions { DataDir = "data" }, baseDir);

        Assert.Equal(Path.Combine(baseDir, "data"), p.DataDir);
        Assert.Equal(Path.Combine(baseDir, "data", "db", "karaoke.db"), p.Database);
        Assert.Equal(Path.Combine(baseDir, "data", "media"), p.Media);
        Assert.Equal(Path.Combine(baseDir, "data", "logs"), p.Logs);
    }

    [Fact]
    public void Separate_media_dir_is_respected()
    {
        var media = Path.Combine(Path.GetTempPath(), "big-drive", "karaoke");
        var p = KaraokePaths.From(new KaraokeOptions { DataDir = Path.GetTempPath(), MediaDir = media }, Path.GetTempPath());
        Assert.Equal(media, p.Media);
    }

    [Fact]
    public void Default_data_dir_is_os_specific_and_absolute()
    {
        var d = KaraokePaths.DefaultDataDir();
        Assert.True(Path.IsPathRooted(d));
        if (OperatingSystem.IsWindows()) Assert.EndsWith(@"\HSKaraoke", d, StringComparison.Ordinal);
        else if (OperatingSystem.IsLinux()) Assert.Equal("/var/lib/hskaraoke", d);
    }
}
