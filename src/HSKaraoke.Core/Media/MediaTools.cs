using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HSKaraoke.Core.Import;

namespace HSKaraoke.Core.Media;

public sealed record DownloadResult(string FilePath, string? InfoJsonPath);

public sealed record MediaProbe(bool HasVideo, bool HasAudio, double? DurationSeconds, string? Container, string? VideoCodec, string? AudioCodec, int? Height);

/// <summary>The external tools the media pipeline drives (yt-dlp, ffprobe, ffmpeg); faked in tests.</summary>
public interface IMediaTools
{
    /// <summary>Downloads one video into <paramref name="mediaDir"/> as {id}.{ext}, with its info JSON in <paramref name="infoDir"/>.</summary>
    Task<DownloadResult> DownloadAsync(string videoId, string mediaDir, string infoDir, Action<double> onProgress, CancellationToken ct);

    Task<MediaProbe> ProbeAsync(string file, CancellationToken ct);

    /// <summary>EBU R128 integrated loudness of the first audio stream, in LUFS.</summary>
    Task<double?> MeasureLoudnessAsync(string file, CancellationToken ct);
}

/// <summary>Bound from "HSKaraoke:Tools". Each entry is a full path or a bare command name looked up on PATH.</summary>
public sealed class MediaToolOptions
{
    public const string Section = "HSKaraoke:Tools";

    /// <summary>Folder laid out like the repo's tools/ (yt-dlp/, deno/, ffmpeg/). Defaults to {app}/tools.</summary>
    public string? Dir { get; set; }

    public string? YtDlp { get; set; }
    public string? Deno { get; set; }
    public string? Ffmpeg { get; set; }
    public string? Ffprobe { get; set; }

    /// <summary>yt-dlp format selection. 720p is plenty for a TV across the room and keeps files small.</summary>
    public string Format { get; set; } = "bv*[height<=720][vcodec^=avc1]+ba[acodec^=mp4a]/bv*[height<=720]+ba/b[height<=720]/b";

    public int DownloadTimeoutMinutes { get; set; } = 30;
}

/// <summary>Absolute paths (or PATH names) of the tools after applying the defaults.</summary>
public sealed record MediaToolPaths(string YtDlp, string? Deno, string Ffmpeg, string Ffprobe)
{
    public static MediaToolPaths Resolve(MediaToolOptions options, string baseDir)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dir = Path.GetFullPath(string.IsNullOrWhiteSpace(options.Dir) ? "tools" : options.Dir, baseDir);
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";

        string Pick(string? configured, string sub, string name)
        {
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) || configured.Contains('/', StringComparison.Ordinal) ? Path.GetFullPath(configured, baseDir) : configured;
            var bundled = Path.Combine(dir, sub, name + exe);
            return File.Exists(bundled) ? bundled : name; // fall back to PATH
        }

        var deno = Pick(options.Deno, "deno", "deno");
        return new MediaToolPaths(
            Pick(options.YtDlp, "yt-dlp", "yt-dlp"),
            deno == "deno" && !OnPath("deno") ? null : deno,
            Pick(options.Ffmpeg, "ffmpeg", "ffmpeg"),
            Pick(options.Ffprobe, "ffmpeg", "ffprobe"));
    }

    private static bool OnPath(string name)
    {
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(d => File.Exists(Path.Combine(d, name + exe)));
    }
}

/// <summary>yt-dlp + ffmpeg implementation of <see cref="IMediaTools"/>, <see cref="IYoutubeLister"/> and <see cref="IYoutubeSearch"/>.</summary>
public sealed class ExternalMediaTools(MediaToolPaths tools, MediaToolOptions options) : IMediaTools, IYoutubeLister, IYoutubeSearch
{
    private IEnumerable<string> CommonYtDlpArgs()
    {
        yield return "--no-warnings";
        yield return "--ignore-config";
        yield return "--no-color";
        if (tools.Deno is not null)
        {
            yield return "--js-runtimes";
            yield return "deno:" + tools.Deno;
        }
        if (Path.IsPathFullyQualified(tools.Ffmpeg))
        {
            yield return "--ffmpeg-location";
            yield return Path.GetDirectoryName(tools.Ffmpeg)!;
        }
    }

    public async Task<Listing> ListAsync(YoutubeSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        string[] args = [.. CommonYtDlpArgs(), "--flat-playlist", "-J", "--playlist-end", ImportService.MaxItemsPerJob.ToString(CultureInfo.InvariantCulture), "--", source.Url];
        var result = await ProcessRunner.RunAsync(tools.YtDlp, args, TimeSpan.FromMinutes(5), ct);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
            throw new InvalidOperationException(ProcessRunner.LastError(result.StdErr) ?? $"yt-dlp exited with {result.ExitCode}");
        using var json = JsonDocument.Parse(result.StdOut);
        return YtDlpListingParser.Parse(json.RootElement);
    }

    public async Task<IReadOnlyList<ListedVideo>> SearchAsync(string query, int count, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        // "ytsearchN:<text>" is a yt-dlp pseudo-URL; arguments go straight to the process (no shell), after "--".
        var term = $"ytsearch{Math.Clamp(count, 1, 50).ToString(CultureInfo.InvariantCulture)}:{query}";
        string[] args = [.. CommonYtDlpArgs(), "--flat-playlist", "-J", "--", term];
        var result = await ProcessRunner.RunAsync(tools.YtDlp, args, TimeSpan.FromMinutes(1), ct);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
            throw new InvalidOperationException(ProcessRunner.LastError(result.StdErr) ?? $"yt-dlp exited with {result.ExitCode}");
        using var json = JsonDocument.Parse(result.StdOut);
        return YtDlpListingParser.Parse(json.RootElement).Videos;
    }

    public async Task<DownloadResult> DownloadAsync(string videoId, string mediaDir, string infoDir, Action<double> onProgress, CancellationToken ct)
    {
        if (!YoutubeUrls.IsVideoId(videoId)) throw new ArgumentException("not a YouTube video id", nameof(videoId));
        ArgumentNullException.ThrowIfNull(onProgress);
        Directory.CreateDirectory(mediaDir);
        Directory.CreateDirectory(infoDir);

        string[] args =
        [
            .. CommonYtDlpArgs(),
            "--no-playlist", "--newline", "--progress", "--no-simulate", "--force-overwrites", "--no-mtime",
            "--retries", "5", "--socket-timeout", "30",
            "-f", options.Format, "--merge-output-format", "mp4/mkv",
            "--write-info-json", "--no-write-playlist-metafiles",
            "-o", Path.Combine(mediaDir, "%(id)s.%(ext)s"),
            "-o", "infojson:" + Path.Combine(infoDir, "%(id)s"),
            "--print", "after_move:filepath",
            "--", YoutubeUrls.VideoUrl(videoId),
        ];

        string? file = null;
        void OnLine(string line)
        {
            if (YtDlpOutput.TryParseProgress(line, out var pct)) onProgress(pct);
            else if (line.Length > 3 && Path.IsPathFullyQualified(line.Trim())) file = line.Trim();
        }

        var result = await ProcessRunner.RunAsync(tools.YtDlp, args, TimeSpan.FromMinutes(options.DownloadTimeoutMinutes), ct, OnLine, OnLine);
        if (result.ExitCode != 0) throw new InvalidOperationException(ProcessRunner.LastError(result.StdErr) ?? $"yt-dlp exited with {result.ExitCode}");

        file ??= Directory.EnumerateFiles(mediaDir, videoId + ".*")
            .Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (file is null || !File.Exists(file)) throw new InvalidOperationException("yt-dlp finished but no media file was written");

        var info = Path.Combine(infoDir, videoId + ".info.json");
        return new DownloadResult(file, File.Exists(info) ? info : null);
    }

    public async Task<MediaProbe> ProbeAsync(string file, CancellationToken ct)
    {
        string[] args = ["-v", "error", "-show_entries", "format=format_name,duration:stream=codec_type,codec_name,height", "-of", "json", "--", file];
        var result = await ProcessRunner.RunAsync(tools.Ffprobe, args, TimeSpan.FromMinutes(1), ct);
        if (result.ExitCode != 0) throw new InvalidOperationException(ProcessRunner.LastError(result.StdErr) ?? "ffprobe failed");
        return FfmpegOutput.ParseProbe(result.StdOut);
    }

    public async Task<double?> MeasureLoudnessAsync(string file, CancellationToken ct)
    {
        string[] args = ["-hide_banner", "-nostats", "-nostdin", "-i", file, "-map", "0:a:0", "-af", "ebur128=framelog=quiet", "-f", "null", "-"];
        var result = await ProcessRunner.RunAsync(tools.Ffmpeg, args, TimeSpan.FromMinutes(10), ct);
        if (result.ExitCode != 0) throw new InvalidOperationException(ProcessRunner.LastError(result.StdErr) ?? "ffmpeg loudness scan failed");
        return FfmpegOutput.ParseIntegratedLoudness(result.StdErr);
    }
}

/// <summary>Parsers for yt-dlp's console output.</summary>
public static partial class YtDlpOutput
{
    /// <summary>"[download]  42.3% of ~ 12.34MiB at 2.1MiB/s ETA 00:05" → 42.3.</summary>
    public static bool TryParseProgress(string line, out double percent)
    {
        percent = 0;
        var m = ProgressRegex().Match(line ?? "");
        return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out percent);
    }

    [GeneratedRegex(@"^\[download\]\s+(\d+(?:\.\d+)?)%")]
    private static partial Regex ProgressRegex();
}

/// <summary>Parsers for ffprobe JSON and ffmpeg's ebur128 summary.</summary>
public static partial class FfmpegOutput
{
    public static MediaProbe ParseProbe(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        bool video = false, audio = false;
        string? vcodec = null, acodec = null;
        int? height = null;
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = s.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
                var codec = s.TryGetProperty("codec_name", out var c) ? c.GetString() : null;
                if (type == "video" && !video && codec is not ("mjpeg" or "png"))
                {
                    video = true;
                    vcodec = codec;
                    if (s.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number) height = h.GetInt32();
                }
                else if (type == "audio" && !audio) { audio = true; acodec = codec; }
            }
        }
        double? duration = null;
        string? container = null;
        if (root.TryGetProperty("format", out var format))
        {
            if (format.TryGetProperty("duration", out var d) && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dv)) duration = dv;
            container = format.TryGetProperty("format_name", out var f) ? f.GetString() : null;
        }
        return new MediaProbe(video, audio, duration, container, vcodec, acodec, height);
    }

    /// <summary>Finds "I: -14.2 LUFS" in the ebur128 summary (the last one wins).</summary>
    public static double? ParseIntegratedLoudness(string stderr)
    {
        var matches = IntegratedRegex().Matches(stderr ?? "");
        if (matches.Count == 0) return null;
        return double.TryParse(matches[^1].Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > -70 ? v : null;
    }

    [GeneratedRegex(@"^\s*I:\s+(-?\d+(?:\.\d+)?)\s+LUFS", RegexOptions.Multiline)]
    private static partial Regex IntegratedRegex();
}

/// <summary>Runs a tool with an argument list (no shell), streaming lines, with timeout and kill-on-cancel.</summary>
internal static class ProcessRunner
{
    public sealed record Result(int ExitCode, string StdOut, string StdErr);

    public static async Task<Result> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct,
        Action<string>? onStdOut = null, Action<string>? onStdErr = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is null) return; lock (stdout) stdout.AppendLine(e.Data); onStdOut?.Invoke(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is null) return; lock (stderr) { if (stderr.Length < 256_000) stderr.AppendLine(e.Data); } onStdErr?.Invoke(e.Data); };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"could not start {Path.GetFileName(exe)}: {ex.Message}", ex);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already gone */ }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(exe)} did not finish within {timeout.TotalMinutes:0} minutes");
        }
        process.WaitForExit(); // flush the async readers
        return new Result(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>The last "ERROR:" line (yt-dlp) or last non-empty line, for job messages.</summary>
    public static string? LastError(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal)) ?? lines.LastOrDefault();
        return line is null ? null : ImportService.Truncate(line, 500);
    }
}
