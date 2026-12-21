using HSKaraoke.Core.Popularity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HSKaraoke.Server.Tests;

/// <summary>
/// Test hosts run as Development, which points the tools at the repo's real yt-dlp. Every test
/// server swaps the view-count source for a fake so no test ever calls YouTube.
/// </summary>
internal static class TestServices
{
    public static IServiceCollection UseFakeVideoStats(this IServiceCollection services, FakeVideoStats? fake = null)
    {
        services.RemoveAll<IVideoStatsProvider>();
        services.AddSingleton<IVideoStatsProvider>(fake ?? new FakeVideoStats());
        return services;
    }
}

internal sealed class FakeVideoStats : IVideoStatsProvider
{
    private readonly Lock _lock = new();
    private Dictionary<string, VideoStats> _views = [];

    public int Calls { get; private set; }
    public string? LastApiKey { get; private set; }

    public void Set(Dictionary<string, VideoStats> views)
    {
        lock (_lock) _views = views;
    }

    public Task<VideoStatsResult> FetchAsync(IReadOnlyList<string> videoIds, string? apiKey, CancellationToken ct)
    {
        lock (_lock)
        {
            Calls++;
            LastApiKey = apiKey;
            var found = _views.Where(kv => videoIds.Contains(kv.Key)).ToDictionary();
            return Task.FromResult(new VideoStatsResult(string.IsNullOrEmpty(apiKey) ? "yt-dlp" : "youtube-api", found, []));
        }
    }
}
