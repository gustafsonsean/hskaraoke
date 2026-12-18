using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;
using Serilog;
using static HSKaraoke.Player.Mpv.MpvNative;

namespace HSKaraoke.Player.Mpv;

/// <summary>
/// Avalonia OpenGL control that mpv renders decoded frames into. Overlay controls above it are
/// composited on the GPU, so nothing fights a native video surface. Settings proven in the
/// Phase 0 spike: render without blocking for the frame's target time, flip Y.
/// </summary>
internal sealed class MpvView : OpenGlControlBase
{
    private static readonly ILogger Log = Serilog.Log.ForContext<MpvView>();
    private readonly MpvPlayer _player;
    private IntPtr _renderCtx;
    private GCHandle _self;
    private GlInterface? _gl;

    public long RenderedFrames;

    public string GlInfo { get; private set; } = "";

    /// <summary>True once the mpv render context exists; files may only be loaded after this.</summary>
    public bool IsReady => _renderCtx != IntPtr.Zero;

    public event Action? Ready;

    public MpvView(MpvPlayer player) => _player = player;

    protected override void OnOpenGlInit(GlInterface gl)
    {
        GlInfo = $"{GlVersion.Type} {GlVersion.Major}.{GlVersion.Minor}";
        _gl = gl;
        try
        {
            CreateRenderContext();
            Log.Information("mpv render context created on {Gl}", GlInfo);
            Ready?.Invoke();
        }
#pragma warning disable CA1031 // reported to the window, which shows the error
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Error(ex, "mpv render context failed on {Gl}", GlInfo);
        }
    }

    protected override void OnOpenGlLost() => Log.Warning("OpenGL context lost");

    private unsafe void CreateRenderContext()
    {
        _self = GCHandle.Alloc(this);
        var apiType = Marshal.StringToHGlobalAnsi("opengl");
        try
        {
            var init = new OpenGlInitParams
            {
                GetProcAddress = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr>)&GetProcAddress,
                GetProcAddressCtx = GCHandle.ToIntPtr(_self),
            };
            var p = stackalloc RenderParam[3];
            p[0] = new RenderParam(RenderParamApiType, apiType);
            p[1] = new RenderParam(RenderParamOpenGlInitParams, (IntPtr)(&init));
            p[2] = new RenderParam(RenderParamInvalid, IntPtr.Zero);
            var r = mpv_render_context_create(out _renderCtx, _player.Handle, p);
            if (r < 0) throw new InvalidOperationException($"mpv_render_context_create: {ErrorString(r)} (GL {GlInfo})");
        }
        finally { Marshal.FreeHGlobal(apiType); }

        mpv_render_context_set_update_callback(_renderCtx, &OnMpvUpdate, GCHandle.ToIntPtr(_self));
        RequestNextFrameRendering();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static IntPtr GetProcAddress(IntPtr ctx, IntPtr name)
    {
        var view = (MpvView)GCHandle.FromIntPtr(ctx).Target!;
        return view._gl!.GetProcAddress(Marshal.PtrToStringAnsi(name)!);
    }

    /// <summary>Called on an mpv thread: only schedule a repaint, never render here.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnMpvUpdate(IntPtr ctx)
    {
        var view = (MpvView)GCHandle.FromIntPtr(ctx).Target!;
        Dispatcher.UIThread.Post(view.RequestNextFrameRendering, DispatcherPriority.Render);
    }

    protected override unsafe void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_renderCtx == IntPtr.Zero) return;
        mpv_render_context_update(_renderCtx);

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var fbo = new OpenGlFbo
        {
            Fbo = fb,
            W = Math.Max(1, (int)(Bounds.Width * scale)),
            H = Math.Max(1, (int)(Bounds.Height * scale)),
        };
        var flip = 1;
        var block = 0;
        var p = stackalloc RenderParam[4];
        p[0] = new RenderParam(RenderParamOpenGlFbo, (IntPtr)(&fbo));
        p[1] = new RenderParam(RenderParamFlipY, (IntPtr)(&flip));
        p[2] = new RenderParam(RenderParamBlockForTargetTime, (IntPtr)(&block));
        p[3] = new RenderParam(RenderParamInvalid, IntPtr.Zero);
        _ = mpv_render_context_render(_renderCtx, p);
        Interlocked.Increment(ref RenderedFrames);
    }

    protected override unsafe void OnOpenGlDeinit(GlInterface gl)
    {
        if (_renderCtx != IntPtr.Zero)
        {
            mpv_render_context_set_update_callback(_renderCtx, null, IntPtr.Zero);
            mpv_render_context_free(_renderCtx);   // before mpv_terminate_destroy
            _renderCtx = IntPtr.Zero;
        }
        if (_self.IsAllocated) _self.Free();
    }
}
