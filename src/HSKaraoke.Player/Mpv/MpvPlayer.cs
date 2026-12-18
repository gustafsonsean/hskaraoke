using System.Globalization;
using System.Runtime.InteropServices;
using Serilog;
using static HSKaraoke.Player.Mpv.MpvNative;

namespace HSKaraoke.Player.Mpv;

internal enum MpvEndReason
{
    /// <summary>The file played to its natural end.</summary>
    Eof,
    /// <summary>Stopped or replaced on purpose.</summary>
    Stopped,
    Error,
}

/// <summary>
/// Owns the mpv core: options, commands, properties and the event thread. Events are raised on the
/// mpv event thread; callers marshal to the UI thread.
/// </summary>
internal sealed class MpvPlayer : IDisposable
{
    private static readonly ILogger Log = Serilog.Log.ForContext<MpvPlayer>();
    private readonly Thread _eventThread;
    private volatile bool _disposed;

    public IntPtr Handle { get; }

    /// <summary>A file finished. The error text is set for <see cref="MpvEndReason.Error"/>.</summary>
    public event Action<MpvEndReason, string?>? EndFile;

    public event Action? FileLoaded;

    public MpvPlayer(string hwdec, string? audioDevice, bool mute = false)
    {
        Handle = mpv_create();
        if (Handle == IntPtr.Zero) throw new InvalidOperationException("mpv_create failed");

        SetOption("vo", "libmpv");          // frames go to our OpenGL control
        SetOption("hwdec", hwdec);          // auto-safe → D3D11VA on Windows, VAAPI on Linux
        SetOption("idle", "yes");           // stay alive with no file loaded
        SetOption("keep-open", "no");       // natural end → END_FILE(eof)
        SetOption("osc", "no");
        SetOption("input-default-bindings", "no");
        SetOption("input-vo-keyboard", "no");
        SetOption("terminal", "no");
        SetOption("audio-display", "no");
        if (!string.IsNullOrWhiteSpace(audioDevice)) SetOption("audio-device", audioDevice);
        if (mute) SetOption("mute", "yes");

        Check(mpv_initialize(Handle), "mpv_initialize");
        mpv_request_log_messages(Handle, "warn");

        _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv-events" };
        _eventThread.Start();
    }

    public void Command(params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        var arr = IntPtr.Zero;
        try
        {
            for (var i = 0; i < args.Length; i++) ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            arr = Marshal.AllocHGlobal(IntPtr.Size * ptrs.Length);
            Marshal.Copy(ptrs, 0, arr, ptrs.Length);
            var r = mpv_command(Handle, arr);
            if (r < 0) Log.Warning("mpv command {Command} failed: {Error}", string.Join(' ', args), ErrorString(r));
        }
        finally
        {
            if (arr != IntPtr.Zero) Marshal.FreeHGlobal(arr);
            foreach (var p in ptrs) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    public string? Get(string name)
    {
        var p = mpv_get_property_string(Handle, name);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { mpv_free(p); }
    }

    public double? GetDouble(string name) =>
        double.TryParse(Get(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    public void SetProperty(string name, string value)
    {
        var r = mpv_set_property_string(Handle, name, value);
        if (r < 0) Log.Warning("mpv set {Name}={Value} failed: {Error}", name, value, ErrorString(r));
    }

    private void SetOption(string name, string value)
    {
        var r = mpv_set_option_string(Handle, name, value);
        if (r < 0) Log.Warning("mpv option {Name}={Value} failed: {Error}", name, value, ErrorString(r));
    }

    private static void Check(int r, string what)
    {
        if (r < 0) throw new InvalidOperationException($"{what} failed: {ErrorString(r)}");
    }

    private void EventLoop()
    {
        while (!_disposed)
        {
            var p = mpv_wait_event(Handle, 1.0);
            if (p == IntPtr.Zero) continue;
            var ev = Marshal.PtrToStructure<Event>(p);
            try
            {
                switch (ev.EventId)
                {
                    case EventShutdown:
                        return;
                    case EventFileLoaded:
                        FileLoaded?.Invoke();
                        break;
                    case EventEndFile:
                        var end = Marshal.PtrToStructure<EventEndFileData>(ev.Data);
                        var reason = end.Reason switch
                        {
                            EndFileEof => MpvEndReason.Eof,
                            EndFileError => MpvEndReason.Error,
                            _ => MpvEndReason.Stopped,
                        };
                        EndFile?.Invoke(reason, reason == MpvEndReason.Error ? ErrorString(end.Error) : null);
                        break;
                    case EventLogMessage:
                        var msg = Marshal.PtrToStructure<EventLogMessageData>(ev.Data);
                        Log.Warning("mpv [{Prefix}] {Text}", Marshal.PtrToStringUTF8(msg.Prefix), Marshal.PtrToStringUTF8(msg.Text)?.TrimEnd());
                        break;
                }
            }
#pragma warning disable CA1031 // a handler bug must not kill the event thread
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Log.Error(ex, "mpv event handler failed");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        mpv_wakeup(Handle);
        _eventThread.Join(2000);
        mpv_terminate_destroy(Handle);
    }
}
