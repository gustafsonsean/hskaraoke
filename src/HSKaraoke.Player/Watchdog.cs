using System.Diagnostics;
using Serilog;

namespace HSKaraoke.Player;

/// <summary>
/// <c>--watchdog</c>: runs the player as a child process and starts it again if it crashes.
/// A deliberate quit (exit code 0) ends the watchdog too. Used by the Windows logon task;
/// on Linux the systemd user service does the same job with Restart=on-failure.
/// </summary>
internal static class Watchdog
{
    /// <summary>Exit codes that mean "don't restart": 0 quit, 1 another player running, 2 libmpv missing.</summary>
    public static bool IsFinal(int exitCode) => exitCode is 0 or 1 or 2;

    public static readonly TimeSpan MinDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromMinutes(1);

    /// <summary>A run longer than this counts as healthy and resets the back-off.</summary>
    public static readonly TimeSpan HealthyRun = TimeSpan.FromMinutes(5);

    /// <summary>Back-off before the next start: doubles while the player keeps crashing quickly.</summary>
    public static TimeSpan NextDelay(TimeSpan previous, TimeSpan ranFor) =>
        ranFor >= HealthyRun || previous <= TimeSpan.Zero ? MinDelay : TimeSpan.FromTicks(Math.Min(previous.Ticks * 2, MaxDelay.Ticks));

    public static int Run(string[] childArgs)
    {
        using var single = new Mutex(true, @"Local\HSKaraoke.Player.Watchdog", out var first);
        if (!first)
        {
            Log.Warning("Another player watchdog is already running; exiting");
            return 1;
        }

        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the player executable.");
        var delay = TimeSpan.Zero;
        while (true)
        {
            var started = Stopwatch.StartNew();
            int code;
            try
            {
                var info = new ProcessStartInfo(exe) { UseShellExecute = false };
                foreach (var a in childArgs) info.ArgumentList.Add(a);
                using var child = Process.Start(info) ?? throw new InvalidOperationException("Process.Start returned null.");
                Log.Information("Watchdog started player (pid {Pid})", child.Id);
                child.WaitForExit();
                code = child.ExitCode;
            }
#pragma warning disable CA1031 // keep trying: the TV must come back on its own
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Log.Error(ex, "Watchdog could not start the player");
                code = -1;
            }

            if (IsFinal(code))
            {
                Log.Information("Player exited with code {Code}; watchdog stopping", code);
                return code;
            }
            delay = NextDelay(delay, started.Elapsed);
            Log.Warning("Player exited with code {Code} after {RanFor}; restarting in {Delay}", code, started.Elapsed, delay);
            Thread.Sleep(delay);
        }
    }
}
