using System.Reflection;
using System.Runtime.InteropServices;

namespace HSKaraoke.Player.Mpv;

/// <summary>The part of the libmpv client + render API the player uses (64-bit only).</summary>
internal static partial class MpvNative
{
    private const string Lib = "mpv";

    // mpv_render_param_type (render.h)
    public const int RenderParamInvalid = 0;
    public const int RenderParamApiType = 1;
    public const int RenderParamOpenGlInitParams = 2;
    public const int RenderParamOpenGlFbo = 3;
    public const int RenderParamFlipY = 4;
    public const int RenderParamBlockForTargetTime = 12;

    // mpv_event_id (client.h)
    public const int EventShutdown = 1;
    public const int EventLogMessage = 2;
    public const int EventEndFile = 7;
    public const int EventFileLoaded = 8;

    // mpv_end_file_reason
    public const int EndFileEof = 0;
    public const int EndFileStop = 2;
    public const int EndFileQuit = 3;
    public const int EndFileError = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct RenderParam(int type, IntPtr data)
    {
        public int Type = type;
        public IntPtr Data = data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OpenGlInitParams
    {
        public IntPtr GetProcAddress;
        public IntPtr GetProcAddressCtx;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OpenGlFbo
    {
        public int Fbo;
        public int W;
        public int H;
        public int InternalFormat;
    }

    /// <summary>mpv_event: { int event_id; int error; uint64 reply_userdata; void* data; }</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Event
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    /// <summary>mpv_event_end_file: { int reason; int error; ... }</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EventEndFileData
    {
        public int Reason;
        public int Error;
    }

    /// <summary>mpv_event_log_message: { const char* prefix; const char* level; const char* text; int log_level; }</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EventLogMessageData
    {
        public IntPtr Prefix;
        public IntPtr Level;
        public IntPtr Text;
        public int LogLevel;
    }

    static MpvNative() => NativeLibrary.SetDllImportResolver(typeof(MpvNative).Assembly, Resolve);

    public static readonly string[] Candidates =
        OperatingSystem.IsWindows() ? ["libmpv-2.dll", "mpv-2.dll"]
        : OperatingSystem.IsMacOS() ? ["libmpv.2.dylib", "libmpv.dylib"]
        : ["libmpv.so.2", "libmpv.so"];

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        foreach (var c in Candidates)
        {
            if (NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, c), out var h)) return h;
            if (NativeLibrary.TryLoad(c, assembly, path, out h)) return h;
        }
        return IntPtr.Zero;
    }

    /// <summary>Loads libmpv and returns its client API version, or an explanation of what is missing.</summary>
    public static bool TryLoad(out string message)
    {
        if (!Environment.Is64BitProcess)
        {
            message = "The player needs a 64-bit process.";
            return false;
        }
        try
        {
            var v = mpv_client_api_version();
            message = $"libmpv client API {v >> 16}.{v & 0xFFFF}";
            return true;
        }
        catch (DllNotFoundException)
        {
            message = $"libmpv not found. Put one of [{string.Join(", ", Candidates)}] next to the player ({AppContext.BaseDirectory}) or install it (Linux: libmpv2).";
            return false;
        }
    }

    public static string ErrorString(int code) => Marshal.PtrToStringUTF8(mpv_error_string(code)) ?? code.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [LibraryImport(Lib)] public static partial ulong mpv_client_api_version();
    [LibraryImport(Lib)] public static partial IntPtr mpv_create();
    [LibraryImport(Lib)] public static partial int mpv_initialize(IntPtr ctx);
    [LibraryImport(Lib)] public static partial void mpv_terminate_destroy(IntPtr ctx);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_set_option_string(IntPtr ctx, string name, string data);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_set_property_string(IntPtr ctx, string name, string data);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial IntPtr mpv_get_property_string(IntPtr ctx, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_request_log_messages(IntPtr ctx, string minLevel);
    [LibraryImport(Lib)] public static partial int mpv_command(IntPtr ctx, IntPtr args);
    [LibraryImport(Lib)] public static partial void mpv_free(IntPtr data);
    [LibraryImport(Lib)] public static partial IntPtr mpv_error_string(int error);
    [LibraryImport(Lib)] public static partial IntPtr mpv_wait_event(IntPtr ctx, double timeout);
    [LibraryImport(Lib)] public static partial void mpv_wakeup(IntPtr ctx);

    [LibraryImport(Lib)] public static unsafe partial int mpv_render_context_create(out IntPtr res, IntPtr mpv, RenderParam* parameters);
    [LibraryImport(Lib)] public static unsafe partial void mpv_render_context_set_update_callback(IntPtr ctx, delegate* unmanaged[Cdecl]<IntPtr, void> callback, IntPtr callbackCtx);
    [LibraryImport(Lib)] public static partial ulong mpv_render_context_update(IntPtr ctx);
    [LibraryImport(Lib)] public static unsafe partial int mpv_render_context_render(IntPtr ctx, RenderParam* parameters);
    [LibraryImport(Lib)] public static partial void mpv_render_context_free(IntPtr ctx);
}
