using HSKaraoke.Player.Playback;
using HSKaraoke.Player.Server;

namespace HSKaraoke.Player.Tests;

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 18, 20, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Behaves like the real server's queue: next promotes the head, finish ends the playing entry.</summary>
internal sealed class FakeServer : IPlayerServer
{
    public List<QueueEntryDto> Queue { get; } = [];
    public QueueEntryDto? Playing { get; set; }
    public List<(int Id, bool Completed)> Finished { get; } = [];
    public Dictionary<int, string?> Paths { get; } = [];
    public bool Offline { get; set; }
    public bool FinishFails { get; set; }
    public int NextCalls { get; private set; }

    public static QueueEntryDto Entry(int id, string title, string nickname = "Alice") =>
        new(id, 0, "queued", nickname, new SongDto(id * 10, title, null, null, "ko", "TJ Karaoke", 200,
            [new ArtistDto(1, "아이유", "IU", "primary")]));

    public QueueEntryDto Add(int id, string title, string nickname = "Alice", string? path = "default")
    {
        var e = Entry(id, title, nickname);
        Queue.Add(e);
        Paths[id] = path == "default" ? $"C:/media/{id}.mp4" : path;
        return e;
    }

    public Task<PlayerStateDto> GetStateAsync(CancellationToken ct)
    {
        ThrowIfOffline();
        return Task.FromResult(new PlayerStateDto(Playing, [.. Queue.Take(5)]));
    }

    public Task<PlayerItemDto?> NextAsync(CancellationToken ct)
    {
        ThrowIfOffline();
        NextCalls++;
        if (Playing is null && Queue.Count > 0)
        {
            Playing = Queue[0] with { Status = "playing" };
            Queue.RemoveAt(0);
        }
        return Task.FromResult(Playing is null ? null : new PlayerItemDto(Playing, Paths.GetValueOrDefault(Playing.Id)));
    }

    public Task FinishAsync(int entryId, bool completed, CancellationToken ct)
    {
        ThrowIfOffline();
        if (FinishFails) throw new HttpRequestException("server down");
        Finished.Add((entryId, completed));
        if (Playing?.Id == entryId) Playing = null;
        return Task.CompletedTask;
    }

    public Task<PlayerConfigDto> GetConfigAsync(CancellationToken ct) =>
        Task.FromResult(new PlayerConfigDto("http://192.168.1.20:8080/", null, 15));

    private void ThrowIfOffline()
    {
        if (Offline) throw new HttpRequestException("offline");
    }
}

internal sealed class FakeMedia : IMediaEngine
{
    public List<string> Played { get; } = [];
    public int Stops { get; private set; }
    public bool IsPaused { get; set; }
    public TimeSpan? Position { get; set; }
    public TimeSpan? Duration { get; set; }

    public void Play(string path)
    {
        Played.Add(path);
        Position = TimeSpan.Zero;
        Duration = TimeSpan.FromMinutes(3);
    }

    public void Stop()
    {
        Stops++;
        Position = Duration = null;
    }

    public void TogglePause() => IsPaused = !IsPaused;
}
