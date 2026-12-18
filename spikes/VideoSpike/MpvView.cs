using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;
using static VideoSpike.MpvNative;

namespace VideoSpike;

/// <summary>
/// Avalonia OpenGL control that lets mpv render decoded frames straight into the control's
/// framebuffer. Other Avalonia controls layered above it are composited on the GPU, so
/// overlays never fight a native video surface.
/// </summary>
internal sealed class MpvView : OpenGlControlBase
{
    private readonly MpvPlayer _player;
    private IntPtr _renderCtx;
    private GetProcAddressFn? _procFn;   // kept alive while mpv holds the pointer
    private UpdateFn? _updateFn;

    public bool FlipY { get; set; } = true;
    public long RenderedFrames;
    public string GlInfo { get; private set; } = "";

    public MpvView(MpvPlayer player) => _player = player;

    /// <summary>Raised once the mpv render context exists; only then may files be loaded.</summary>
    public event Action? Ready;

    protected override void OnOpenGlInit(GlInterface gl)
    {
        GlInfo = $"{GlVersion.Type} {GlVersion.Major}.{GlVersion.Minor}";
        Console.WriteLine($"[gl] init: {GlInfo}");
        try
        {
            CreateRenderContext(gl);
            Console.WriteLine("[gl] mpv render context created");
            Ready?.Invoke();
        }
        catch (Exception ex) { Console.WriteLine($"[gl] init failed: {ex}"); }
    }

    protected override void OnOpenGlLost() => Console.WriteLine("[gl] context lost");

    private unsafe void CreateRenderContext(GlInterface gl)
    {
        _procFn = (_, name) => gl.GetProcAddress(Marshal.PtrToStringAnsi(name)!);

        var apiType = Marshal.StringToHGlobalAnsi("opengl");
        try
        {
            var init = new MpvOpenGlInitParams { GetProcAddress = Marshal.GetFunctionPointerForDelegate(_procFn) };
            var p = stackalloc MpvRenderParam[3];
            p[0] = new MpvRenderParam(MPV_RENDER_PARAM_API_TYPE, apiType);
            p[1] = new MpvRenderParam(MPV_RENDER_PARAM_OPENGL_INIT_PARAMS, (IntPtr)(&init));
            p[2] = new MpvRenderParam(MPV_RENDER_PARAM_INVALID, IntPtr.Zero);
            var r = mpv_render_context_create(out _renderCtx, _player.Handle, p);
            if (r < 0) throw new InvalidOperationException($"mpv_render_context_create: {ErrorString(r)} (GL: {GlInfo})");
        }
        finally { Marshal.FreeHGlobal(apiType); }

        // Called on an mpv thread: only schedule a repaint, never render here.
        _updateFn = _ => Dispatcher.UIThread.Post(RequestNextFrameRendering, DispatcherPriority.Render);
        mpv_render_context_set_update_callback(_renderCtx, _updateFn, IntPtr.Zero);
        RequestNextFrameRendering();
    }

    protected override unsafe void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_renderCtx == IntPtr.Zero) return;
        mpv_render_context_update(_renderCtx);

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var fbo = new MpvOpenGlFbo
        {
            Fbo = fb,
            W = Math.Max(1, (int)(Bounds.Width * scale)),
            H = Math.Max(1, (int)(Bounds.Height * scale)),
        };
        var flip = FlipY ? 1 : 0;
        var block = 0;   // never stall Avalonia's render thread waiting for a frame's display time
        var p = stackalloc MpvRenderParam[4];
        p[0] = new MpvRenderParam(MPV_RENDER_PARAM_OPENGL_FBO, (IntPtr)(&fbo));
        p[1] = new MpvRenderParam(MPV_RENDER_PARAM_FLIP_Y, (IntPtr)(&flip));
        p[2] = new MpvRenderParam(MPV_RENDER_PARAM_BLOCK_FOR_TARGET_TIME, (IntPtr)(&block));
        p[3] = new MpvRenderParam(MPV_RENDER_PARAM_INVALID, IntPtr.Zero);
        mpv_render_context_render(_renderCtx, p);
        Interlocked.Increment(ref RenderedFrames);
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        if (_renderCtx == IntPtr.Zero) return;
        mpv_render_context_set_update_callback(_renderCtx, null, IntPtr.Zero);
        mpv_render_context_free(_renderCtx);   // must happen before mpv_terminate_destroy
        _renderCtx = IntPtr.Zero;
    }
}
