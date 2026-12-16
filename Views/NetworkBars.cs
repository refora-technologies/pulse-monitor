using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Pulse.Views;

/// <summary>
/// Amounts over time for the Network page: a bar per stretch of time, what was received with what
/// was sent on top of it. Drawn, like the window's other graphs.
/// </summary>
public sealed class NetworkBars : FrameworkElement
{
    public static readonly DependencyProperty BarsProperty = DependencyProperty.Register(
        nameof(Bars), typeof(IReadOnlyList<(long Down, long Up)>), typeof(NetworkBars),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// Oldest first.
    public IReadOnlyList<(long Down, long Up)>? Bars
    {
        get => (IReadOnlyList<(long Down, long Up)>?)GetValue(BarsProperty);
        set => SetValue(BarsProperty, value);
    }

    /// The bar under the mouse, or -1. The page shows that stretch's time and amounts.
    public event Action<int>? Pointed;

    private static readonly Brush Received = Frozen(0xFF, 0xA7, 0x8B, 0xFA), Sent = Frozen(0xFF, 0x22, 0xD3, 0xEE), Floor = Frozen(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly Brush Under = Frozen(0x12, 0xFF, 0xFF, 0xFF);
    private static readonly Pen Guide = Line(0x1C);

    private int _pointed = -1;

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int n = Bars?.Count ?? 0;
        PointAt(n == 0 || ActualWidth <= 0 ? -1 : Math.Clamp((int)(e.GetPosition(this).X / ActualWidth * n), 0, n - 1));
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e) { base.OnMouseLeave(e); PointAt(-1); }

    private void PointAt(int at)
    {
        if (at == _pointed) return;
        _pointed = at;
        Pointed?.Invoke(at);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, w, h));     // so the whole area takes the mouse

        for (int q = 0; q < 4; q++)
        {
            double y = Math.Round(h * q / 4) + 0.5;
            dc.DrawLine(Guide, new Point(0, y), new Point(w, y));
        }
        dc.DrawRectangle(Floor, null, new Rect(0, h - 1, w, 1));

        if (Bars is not { Count: > 0 } bars) return;
        double top = Math.Max(1, bars.Max(b => (double)b.Down + b.Up));
        double step = w / bars.Count, gap = step >= 6 ? Math.Min(4, step * 0.25) : step >= 3 ? 1 : 0;

        for (int i = 0; i < bars.Count; i++)
        {
            if (i == _pointed) dc.DrawRectangle(Under, null, new Rect(i * step, 0, step, h));
            var (down, up) = bars[i];
            if (down + up <= 0) continue;

            double x = i * step + gap / 2, width = Math.Max(1, step - gap);
            // Something is never drawn as nothing: the least is a line along the floor.
            double total = Math.Max(1.5, (down + up) / top * (h - 1)), received = total * down / (down + up);
            dc.DrawRectangle(Received, null, new Rect(x, h - 1 - received, width, received));
            dc.DrawRectangle(Sent, null, new Rect(x, h - 1 - total, width, total - received));
        }
    }

    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen Line(byte a)
    {
        var pen = new Pen(Frozen(a, 0xFF, 0xFF, 0xFF), 1);
        pen.Freeze();
        return pen;
    }
}
