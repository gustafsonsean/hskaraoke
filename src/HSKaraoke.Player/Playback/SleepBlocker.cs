using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Serilog;

namespace HSKaraoke.Player.Playback;

/// <summary>
/// Keeps the PC and the display awake while the player runs (the idle QR screen must stay up).
/// Windows: SetThreadExecutionState on the UI thread. Linux: a systemd-inhibit child process.
/// </summary>
internal sealed partial class SleepBlocker : IDisposable
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;
    private static readonly ILogger Log = Serilog.Log.ForContext<SleepBlocker>();

    private Process? _inhibitor;

    /// <summary>Call on the UI thread (the Windows request belongs to the calling thread).</summary>
    public void Start()
    {
        if (OperatingSystem.IsWindows())
        {
            if (SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired) == 0)
                Log.Warning("SetThreadExecutionState failed; the PC may sleep");
            else
                Log.Information("Sleep and screen blanking blocked");
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                _inhibitor = Process.Start(new ProcessStartInfo("systemd-inhibit",
                    ["--what=idle:sleep", "--who=HS Karaoke", "--why=Karaoke player on screen", "--mode=block", "sleep", "infinity"])
                {
                    UseShellExecute = false,
                });
                Log.Information("Sleep blocked with systemd-inhibit");
            }
            catch (Win32Exception ex)
            {
                Log.Warning("systemd-inhibit unavailable ({Error}); the PC may sleep", ex.Message);
            }
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) _ = SetThreadExecutionState(EsContinuous);
        if (_inhibitor is { HasExited: false })
        {
            _inhibitor.Kill();
            _inhibitor.Dispose();
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);
}
