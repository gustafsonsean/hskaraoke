using System.Text.Json;
using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Media;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace HSKaraoke.Core.Tests;

public sealed class YoutubeUrlTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=NHaJI5LwACA", ImportKind.SingleVideo, "NHaJI5LwACA")]
    [InlineData("youtube.com/watch?v=NHaJI5LwACA&t=42", ImportKind.SingleVideo, "NHaJI5LwACA")]
    [InlineData("https://youtu.be/NHaJI5LwACA?si=abc", ImportKind.SingleVideo, "NHaJI5LwACA")]
    [InlineData("https://m.youtube.com/shorts/NHaJI5LwACA", ImportKind.SingleVideo, "NHaJI5LwACA")]
    [InlineData("https://www.youtube-nocookie.com/embed/NHaJI5LwACA", ImportKind.SingleVideo, "NHaJI5LwACA")]
    [InlineData("https://music.youtube.com/watch?v=NHaJI5LwACA", ImportKind.SingleVideo, "NHaJI5LwACA")]
    [InlineData("NHaJI5LwACA", ImportKind.SingleVideo, "NHaJI5LwACA")]
    [InlineData("https://www.youtube.com/watch?v=NHaJI5LwACA&list=PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P", ImportKind.Playlist, "PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P")]
    [InlineData("https://www.youtube.com/playlist?list=PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P", ImportKind.Playlist, "PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P")]
    [InlineData("PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P", ImportKind.Playlist, "PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P")]
    [InlineData("https://www.youtube.com/watch?v=NHaJI5LwACA&list=RDNHaJI5LwACA", ImportKind.SingleVideo, "NHaJI5LwACA")]
    [InlineData("https://www.youtube.com/channel/UCZUhx8ClCv6paFW7qi3qljg", ImportKind.Channel, "UCZUhx8ClCv6paFW7qi3qljg")]
    [InlineData("https://www.youtube.com/@SomeKaraoke/videos", ImportKind.Channel, "@SomeKaraoke")]
    public void Recognises_youtube_links(string input, ImportKind kind, string id)
    {
        Assert.True(YoutubeUrls.TryParse(input, out var source));
        Assert.Equal(kind, source.Kind);
        Assert.Equal(id, source.Id);
        Assert.StartsWith("https://www.youtube.com/", source.Url, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("https://example.com/watch?v=NHaJI5LwACA")]
    [InlineData("https://www.youtube.com.evil.example/watch?v=NHaJI5LwACA")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    [InlineData("--exec=calc")]
    public void Rejects_anything_else(string input) => Assert.False(YoutubeUrls.TryParse(input, out _));
}

public sealed class ToolOutputTests
{
    [Fact]
    public void Parses_a_flat_playlist_listing()
    {
        using var doc = JsonDocument.Parse("""
            {"id":"PLx","title":"Test list","channel":"TJ Karaoke Official Youtube Channel","channel_id":"UCtj","entries":[
              {"id":"AAAAAAAAAA1","title":"[TJ노래방] 밤편지 - 아이유 / TJ Karaoke","channel":"TJ노래방 공식 유튜브채널","channel_id":"UCtj","duration":254.0,"view_count":1000},
              {"id":"AAAAAAAAAA1","title":"duplicate entry","channel_id":"UCtj"},
              {"id":"AAAAAAAAAA2","title":"[Private video]","channel_id":null,"duration":null},
              {"id":"not-an-id","title":"broken"}
            ]}
            """);
        var listing = YtDlpListingParser.Parse(doc.RootElement);
        Assert.Equal("Test list", listing.Title);
        Assert.Equal("UCtj", listing.ChannelId);
        Assert.Equal(2, listing.Videos.Count);
        Assert.Equal(254, listing.Videos[0].DurationSeconds);
        Assert.Equal(1000, listing.Videos[0].ViewCount);
        Assert.False(listing.Videos[0].Unavailable);
        Assert.True(listing.Videos[1].Unavailable);
    }

    [Fact]
    public void Parses_a_single_video_info()
    {
        using var doc = JsonDocument.Parse("""{"id":"AAAAAAAAAA1","title":"Artist - Song","channel":"Someone","channel_id":"UCs","duration":200}""");
        var listing = YtDlpListingParser.Parse(doc.RootElement);
        Assert.Equal("AAAAAAAAAA1", Assert.Single(listing.Videos).Id);
    }

    [Theory]
    [InlineData("[download]  42.3% of ~  12.34MiB at    2.10MiB/s ETA 00:05", 42.3)]
    [InlineData("[download] 100% of   12.34MiB in 00:00:06 at 2.04MiB/s", 100)]
    public void Parses_download_progress(string line, double expected)
    {
        Assert.True(YtDlpOutput.TryParseProgress(line, out var pct));
        Assert.Equal(expected, pct, 1);
    }

    [Fact]
    public void Ignores_other_yt_dlp_lines() => Assert.False(YtDlpOutput.TryParseProgress("[Merger] Merging formats into \"x.mp4\"", out _));

    [Fact]
    public void Parses_ebur128_summary()
    {
        const string stderr = """
            [Parsed_ebur128_0 @ 000001] Summary:

              Integrated loudness:
                I:         -11.8 LUFS
                Threshold: -22.0 LUFS

              Loudness range:
                LRA:         6.1 LU
            """;
        Assert.Equal(-11.8, FfmpegOutput.ParseIntegratedLoudness(stderr));
        Assert.Null(FfmpegOutput.ParseIntegratedLoudness("no audio here"));
        Assert.Null(FfmpegOutput.ParseIntegratedLoudness("    I:         -70.0 LUFS")); // silence
    }

    [Fact]
    public void Parses_ffprobe_json()
    {
        var probe = FfmpegOutput.ParseProbe("""
            {"streams":[{"codec_name":"h264","codec_type":"video","height":720},{"codec_name":"aac","codec_type":"audio"}],
             "format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"216.084000"}}
            """);
        Assert.True(probe.HasVideo);
        Assert.True(probe.HasAudio);
        Assert.Equal(720, probe.Height);
        Assert.Equal(216.084, probe.DurationSeconds!.Value, 3);
        Assert.False(FfmpegOutput.ParseProbe("""{"streams":[{"codec_type":"audio","codec_name":"opus"}],"format":{}}""").HasVideo);
    }
}

public sealed class ImportServiceTests : IAsyncLifetime
{
    private const string Tj = "UCtj";
    private TestDatabase _t = null!;
    private KaraokeDbContext _db = null!;
    private ImportService _imports = null!;
    private readonly Signal _signal = new();
    private readonly ImportGate _gate = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Listing TjListing = new("TJ test list", "TJ Karaoke Official Youtube Channel", Tj,
    [
        new("AAAAAAAAAA1", "[TJ노래방] 밤편지 - 아이유 / TJ Karaoke", "TJ노래방 공식 유튜브채널", Tj, 254, 5000, false),
        new("AAAAAAAAAA2", "[TJ노래방] 달리기(언젠가는슬기로울전공의생활OST) - 고윤정,신시아 / TJ Karaoke", "TJ노래방 공식 유튜브채널", Tj, 216, 159000, false),
        new("AAAAAAAAAA3", "[Deleted video]", null, null, null, null, true),
        new("AAAAAAAAAA4", "[TJ노래방] Dynamite - BTS / TJ Karaoke", "TJ노래방 공식 유튜브채널", Tj, 199, null, false),
    ]);

    public async ValueTask InitializeAsync()
    {
        _t = await TestDatabase.CreateAsync();
        _db = _t.NewContext();
        _imports = new ImportService(_db, new SearchIndex(_db), new NullKaraokeEvents(), _signal, _gate, TimeProvider.System);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _t.DisposeAsync();
        _gate.Dispose();
    }

    private async Task<ImportJobDetail> ListAsync(Listing listing)
    {
        Assert.True(YoutubeUrls.TryParse("PL5rkMpxC5Ex_nFO_GfV1zYYcIAW3ATC0P", out var source));
        var job = await _imports.CreateJobAsync(source, Ct);
        await _imports.RunListingAsync(job.Id, new FakeLister(listing), Ct);
        return (await _imports.GetJobAsync(job.Id, Ct))!;
    }

    [Fact]
    public async Task Listing_builds_parsed_review_items()
    {
        var job = await ListAsync(TjListing);
        Assert.Equal(ImportJobStatus.AwaitingReview, job.Job.Status);
        Assert.Equal("TJ test list", job.Job.Title);
        Assert.Equal(4, job.Job.Total);

        var first = job.Items[0];
        Assert.Equal(ImportItemAction.Import, first.Action);
        Assert.Equal("밤편지", first.Draft!.TitleNative);
        Assert.Equal("ko", first.Draft.Language);
        Assert.Equal("아이유", Assert.Single(first.Draft.Artists).NameNative);
        Assert.Equal("TJ Karaoke", first.Draft.ProviderName); // known pattern name, not the Korean channel name
        Assert.Equal("TJ Karaoke Official Youtube Channel", first.Draft.ChannelName);

        Assert.Equal("OST", job.Items[1].Draft!.Genre);
        Assert.Equal(2, job.Items[1].Draft!.Artists.Count);
        Assert.Equal(ImportItemAction.Skip, job.Items[2].Action);
        Assert.Contains("video is private or deleted", job.Items[2].Draft!.ReviewReasons);
    }

    [Fact]
    public async Task Listing_failure_fails_the_job_with_the_message()
    {
        Assert.True(YoutubeUrls.TryParse("NHaJI5LwACA", out var source));
        var job = await _imports.CreateJobAsync(source, Ct);
        await _imports.RunListingAsync(job.Id, new FakeLister(new InvalidOperationException("ERROR: Video unavailable")), Ct);
        var detail = await _imports.GetJobAsync(job.Id, Ct);
        Assert.Equal(ImportJobStatus.Failed, detail!.Job.Status);
        Assert.Equal("ERROR: Video unavailable", detail.Job.Message);
    }

    [Fact]
    public async Task Edits_then_commit_create_songs_providers_and_artists_once()
    {
        _db.Artists.Add(new Artist { NameNative = "방탄소년단", NameLatin = "Bangtan" }); // existing artist, edited below
        await _db.SaveChangesAsync(Ct);
        var job = await ListAsync(TjListing);
        var dynamite = job.Items[3];

        var edited = await _imports.UpdateItemAsync(job.Job.Id, dynamite.Id, new ImportItemEdit(
            TitleEnglish: "Dynamite", Genre: "K-Pop", Artists: [new DraftArtist("방탄소년단", "BTS")]), Ct);
        Assert.True(edited.Ok);
        Assert.True(edited.Value!.Draft!.Edited);
        Assert.True((await _imports.UpdateItemAsync(job.Job.Id, job.Items[1].Id, new ImportItemEdit(Action: ImportItemAction.Skip), Ct)).Ok);
        Assert.Equal(ImportError.Invalid, (await _imports.UpdateItemAsync(job.Job.Id, dynamite.Id, new ImportItemEdit(TitleNative: " "), Ct)).Error);

        var result = await _imports.CommitAsync(job.Job.Id, Ct);
        Assert.True(result.Ok);
        Assert.Equal(2, result.Value!.Done);
        Assert.Equal(1, _signal.Wakes);

        var songs = await _db.Songs.AsNoTracking().Include(s => s.Provider).Include(s => s.Artists).ThenInclude(a => a.Artist).OrderBy(s => s.Id).ToListAsync(Ct);
        Assert.Equal(2, songs.Count);
        Assert.All(songs, s => Assert.Equal(MediaStatus.Pending, s.MediaStatus));
        Assert.All(songs, s => Assert.Equal("TJ Karaoke", s.Provider!.Name));
        Assert.Equal(Tj, songs[0].Provider!.YoutubeChannelId);
        Assert.Equal("https://i.ytimg.com/vi/AAAAAAAAAA1/hqdefault.jpg", songs[0].ThumbnailUrl);
        var bts = songs.Single(s => s.YoutubeVideoId == "AAAAAAAAAA4");
        Assert.Equal(MetadataStatus.Verified, bts.MetadataStatus);
        Assert.Equal("BTS", Assert.Single(bts.Artists).Artist.NameLatin);
        Assert.Equal(1, await _db.Providers.CountAsync(Ct));
        Assert.Equal(5000, (await _db.SongStats.SingleAsync(s => s.SongId == songs[0].Id, Ct)).ViewsLatest);
        Assert.Contains(songs[0].Id, await new SearchIndex(_db).SearchAsync("밤편지", ct: Ct));

        // Committing again changes nothing; a second listing of the same playlist marks them as duplicates.
        Assert.Equal(ImportError.InvalidState, (await _imports.CommitAsync(job.Job.Id, Ct)).Error);
        var again = await ListAsync(TjListing);
        Assert.Equal(ImportItemAction.Duplicate, again.Items[0].Action);
        Assert.Equal(ImportItemAction.Import, again.Items[1].Action); // was skipped last time
        Assert.Equal(songs[0].Id, again.Items[0].SongId);
        Assert.Equal(ImportError.InvalidState, (await _imports.UpdateItemAsync(again.Job.Id, again.Items[0].Id, new ImportItemEdit(Action: ImportItemAction.Import), Ct)).Error);
        Assert.True((await _imports.CommitAsync(again.Job.Id, Ct)).Ok);
        Assert.Equal(3, await _db.Songs.CountAsync(Ct));
        Assert.Equal(1, await _db.Providers.CountAsync(Ct));
    }

    [Fact]
    public async Task Interrupted_commit_resumes_without_duplicates()
    {
        var job = await ListAsync(TjListing);
        // Simulate a crash after the first song was created: song exists, job stuck in Importing.
        var first = await _db.ImportItems.SingleAsync(i => i.Id == job.Items[0].Id, Ct);
        _db.Songs.Add(new Song { TitleNative = "밤편지", YoutubeVideoId = first.YoutubeVideoId });
        (await _db.ImportJobs.SingleAsync(j => j.Id == job.Job.Id, Ct)).Status = ImportJobStatus.Importing;
        await _db.SaveChangesAsync(Ct);

        Assert.Equal([job.Job.Id], (await _imports.UnfinishedJobsAsync(Ct)).Importing);
        var result = await _imports.CommitAsync(job.Job.Id, Ct);
        Assert.Equal(3, result.Value!.Done);
        Assert.Equal(3, await _db.Songs.CountAsync(Ct));
    }

    [Fact]
    public async Task Concurrent_edits_of_one_row_both_survive()
    {
        var job = await ListAsync(TjListing);
        var itemId = job.Items[0].Id;
        // Two requests at once, each with its own DbContext (as in the server), sharing the process-wide gate.
        await using var db1 = _t.NewContext();
        await using var db2 = _t.NewContext();
        var a = new ImportService(db1, new SearchIndex(db1), new NullKaraokeEvents(), _signal, _gate, TimeProvider.System);
        var b = new ImportService(db2, new SearchIndex(db2), new NullKaraokeEvents(), _signal, _gate, TimeProvider.System);
        await Task.WhenAll(
            a.UpdateItemAsync(job.Job.Id, itemId, new ImportItemEdit(TitleEnglish: "Through the Night"), Ct),
            b.UpdateItemAsync(job.Job.Id, itemId, new ImportItemEdit(Artists: [new DraftArtist("아이유", "IU")]), Ct));

        var draft = (await _imports.GetJobAsync(job.Job.Id, Ct))!.Items[0].Draft!;
        Assert.Equal("Through the Night", draft.TitleEnglish);
        Assert.Equal("IU", Assert.Single(draft.Artists).NameLatin);
    }

    [Fact]
    public async Task Cancel_then_delete()
    {
        var job = await ListAsync(TjListing);
        Assert.True((await _imports.CancelOrDeleteAsync(job.Job.Id, Ct)).Ok);
        Assert.Equal(ImportJobStatus.Cancelled, (await _imports.GetJobAsync(job.Job.Id, Ct))!.Job.Status);
        Assert.Equal(ImportError.InvalidState, (await _imports.CommitAsync(job.Job.Id, Ct)).Error);
        Assert.True((await _imports.CancelOrDeleteAsync(job.Job.Id, Ct)).Ok);
        Assert.Null(await _imports.GetJobAsync(job.Job.Id, Ct));
        Assert.Equal(0, await _db.ImportItems.CountAsync(Ct));
    }

    private sealed class FakeLister : IYoutubeLister
    {
        private readonly Listing? _listing;
        private readonly Exception? _error;
        public FakeLister(Listing listing) => _listing = listing;
        public FakeLister(Exception error) => _error = error;
        public Task<Listing> ListAsync(YoutubeSource source, CancellationToken ct) =>
            _error is null ? Task.FromResult(_listing!) : Task.FromException<Listing>(_error);
    }

    private sealed class Signal : IMediaQueueSignal
    {
        public int Wakes { get; private set; }
        public void Wake() => Wakes++;
    }
}

public sealed class MediaProcessorTests : IAsyncLifetime
{
    private TestDatabase _t = null!;
    private KaraokeDbContext _db = null!;
    private KaraokePaths _paths = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _t = await TestDatabase.CreateAsync();
        _db = _t.NewContext();
        _paths = KaraokePaths.From(new KaraokeOptions { DataDir = _t.Directory }, _t.Directory);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _t.DisposeAsync();
    }

    private MediaProcessor Processor(IMediaTools tools) =>
        new(_db, _paths, tools, new NullKaraokeEvents(), TimeProvider.System, NullLogger<MediaProcessor>.Instance);

    private async Task<int> AddPendingAsync(string videoId)
    {
        var song = _db.Songs.Add(new Song { TitleNative = "Song " + videoId, YoutubeVideoId = videoId, MediaStatus = MediaStatus.Pending }).Entity;
        await _db.SaveChangesAsync(Ct);
        return song.Id;
    }

    [Fact]
    public async Task Pending_song_becomes_ready_with_loudness_and_views()
    {
        var id = await AddPendingAsync("AAAAAAAAAA1");
        var tools = new FakeTools(_paths);
        var stages = new List<MediaStatus>();
        await Processor(tools).ProcessAsync(id, p => stages.Add(p.Stage), Ct);

        var song = await _db.Songs.AsNoTracking().SingleAsync(s => s.Id == id, Ct);
        Assert.Equal(MediaStatus.Ready, song.MediaStatus);
        Assert.Equal("youtube/AAAAAAAAAA1.mp4", song.MediaPath);
        Assert.Equal(-9.5, song.LoudnessLufs);
        Assert.Equal(201, song.DurationSeconds);
        Assert.Equal(2024, song.ReleaseYear);
        Assert.Equal(777, (await _db.SongStats.AsNoTracking().SingleAsync(s => s.SongId == id, Ct)).ViewsLatest);
        Assert.Equal([MediaStatus.Downloading, MediaStatus.Downloading, MediaStatus.Downloading, MediaStatus.Normalizing, MediaStatus.Ready], stages); // 0%, 50%, 100%
    }

    [Fact]
    public async Task Tool_failure_marks_the_song_failed_and_requeue_resets_it()
    {
        var id = await AddPendingAsync("AAAAAAAAAA2");
        await Processor(new FakeTools(_paths) { Fail = "ERROR: Sign in to confirm your age" }).ProcessAsync(id, _ => { }, Ct);
        var song = await _db.Songs.AsNoTracking().SingleAsync(s => s.Id == id, Ct);
        Assert.Equal(MediaStatus.Failed, song.MediaStatus);
        Assert.Equal("ERROR: Sign in to confirm your age", song.MediaError);

        var processor = Processor(new FakeTools(_paths));
        Assert.True(await processor.RequeueAsync(id, Ct));
        Assert.Equal([id], await processor.NextPendingAsync([], 2, Ct));
        Assert.Empty(await processor.NextPendingAsync([id], 2, Ct));
    }

    [Fact]
    public async Task Audio_only_download_is_rejected()
    {
        var id = await AddPendingAsync("AAAAAAAAAA3");
        await Processor(new FakeTools(_paths) { NoVideo = true }).ProcessAsync(id, _ => { }, Ct);
        var song = await _db.Songs.AsNoTracking().SingleAsync(s => s.Id == id, Ct);
        Assert.Equal(MediaStatus.Failed, song.MediaStatus);
        Assert.Contains("no video", song.MediaError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Interrupted_downloads_go_back_to_pending()
    {
        var id = await AddPendingAsync("AAAAAAAAAA4");
        await _db.Songs.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.MediaStatus, MediaStatus.Downloading), Ct);
        Assert.Equal(1, await Processor(new FakeTools(_paths)).ResetInterruptedAsync(Ct));
        Assert.Equal(MediaStatus.Pending, (await _db.Songs.AsNoTracking().SingleAsync(s => s.Id == id, Ct)).MediaStatus);
    }

    private sealed class FakeTools(KaraokePaths paths) : IMediaTools
    {
        public string? Fail { get; init; }
        public bool NoVideo { get; init; }

        public async Task<DownloadResult> DownloadAsync(string videoId, string mediaDir, string infoDir, Action<double> onProgress, CancellationToken ct)
        {
            if (Fail is not null) throw new InvalidOperationException(Fail);
            Assert.Equal(Path.Combine(paths.Media, "youtube"), mediaDir);
            Directory.CreateDirectory(mediaDir);
            Directory.CreateDirectory(infoDir);
            onProgress(50);
            onProgress(100);
            var file = Path.Combine(mediaDir, videoId + ".mp4");
            await File.WriteAllTextAsync(file, "fake", ct);
            var info = Path.Combine(infoDir, videoId + ".info.json");
            await File.WriteAllTextAsync(info, """{"duration":200.6,"upload_date":"20240131","view_count":777,"like_count":12}""", ct);
            return new DownloadResult(file, info);
        }

        public Task<MediaProbe> ProbeAsync(string file, CancellationToken ct) =>
            Task.FromResult(new MediaProbe(!NoVideo, true, 200.6, "mp4", NoVideo ? null : "h264", "aac", NoVideo ? null : 720));

        public Task<double?> MeasureLoudnessAsync(string file, CancellationToken ct) => Task.FromResult<double?>(-9.5);
    }
}
