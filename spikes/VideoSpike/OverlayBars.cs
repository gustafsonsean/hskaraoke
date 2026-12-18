using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace VideoSpike;

/// <summary>
/// Stand-in for the real spectrum overlay: two sets of 48 animated, translucent bars
/// redrawn every display frame. Exercises the same compositing path the karaoke
/// visualizer will use, on top of live video.
/// </summary>
internal sealed class OverlayBars : Control
{
    private const int Bands = 48;
    private static readonly IBrush Song = new SolidColorBrush(Color.FromArgb(150, 0x22, 0xD3, 0xEE));
    private static readonly IBrush Mic = new SolidColorBrush(Color.FromArgb(150, 0xF0, 0x4F, 0xB0));
    private static readonly IBrush Strip = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0));
    private readonly DateTime _start = DateTime.UtcNow;
    public long Frames;

    public OverlayBars()
    {
        IsHitTestVisible = false;
        AttachedToVisualTree += (_, _) => Tick(TimeSpan.Zero);
    }

    private void Tick(TimeSpan _)
    {
        InvalidateVisual();
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Tick);
    }

    public override void Render(DrawingContext ctx)
    {
        Frames++;
        var t = (DateTime.UtcNow - _start).TotalSeconds;
        var w = Bounds.Width;
        var h = Bounds.Height;
        ctx.FillRectangle(Strip, new Rect(0, 0, w, h));
        var bw = w / Bands;
        for (var i = 0; i < Bands; i++)
        {
            var a = 0.5 + 0.5 * Math.Sin(t * 3.1 + i * 0.35) * Math.Cos(t * 0.7 + i * 0.11);
            var b = 0.5 + 0.5 * Math.Sin(t * 4.3 + i * 0.27 + 1.3);
            var ha = a * h * 0.9;
            var hb = b * h * 0.7;
            ctx.FillRectangle(Song, new Rect(i * bw + 1, h - ha, bw - 2, ha));
            ctx.FillRectangle(Mic, new Rect(i * bw + bw * 0.25, h - hb, bw * 0.5, hb));
        }
    }
}
