using System.Reflection;
using System.Runtime.InteropServices;

namespace VideoSpike;

/// <summary>Minimal P/Invoke surface for libmpv (client API 2.x + render API).</summary>
internal static class MpvNative
{
    private const string Lib = "mpv";

    // mpv_render_param_type (render.h)
    public const int MPV_RENDER_PARAM_INVALID = 0;
    public const int MPV_RENDER_PARAM_API_TYPE = 1;
    public const int MPV_RENDER_PARAM_OPENGL_INIT_PARAMS = 2;
    public const int MPV_RENDER_PARAM_OPENGL_FBO = 3;
    public const int MPV_RENDER_PARAM_FLIP_Y = 4;
    public const int MPV_RENDER_PARAM_BLOCK_FOR_TARGET_TIME = 12;

    // mpv_event_id (client.h)
    public const int MPV_EVENT_NONE = 0;
    public const int MPV_EVENT_SHUTDOWN = 1;
    public const int MPV_EVENT_END_FILE = 7;
    public const int MPV_EVENT_FILE_LOADED = 8;

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvRenderParam
    {
        public int Type;
        public IntPtr Data;
        public MpvRenderParam(int type, IntPtr data) { Type = type; Data = data; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvOpenGlInitParams
    {
        public IntPtr GetProcAddress;
        public IntPtr GetProcAddressCtx;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvOpenGlFbo
    {
        public int Fbo;
        public int W;
        public int H;
        public int InternalFormat;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr GetProcAddressFn(IntPtr ctx, IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void UpdateFn(IntPtr ctx);

    static MpvNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(MpvNative).Assembly, Resolve);
    }

    /// <summary>Candidate file names for libmpv on Windows and Linux.</summary>
    private static readonly string[] Candidates =
        OperatingSystem.IsWindows() ? ["libmpv-2.dll", "mpv-2.dll", "mpv-1.dll"]
        : OperatingSystem.IsMacOS() ? ["libmpv.2.dylib", "libmpv.dylib"]
        : ["libmpv.so.2", "libmpv.so"];

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        foreach (var c in Candidates)
        {
            if (NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, c), out var h)) return h;
            if (NativeLibrary.TryLoad(c, asm, path, out h)) return h;
        }
        return IntPtr.Zero;
    }

    public static bool TryLoad(out string message)
    {
        try
        {
            var v = mpv_client_api_version();
            message = $"libmpv client API {v >> 16}.{v & 0xFFFF}";
            return true;
        }
        catch (DllNotFoundException)
        {
            message = $"libmpv not found. Put one of [{string.Join(", ", Candidates)}] next to the exe ({AppContext.BaseDirectory}) or on PATH.";
            return false;
        }
    }

    [DllImport(Lib)] public static extern ulong mpv_client_api_version();
    [DllImport(Lib)] public static extern IntPtr mpv_create();
    [DllImport(Lib)] public static extern int mpv_initialize(IntPtr ctx);
    [DllImport(Lib)] public static extern void mpv_terminate_destroy(IntPtr ctx);
    [DllImport(Lib)] public static extern int mpv_set_option_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);
    [DllImport(Lib)] public static extern int mpv_set_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);
    [DllImport(Lib)] public static extern int mpv_command(IntPtr ctx, IntPtr args);
    [DllImport(Lib)] public static extern IntPtr mpv_get_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] public static extern void mpv_free(IntPtr data);
    [DllImport(Lib)] public static extern IntPtr mpv_error_string(int error);
    [DllImport(Lib)] public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);
    [DllImport(Lib)] public static extern void mpv_wakeup(IntPtr ctx);

    [DllImport(Lib)] public static extern unsafe int mpv_render_context_create(out IntPtr res, IntPtr mpv, MpvRenderParam* parameters);
    [DllImport(Lib)] public static extern void mpv_render_context_set_update_callback(IntPtr ctx, UpdateFn? callback, IntPtr callbackCtx);
    [DllImport(Lib)] public static extern ulong mpv_render_context_update(IntPtr ctx);
    [DllImport(Lib)] public static extern unsafe int mpv_render_context_render(IntPtr ctx, MpvRenderParam* parameters);
    [DllImport(Lib)] public static extern void mpv_render_context_free(IntPtr ctx);

    public static string ErrorString(int code) => Marshal.PtrToStringUTF8(mpv_error_string(code)) ?? code.ToString();
}
