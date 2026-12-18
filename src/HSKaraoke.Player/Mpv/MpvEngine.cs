using HSKaraoke.Player.Playback;

namespace HSKaraoke.Player.Mpv;

/// <summary>Adapts mpv to the controller. A file requested before the GL view is ready is played once it is.</summary>
internal sealed class MpvEngine : IMediaEngine
{
    private readonly MpvPlayer _mpv;
    private readonly MpvView _view;
    private string? _pending;

    public MpvEngine(MpvPlayer mpv, MpvView view)
    {
        _mpv = mpv;
        _view = view;
        _view.Ready += () =>
        {
            if (_pending is { } p) Load(p);
        };
    }

    public void Play(string path)
    {
        if (_view.IsReady) Load(path);
        else _pending = path;
    }

    private void Load(string path)
    {
        _pending = null;
        _mpv.SetProperty("pause", "no");
        _mpv.Command("loadfile", path, "replace");
    }

    public void Stop()
    {
        _pending = null;
        _mpv.Command("stop");
    }

    public void TogglePause() => _mpv.Command("cycle", "pause");

    public bool IsPaused => _mpv.Get("pause") == "yes";

    public TimeSpan? Position => _mpv.GetDouble("time-pos") is { } s ? TimeSpan.FromSeconds(s) : null;

    public TimeSpan? Duration => _mpv.GetDouble("duration") is { } s ? TimeSpan.FromSeconds(s) : null;

    /// <summary>One-line playback health summary for the log (soak tests).</summary>
    public string Stats() =>
        $"hwdec={_mpv.Get("hwdec-current") ?? "-"} vf={_mpv.Get("estimated-vf-fps") ?? "-"} " +
        $"drops(vo/dec)={_mpv.Get("frame-drop-count") ?? "-"}/{_mpv.Get("decoder-frame-drop-count") ?? "-"} " +
        $"pos={_mpv.Get("time-pos") ?? "-"}/{_mpv.Get("duration") ?? "-"} gl-frames={Interlocked.Read(ref _view.RenderedFrames)}";

    /// <summary>Dev only: jump to near the end to test the up-next banner and natural end.</summary>
    public void SeekNearEnd(TimeSpan before)
    {
        if (Duration is { } d && d > before) _mpv.Command("seek", (d - before).TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture), "absolute");
    }
}
