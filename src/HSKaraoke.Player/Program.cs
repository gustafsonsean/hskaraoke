using System.Globalization;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using HSKaraoke.Player.Mpv;
using HSKaraoke.Player.UI;
using Serilog;

namespace HSKaraoke.Player;

internal sealed record PlayerOptions
{
    public Uri Server { get; init; } = new("http://localhost:8080/");
    public bool Windowed { get; init; }
    /// <summary>Dev keys: F11 window toggle, D seek near end, S stats.</summary>
    public bool Dev { get; init; }
    public string Hwdec { get; init; } = "auto-safe";
    public string? AudioDevice { get; init; }
    public bool Mute { get; init; }
    public int? Screen { get; init; }
    public TimeSpan Intro { get; init; } = TimeSpan.FromSeconds(2);

    public const string Usage = """
        HSKaraoke.Player [options]
          --server URL        Karaoke server (default http://localhost:8080, or HSKARAOKE_SERVER)
          --windowed          1280×720 window instead of full screen
          --screen N          Full screen on display N (0 = first)
          --hwdec MODE        mpv hardware decoding (default auto-safe; "no" to disable)
          --audio-device ID   mpv audio device (see: mpv --audio-device=help)
          --mute              No sound (testing)
          --intro SECONDS     "Next up" card length (default 2)
          --dev               Dev keys: F11 window, D jump near end, S stats
          --watchdog          Restart the player if it crashes (used by the logon task)
        Keys: N skip · Space pause · Ctrl+Shift+Q quit (full screen: asks for the admin password)
        """;

    public static PlayerOptions Parse(string[] args)
    {
        string? Value(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        var server = Value("--server") ?? Environment.GetEnvironmentVariable("HSKARAOKE_SERVER") ?? "http://localhost:8080/";
        if (!server.EndsWith('/')) server += "/";
        return new PlayerOptions
        {
            Server = new Uri(server, UriKind.Absolute),
            Windowed = args.Contains("--windowed"),
            Dev = args.Contains("--dev"),
            Hwdec = Value("--hwdec") ?? "auto-safe",
            AudioDevice = Value("--audio-device"),
            Mute = args.Contains("--mute"),
            Screen = int.TryParse(Value("--screen"), CultureInfo.InvariantCulture, out var s) ? s : null,
            Intro = double.TryParse(Value("--intro"), CultureInfo.InvariantCulture, out var i) ? TimeSpan.FromSeconds(Math.Clamp(i, 0, 30)) : TimeSpan.FromSeconds(2),
        };
    }
}

internal static class Program
{
    public static PlayerOptions Options { get; private set; } = new();

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine(PlayerOptions.Usage);
            return 0;
        }

        var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HSKaraoke", "logs");
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.File(Path.Combine(logDir, "player-.log"), formatProvider: CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14, shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error(e.Exception, "Unobserved task exception"); e.SetObserved(); };

        if (args.Contains("--watchdog"))
        {
            try { return Watchdog.Run([.. args.Where(a => a != "--watchdog")]); }
            finally { Log.CloseAndFlush(); }
        }

        // One player per desktop session: two would both pull songs off the queue.
        using var single = new Mutex(true, @"Local\HSKaraoke.Player", out var first);
        if (!first)
        {
            Log.Warning("Another player is already running; exiting");
            return 1;
        }

        try
        {
            Options = PlayerOptions.Parse(args);
            Log.Information("HS Karaoke player starting; server {Server}; logs {LogDir}", Options.Server, logDir);
            if (!MpvNative.TryLoad(out var mpv))
            {
                Log.Fatal("{Message}", mpv);
                return 2;
            }
            Log.Information("{Mpv}", mpv);

            var builder = AppBuilder.Configure<App>().UsePlatformDetect();
            // Phase 0: desktop OpenGL (WGL) gave 44–62 fps through mpv vs ~28 with ANGLE.
            if (OperatingSystem.IsWindows()) builder = builder.With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Wgl] });
            return builder.StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            Log.Information("Player stopped");
            Log.CloseAndFlush();
        }
    }
}

internal sealed class App : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // REST calls carry their own timeouts; the event stream stays open indefinitely.
            var server = new HttpClient { BaseAddress = Program.Options.Server, Timeout = Timeout.InfiniteTimeSpan };
            var webhook = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            // The quit-password check must not keep the admin cookie the login endpoint hands out.
            var guard = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = Program.Options.Server };
            desktop.MainWindow = new PlayerWindow(Program.Options, server, webhook, guard);
            desktop.Exit += (_, _) =>
            {
                server.Dispose();
                webhook.Dispose();
                guard.Dispose();
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
