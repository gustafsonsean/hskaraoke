using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace VideoSpike;

internal sealed class MainWindow : Window
{
    private readonly SpikeOptions _opt;
    private readonly MpvPlayer _player;
    private readonly MpvView _video;
    private readonly OverlayBars _bars;
    private readonly TextBlock _stats;
    private readonly Border _qr;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _wall = Stopwatch.StartNew();
    private TimeSpan _lastCpu;
    private double _lastWall;
    private long _lastGl, _lastOverlay;
    private int _tick;

    public MainWindow(SpikeOptions opt)
    {
        _opt = opt;
        Title = "HS Karaoke · Video Spike";
        Background = Brushes.Black;

        _player = new MpvPlayer(opt.Hwdec, opt.Loop);
        _player.Log += m => Console.WriteLine($"[mpv] {m}");
        _video = new MpvView(_player);

        _bars = new OverlayBars { Height = 160, VerticalAlignment = VerticalAlignment.Bottom };
        _qr = new Border
        {
            Width = 180, Height = 180, Margin = new Thickness(32),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.White, CornerRadius = new CornerRadius(8),
            Child = new TextBlock { Text = "QR", FontSize = 48, Foreground = Brushes.Black,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        _stats = new TextBlock
        {
            Margin = new Thickness(24), FontFamily = new FontFamily("Consolas, monospace"), FontSize = 16,
            Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
            Padding = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };

        Content = new Grid { Children = { _video, _bars, _qr, _stats } };

        if (opt.Windowed) { Width = 1280; Height = 720; }
        else
        {
            WindowState = WindowState.FullScreen;
            Cursor = new Cursor(StandardCursorType.None);
        }

        _video.Ready += () => _player.Command("loadfile", opt.Source);
        Opened += (_, _) => Console.WriteLine("[ui] window opened");
        KeyDown += OnKey;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => UpdateStats();
        _timer.Start();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape or Key.Q: Close(); break;
            case Key.Space: _player.Command("cycle", "pause"); break;
            case Key.Right: _player.Command("seek", "10"); break;
            case Key.Left: _player.Command("seek", "-10"); break;
            case Key.F: _video.FlipY = !_video.FlipY; _video.RequestNextFrameRendering(); break;
            case Key.O:
                var v = !_bars.IsVisible;
                _bars.IsVisible = _qr.IsVisible = v; break;
            case Key.S: _stats.IsVisible = !_stats.IsVisible; break;
            case Key.F11:
                WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen; break;
        }
    }

    private void UpdateStats()
    {
        var wall = _wall.Elapsed.TotalSeconds;
        var dt = Math.Max(0.001, wall - _lastWall);
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var cpuPct = (cpu - _lastCpu).TotalSeconds / dt / Environment.ProcessorCount * 100;
        var gl = Interlocked.Read(ref _video.RenderedFrames);
        var glFps = (gl - _lastGl) / dt;
        var ovFps = (_bars.Frames - _lastOverlay) / dt;
        (_lastWall, _lastCpu, _lastGl, _lastOverlay) = (wall, cpu, gl, _bars.Frames);

        string P(string n) => _player.Get(n) ?? "-";
        var text =
            $"source     {Trim(_opt.Source, 60)}\n" +
            $"GL         {_video.GlInfo}   flip_y={(_video.FlipY ? 1 : 0)} (F)\n" +
            $"video      {P("video-codec")}  {P("width")}x{P("height")}  container {P("container-fps")} fps\n" +
            $"hwdec      {P("hwdec-current")}   (requested {_opt.Hwdec})\n" +
            $"playback   {P("estimated-vf-fps")} fps   display {P("display-fps")} Hz   avsync {P("avsync")}\n" +
            $"drops      vo {P("frame-drop-count")}   decoder {P("decoder-frame-drop-count")}   delayed {P("vo-delayed-frame-count")}\n" +
            $"render     mpv→GL {glFps:F1} fps   overlay {ovFps:F1} fps\n" +
            $"process    CPU {cpuPct:F1}%   RAM {Environment.WorkingSet / 1048576} MB\n" +
            $"position   {P("time-pos")} / {P("duration")} s\n" +
            "keys       Space pause · ←/→ seek · O overlay · S stats · F flip · F11 · Esc quit";
        _stats.Text = text;

        if (++_tick % 10 == 0)   // every 5 s → console log for soak tests
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} hwdec={P("hwdec-current")} vf={P("estimated-vf-fps")} " +
                              $"drops(vo/dec)={P("frame-drop-count")}/{P("decoder-frame-drop-count")} gl={glFps:F0} ov={ovFps:F0} cpu={cpuPct:F0}%");
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : "…" + s[^(n - 1)..];

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
        _player.Dispose();
    }
}
