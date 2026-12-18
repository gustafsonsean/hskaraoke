using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using QRCoder;

namespace HSKaraoke.Player.UI;

/// <summary>Draws a QR code for <see cref="Text"/> as crisp squares (black on white, with a quiet zone).</summary>
internal sealed class QrCodeView : Control
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<QrCodeView, string?>(nameof(Text));

    private bool[,]? _modules;

    static QrCodeView() => AffectsRender<QrCodeView>(TextProperty);

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) _modules = Encode(Text);
    }

    internal static bool[,]? Encode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;   // includes a 4-module quiet zone
        var n = rows.Count;
        var m = new bool[n, n];
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
                m[y, x] = rows[y][x];
        return m;
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        context.FillRectangle(Brushes.White, new Rect(0, 0, size, size));
        if (_modules is null) return;
        var n = _modules.GetLength(0);
        var cell = size / n;
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
                if (_modules[y, x])
                    context.FillRectangle(Brushes.Black, new Rect(x * cell, y * cell, cell + 0.5, cell + 0.5));
    }
}
