using System.Runtime.InteropServices;
using static VideoSpike.MpvNative;

namespace VideoSpike;

/// <summary>Owns the mpv core handle: options, commands, properties and the event loop.</summary>
internal sealed class MpvPlayer : IDisposable
{
    public IntPtr Handle { get; }
    private readonly Thread _eventThread;
    private volatile bool _disposed;

    public event Action<string>? Log;

    public MpvPlayer(string hwdec, bool loop)
    {
        Handle = mpv_create();
        if (Handle == IntPtr.Zero) throw new InvalidOperationException("mpv_create failed");

        Set("vo", "libmpv");            // render through our OpenGL control
        Set("hwdec", hwdec);            // auto-safe → D3D11VA on Windows, VAAPI on Linux
        Set("keep-open", "yes");
        Set("loop-file", loop ? "inf" : "no");
        Set("osc", "no");
        Set("input-default-bindings", "no");
        Set("terminal", "yes");
        Set("msg-level", "all=warn");

        Check(mpv_initialize(Handle), "mpv_initialize");

        _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv-events" };
        _eventThread.Start();
    }

    private void Set(string name, string value)
    {
        var r = mpv_set_option_string(Handle, name, value);
        if (r < 0) Console.Error.WriteLine($"mpv option {name}={value} failed: {ErrorString(r)}");
    }

    private static void Check(int r, string what)
    {
        if (r < 0) throw new InvalidOperationException($"{what} failed: {ErrorString(r)}");
    }

    public void Command(params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++) ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            var arr = Marshal.AllocHGlobal(IntPtr.Size * ptrs.Length);
            try
            {
                Marshal.Copy(ptrs, 0, arr, ptrs.Length);
                var r = mpv_command(Handle, arr);
                if (r < 0) Log?.Invoke($"command {string.Join(' ', args)} failed: {ErrorString(r)}");
            }
            finally { Marshal.FreeHGlobal(arr); }
        }
        finally
        {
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

    public void SetProperty(string name, string value) => mpv_set_property_string(Handle, name, value);

    private void EventLoop()
    {
        while (!_disposed)
        {
            var ev = mpv_wait_event(Handle, 1.0);
            if (ev == IntPtr.Zero) continue;
            var id = Marshal.ReadInt32(ev);
            switch (id)
            {
                case MPV_EVENT_SHUTDOWN: return;
                case MPV_EVENT_FILE_LOADED: Log?.Invoke("file loaded"); break;
                case MPV_EVENT_END_FILE: Log?.Invoke("end of file"); break;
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
