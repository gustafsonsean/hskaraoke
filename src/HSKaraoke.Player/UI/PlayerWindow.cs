using System.Text.Json;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using HSKaraoke.Player.Mpv;
using HSKaraoke.Player.Playback;
using HSKaraoke.Player.Server;
using Serilog;

namespace HSKaraoke.Player.UI;

/// <summary>
/// The TV screen: mpv video underneath, overlays drawn on a 1920×1080 stage scaled to the display.
/// Rendering only; all decisions are made by <see cref="PlayerController"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001", Justification = "Windows are not IDisposable; everything is released in OnClosed.")]
internal sealed class PlayerWindow : Window
{
    private const double StageW = 1920, StageH = 1080;
    private static readonly ILogger Log = Serilog.Log.ForContext<PlayerWindow>();
    private static readonly FontFamily Font = new("Segoe UI, Malgun Gothic, Yu Gothic UI, Microsoft YaHei UI, Noto Sans CJK KR, Noto Sans, sans-serif");
    private static readonly IBrush Cyan = Brush("#32D4FF"), Pink = Brush("#FF5C91"), Lime = Brush("#B7ED51"), Gold = Brush("#FFD45C"),
        Text = Brush("#F5F7FF"), Muted = Brush("#BAC4EA"), Shade = Brush("#C0070B19");

    private readonly PlayerOptions _options;
    private readonly MpvPlayer _mpv;
    private readonly MpvView _video;
    private readonly MpvEngine _engine;
    private readonly KaraokeServerClient _server;
    private readonly PlayerController _controller;
    private readonly HomeAssistantNotifier _lights;
    private readonly ExitGuard _exitGuard;
    private readonly ExitPrompt _exit = new(TimeProvider.System);
    private GlobalHotkey? _hotkey;
    private bool _quitting;
    private readonly SleepBlocker _sleep = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatcherTimer _tick, _sync;
    private TimeSpan _idleLightsDelay = TimeSpan.FromSeconds(15);
    private DateTimeOffset _lastStatsLog;
    private bool _configLoaded;

    // Idle
    private readonly Panel _idle;
    private readonly TextBlock _idleTitle, _idleUpNext, _joinUrl;
    private readonly QrCodeView _bigQr;
    // Intro
    private readonly Panel _intro;
    private readonly TextBlock _introTitle, _introLatin, _introArtists, _introSinger;
    // Playing
    private readonly Border _smallQrBox, _banner, _toast;
    private readonly QrCodeView _smallQr;
    private readonly TextBlock _bannerText, _toastText, _status, _paused, _stats;
    // Quit prompt (kiosk mode)
    private readonly Border _exitBox;
    private readonly TextBlock _exitMask, _exitMessage;

    /// <summary>Full screen without --dev: Alt+F4 is ignored and quitting needs the admin password.</summary>
    private bool Kiosk => !_options.Windowed && !_options.Dev;

    public PlayerWindow(PlayerOptions options, HttpClient serverHttp, HttpClient webhookHttp, HttpClient exitGuardHttp)
    {
        _options = options;
        Title = "HS Karaoke Player";
        Background = Brushes.Black;
        FontFamily = Font;

        _mpv = new MpvPlayer(options.Hwdec, options.AudioDevice, options.Mute);
        _video = new MpvView(_mpv);
        _engine = new MpvEngine(_mpv, _video);
        _server = new KaraokeServerClient(serverHttp);
        _controller = new PlayerController(_server, _engine, TimeProvider.System, new PlayerTimings { Intro = options.Intro });
        _lights = new HomeAssistantNotifier(webhookHttp, TimeProvider.System);
        _exitGuard = new ExitGuard(exitGuardHttp);

        // ---- Idle screen -------------------------------------------------------------------------
        _idleTitle = Label("HS KARAOKE", 150, Text, FontWeight.Black);
        _bigQr = new QrCodeView { Width = 500, Height = 500 };
        _joinUrl = Label("", 34, Muted, FontWeight.SemiBold);
        _idleUpNext = Label("", 44, Text, FontWeight.SemiBold);
        _idleUpNext.TextWrapping = TextWrapping.Wrap;
        _idleUpNext.Width = 1050;
        _idle = Stage(Backdrop());
        Place(_idle, _idleTitle, 120, 170);
        Place(_idle, Label("Scan to join · Queue a song from your phone", 44, Muted, FontWeight.SemiBold), 128, 370);
        Place(_idle, Label("UP NEXT", 36, Gold, FontWeight.Black), 128, 520);
        Place(_idle, _idleUpNext, 128, 575);
        Place(_idle, new Border { Child = _bigQr, Padding = new Thickness(18), Background = Brushes.White, CornerRadius = new CornerRadius(18) }, 1300, 170);
        Place(_idle, _joinUrl, 1300, 730);

        // ---- Intro ("next up") card ---------------------------------------------------------------
        _introTitle = Label("", 130, Text, FontWeight.Black);
        _introLatin = Label("", 56, Muted, FontWeight.SemiBold);
        _introArtists = Label("", 56, Lime, FontWeight.Bold);
        _introSinger = Label("", 96, Cyan, FontWeight.Black);
        foreach (var t in new[] { _introTitle, _introLatin, _introArtists, _introSinger })
        {
            t.Width = 1680;
            t.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        _intro = Stage(Backdrop());
        Place(_intro, Label("NEXT UP", 60, Pink, FontWeight.Black), 120, 170);
        Place(_intro, _introTitle, 120, 260);
        Place(_intro, _introLatin, 124, 440);
        Place(_intro, _introArtists, 124, 530);
        Place(_intro, Label("SINGER", 40, Gold, FontWeight.Black), 124, 720);
        Place(_intro, _introSinger, 120, 770);

        // ---- Over the video ---------------------------------------------------------------------------
        _smallQr = new QrCodeView { Width = 190, Height = 190 };
        _smallQrBox = new Border { Child = _smallQr, Padding = new Thickness(8), Background = Brushes.White, CornerRadius = new CornerRadius(10), Opacity = 0.9 };
        _bannerText = Label("", 46, Text, FontWeight.Bold);
        _banner = new Border { Child = _bannerText, Background = Shade, Padding = new Thickness(36, 18), CornerRadius = new CornerRadius(12), Width = 1800, BorderBrush = Cyan, BorderThickness = new Thickness(0, 0, 0, 5) };
        _toastText = Label("", 38, Text, FontWeight.Bold);
        _toast = new Border { Child = _toastText, Background = Shade, Padding = new Thickness(28, 14), CornerRadius = new CornerRadius(10), BorderBrush = Pink, BorderThickness = new Thickness(6, 0, 0, 0), MaxWidth = 1500 };
        _paused = Label("❚❚  PAUSED", 90, Text, FontWeight.Black);
        _status = Label("", 28, Pink, FontWeight.Bold);
        _stats = Label("", 22, Text, FontWeight.Normal);
        _stats.FontFamily = new FontFamily("Consolas, DejaVu Sans Mono, monospace");
        _stats.Background = Shade;
        _stats.IsVisible = false;   // dev: S toggles

        _exitMask = Label("", 60, Text, FontWeight.Black);
        _exitMessage = Label("", 32, Muted, FontWeight.SemiBold);
        _exitMessage.TextWrapping = TextWrapping.Wrap;
        _exitBox = new Border
        {
            Width = 900, Height = 330, Background = Shade, Padding = new Thickness(48, 36), CornerRadius = new CornerRadius(18),
            BorderBrush = Pink, BorderThickness = new Thickness(0, 6, 0, 0), IsVisible = false,
            Child = new StackPanel { Spacing = 18, Children = { Label("QUIT PLAYER", 54, Pink, FontWeight.Black), _exitMask, _exitMessage } },
        };

        var overlay = new Canvas { Width = StageW, Height = StageH };
        Place(overlay, _idle, 0, 0);
        Place(overlay, _intro, 0, 0);
        Place(overlay, _smallQrBox, 1690, 30);
        Place(overlay, _banner, 60, 930);
        Place(overlay, _toast, 60, 40);
        Place(overlay, _paused, 700, 470);
        Place(overlay, _status, 60, 1030);
        Place(overlay, _stats, 60, 140);
        Place(overlay, _exitBox, 510, 375);

        Content = new Grid
        {
            Children =
            {
                _video,
                new Viewbox { Stretch = Stretch.Uniform, Child = overlay, IsHitTestVisible = false },
            },
        };

        if (options.Windowed) { Width = 1280; Height = 720; }
        else Cursor = new Cursor(StandardCursorType.None);

        _controller.Changed += Render;
        Render(_controller.Snapshot);
        PulseTitle();

        _mpv.EndFile += (reason, error) => Dispatcher.UIThread.Post(() => Run(reason switch
        {
            MpvEndReason.Eof => () => _controller.OnMediaEndedAsync(),
            MpvEndReason.Error => () => _controller.OnMediaErrorAsync(error),
            _ => () => Task.CompletedTask,
        }));

        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _tick.Tick += (_, _) => Run(OnTickAsync);
        _sync = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _sync.Tick += (_, _) => Run(OnSyncAsync);

        Opened += (_, _) => OnOpened();
        KeyDown += OnKey;
        TextInput += (_, e) =>
        {
            if (!_exit.Active) return;
            _exit.Type(e.Text);
            RenderExit();
            e.Handled = true;
        };
    }

    private void OnOpened()
    {
        if (!_options.Windowed)
        {
            var screens = Screens.All;
            if (_options.Screen is { } i && i >= 0 && i < screens.Count) Position = screens[i].Bounds.Position;
            WindowState = WindowState.FullScreen;
            Topmost = true;   // stays above toasts and pop-ups that would otherwise cover the TV
            Activate();       // best effort: Windows may still keep focus elsewhere after a sign-in launch
            _hotkey = GlobalHotkey.TryRegister(this, OpenExitPrompt);
        }
        _sleep.Start();
        _tick.Start();
        _sync.Start();
        _ = Task.Run(() => _server.RunEventsAsync(
            (type, data) => Dispatcher.UIThread.InvokeAsync(() => OnServerEventAsync(type, data)),
            online => Dispatcher.UIThread.Post(() => _controller.SetOnline(online)),
            _stop.Token));
        Run(OnSyncAsync);
        Log.Information("Player window open ({Mode}), server {Server}", _options.Windowed ? "windowed" : "full screen", _options.Server);
    }

    private async Task OnServerEventAsync(string type, JsonElement? data)
    {
        if (type is "settings-changed" or "hello") _configLoaded = false;
        if (!_configLoaded) await LoadConfigAsync();
        await _controller.OnServerEventAsync(type, data, _stop.Token);
    }

    private async Task OnSyncAsync()
    {
        if (!_configLoaded) await LoadConfigAsync();
        await _controller.SyncAsync(_stop.Token);
    }

    private async Task LoadConfigAsync()
    {
        try
        {
            var config = await _server.GetConfigAsync(_stop.Token);
            _controller.SetJoinUrl(config.JoinUrl);
            _lights.WebhookUrl = Uri.TryCreate(config.HomeAssistantWebhookUrl, UriKind.Absolute, out var u) ? u : null;
            _idleLightsDelay = TimeSpan.FromSeconds(Math.Max(0, config.HomeAssistantIdleSeconds));
            _configLoaded = true;
            Log.Information("Config: join {JoinUrl}, Home Assistant {HomeAssistant}", config.JoinUrl, _lights.WebhookUrl is null ? "off" : "on");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Log.Debug("Config not loaded yet: {Error}", ex.Message);
        }
    }

    private async Task OnTickAsync()
    {
        if (_exit.Expired)
        {
            _exit.Close();
            RenderExit();
        }
        await _controller.TickAsync(_stop.Token);
        _ = _lights.Update(_controller.DesiredLights(_idleLightsDelay));   // fire and forget; failures are logged

        var now = DateTimeOffset.UtcNow;
        if (_controller.Snapshot.Phase == PlayerPhase.Playing && now - _lastStatsLog >= TimeSpan.FromMinutes(1))
        {
            _lastStatsLog = now;
            Log.Information("Playback {Stats}", _engine.Stats());
        }
        if (_stats.IsVisible) _stats.Text = $"{_engine.Stats()}\nGL {_video.GlInfo}   phase {_controller.Snapshot.Phase}   online {_controller.Snapshot.Online}";
    }

    private void Render(PlayerSnapshot s)
    {
        var idle = s.Phase is PlayerPhase.Starting or PlayerPhase.Idle || (s.Phase == PlayerPhase.Requesting && s.Current is null);
        _idle.IsVisible = idle;
        _intro.IsVisible = s.Phase == PlayerPhase.Intro;
        _smallQrBox.IsVisible = s.Phase == PlayerPhase.Playing && s.JoinUrl is not null;

        _bigQr.Text = _smallQr.Text = s.JoinUrl;
        _joinUrl.Text = s.JoinUrl ?? "";
        _idleUpNext.Text = s.Upcoming.Count == 0
            ? "No songs queued.\nScan the code to add one!"
            : string.Join("\n", s.Upcoming.Take(4).Select((e, i) => $"{i + 1}.  {e.Song.TitleNative}  ·  {e.Nickname}"));

        if (s.Current is { } c)
        {
            var latin = c.Song.TitleLatin is { } l && l != c.Song.TitleNative ? l : null;
            _introTitle.Text = c.Song.TitleNative;
            _introLatin.Text = string.Join("  ·  ", new[] { latin, c.Song.TitleEnglish }.Where(x => !string.IsNullOrEmpty(x)));
            _introArtists.Text = Artists(c.Song);
            _introSinger.Text = c.Nickname;
        }

        _banner.IsVisible = s.Banner is not null && !idle && s.Phase != PlayerPhase.Intro || s.BannerKind == BannerKind.Error;
        _banner.BorderBrush = s.BannerKind == BannerKind.Error ? Pink : Cyan;
        _bannerText.Text = s.Banner ?? "";
        _toast.IsVisible = s.Toast is not null;
        _toastText.Text = s.Toast ?? "";
        _paused.IsVisible = s.Paused;
        _status.Text = s.Online ? "" : s.Phase == PlayerPhase.Starting ? "Connecting to the karaoke server…" : "Server offline · reconnecting…";
    }

    internal static string Artists(SongDto song)
    {
        static string Name(ArtistDto a) => a.NameLatin is { } l && l != a.NameNative ? $"{a.NameNative} ({l})" : a.NameNative;
        var primary = string.Join(", ", song.Artists.Where(a => a.Role == "primary").Select(Name));
        var featured = string.Join(", ", song.Artists.Where(a => a.Role == "featured").Select(Name));
        return featured.Length == 0 ? primary : $"{primary}  feat. {featured}";
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (_exit.Active)
        {
            OnExitPromptKey(e.Key);
            e.Handled = true;   // typing a password must not skip or pause the song
            return;
        }

        var dev = _options.Dev;
        switch (e.Key)
        {
            case Key.Q when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift):
                OpenExitPrompt();
                break;
            case Key.N:
                Run(() => _controller.SkipAsync(_stop.Token));
                break;
            case Key.Space:
                _controller.TogglePause();
                break;
            case Key.F11 when dev || _options.Windowed:
                WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
                break;
            case Key.D when dev:
                _engine.SeekNearEnd(TimeSpan.FromSeconds(25));
                break;
            case Key.S when dev:
                _stats.IsVisible = !_stats.IsVisible;
                break;
        }
    }

    /// <summary>Ctrl+Shift+Q, from the window's keys or the global hotkey.</summary>
    private void OpenExitPrompt()
    {
        if (!Kiosk)
        {
            Quit("keyboard");
            return;
        }
        Log.Information("Quit prompt opened (Ctrl+Shift+Q)");
        if (!_exit.Active) _exit.Open();
        _hotkey?.BringToFront();   // so the password typed next reaches this window
        Activate();
        Focus();
        RenderExit();
    }

    private void OnExitPromptKey(Key key)
    {
        switch (key)
        {
            case Key.Escape:
                _exit.Close();
                break;
            case Key.Back:
                _exit.Backspace();
                break;
            case Key.Enter:
                if (_exit.Submit() is { } password) Run(() => CheckExitAsync(password));
                break;
        }
        RenderExit();
    }

    private async Task CheckExitAsync(string password)
    {
        RenderExit();
        var result = await _exitGuard.CheckAsync(password, _stop.Token);
        Log.Information("Quit password check: {Result}", result);
        if (result is ExitCheck.Allowed or ExitCheck.NotConfigured) Quit("keyboard, admin password");
        else _exit.Fail(ExitGuard.Describe(result));
        RenderExit();
    }

    private void RenderExit()
    {
        _exitBox.IsVisible = _exit.Active;
        _exitMask.Text = _exit.Length == 0 ? "_" : _exit.Mask;
        _exitMessage.Text = _exit.Message;
    }

    private void Quit(string how)
    {
        Log.Information("Quit from the {How}", how);
        _quitting = true;
        _exit.Close();
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Alt+F4 on the TV would leave the guests with a desktop. Sign-out and shutdown still close normally.
        if (Kiosk && !_quitting && !e.IsProgrammatic && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            Log.Information("Ignored a window close request in kiosk mode");
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hotkey?.Dispose();
        _tick.Stop();
        _sync.Stop();
        _stop.Cancel();
        _sleep.Dispose();
        base.OnClosed(e);
        _controller.Dispose();
        _mpv.Dispose();
        _stop.Dispose();
    }

    private void PulseTitle()
    {
        var pulse = new Animation
        {
            Duration = TimeSpan.FromSeconds(1.8),
            IterationCount = IterationCount.Infinite,
            PlaybackDirection = PlaybackDirection.Alternate,
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0.78) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1.0) } },
            },
        };
        _ = pulse.RunAsync(_idleTitle, _stop.Token);
    }

    /// <summary>Runs UI-thread async work; failures are logged, never crash the player.</summary>
    private static async void Run(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { /* shutting down */ }
#pragma warning disable CA1031 // the player must keep running
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Error(ex, "Player step failed");
        }
    }

    private static TextBlock Label(string text, double size, IBrush color, FontWeight weight) =>
        new() { Text = text, FontSize = size, Foreground = color, FontWeight = weight };

    private static Canvas Stage(IBrush background) => new() { Width = StageW, Height = StageH, Background = background };

    private static void Place(Panel parent, Control child, double x, double y)
    {
        Canvas.SetLeft(child, x);
        Canvas.SetTop(child, y);
        parent.Children.Add(child);
    }

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));

    private static LinearGradientBrush Backdrop() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#243267"), 0), new GradientStop(Color.Parse("#0B1023"), 0.45), new GradientStop(Color.Parse("#050814"), 1) },
    };
}
