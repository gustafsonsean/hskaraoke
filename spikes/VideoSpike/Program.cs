using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace VideoSpike;

internal sealed record SpikeOptions(string Source, bool Windowed, bool Wgl, string Hwdec, bool Loop);

internal static class Program
{
    public static SpikeOptions Options { get; private set; } = null!;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine("""
                VideoSpike [file-or-url] [--windowed] [--wgl] [--hwdec=auto-safe|no|d3d11va|...] [--no-loop]
                  No source → mpv's built-in 1080p60 test pattern (checks rendering, not GPU decoding).
                  --wgl      Use desktop OpenGL (WGL) instead of Avalonia's default ANGLE/EGL on Windows.
                """);
            return 0;
        }

        var source = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "av://lavfi:testsrc2=size=1920x1080:rate=60";
        Options = new SpikeOptions(
            source,
            args.Contains("--windowed"),
            args.Contains("--wgl"),
            args.FirstOrDefault(a => a.StartsWith("--hwdec="))?["--hwdec=".Length..] ?? "auto-safe",
            !args.Contains("--no-loop"));

        if (!MpvNative.TryLoad(out var msg)) { Console.Error.WriteLine(msg); return 2; }
        Console.WriteLine(msg);

        var builder = AppBuilder.Configure<App>().UsePlatformDetect();
        if (Options.Wgl)
            builder = builder.With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Wgl] });
        return builder.StartWithClassicDesktopLifetime(args);
    }
}

internal sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(Program.Options);
        base.OnFrameworkInitializationCompleted();
    }
}
