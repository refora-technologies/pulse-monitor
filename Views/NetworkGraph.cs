using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Pulse.Views;

/// One colour of a <see cref="NetworkGraph"/>: an amount for every bar.
public sealed record GraphSeries(Brush Fill, IReadOnlyList<long> Values);

/// <summary>
/// Amounts over time for the Network page: a bar per stretch of time, its parts stacked. The mouse
/// on a bar asks for its figures, and a drag across some, or a click on one, asks for that stretch
/// alone. Drawn, like the window's other graphs.
/// </summary>
public sealed class NetworkGraph : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series), typeof(IReadOnlyList<GraphSeries>), typeof(NetworkGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// From the floor up, all with as many values, oldest first.
    public IReadOnlyList<GraphSeries>? Series
    {
        get => (IReadOnlyList<GraphSeries>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public static readonly DependencyProperty TopProperty = DependencyProperty.Register(
        nameof(Top), typeof(double), typeof(NetworkGraph),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// The amount at the graph's upper edge.
    public double Top
    {
        get => (double)GetValue(TopProperty);
        set => SetValue(TopProperty, value);
    }

    public static readonly DependencyProperty CanZoomProperty = DependencyProperty.Register(
        nameof(CanZoom), typeof(bool), typeof(NetworkGraph), new FrameworkPropertyMetadata(false));

    public bool CanZoom
    {
        get => (bool)GetValue(CanZoomProperty);
        set => SetValue(CanZoomProperty, value);
    }

    /// The bar under the mouse and where its middle is, or -1.
    public event Action<int, double>? Pointed;

    /// The first and last bar of the stretch asked for.
    public event Action<int, int>? Ranged;

    private static readonly Brush Floor = Solid(0x24, 0xFF, 0xFF, 0xFF), Under = Solid(0x12, 0xFF, 0xFF, 0xFF), Chosen = Solid(0x30, 0xA7, 0x8B, 0xFA);
    private static readonly Pen Guide = new(Solid(0x14, 0xFF, 0xFF, 0xFF), 1);
    static NetworkGraph() => Guide.Freeze();

    private int _pointed = -1, _from = -1;

    private int Count => Series is { Count: > 0 } s ? s[0].Values.Count : 0;
    private int At(MouseEventArgs e) => Count == 0 || ActualWidth <= 0 ? -1 : Math.Clamp((int)(e.GetPosition(this).X / ActualWidth * Count), 0, Count - 1);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = CanZoom ? System.Windows.Input.Cursors.Hand : null;
        PointAt(At(e));
    }

    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (_from < 0) PointAt(-1); }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!CanZoom || At(e) is not (>= 0 and var at)) return;
        _from = at;
        CaptureMouse();
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        int from = _from, to = At(e);
        if (from < 0) return;
        ReleaseMouseCapture();
        if (to >= 0) Ranged?.Invoke(Math.Min(from, to), Math.Max(from, to));
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _from = -1;
        if (!IsMouseOver) PointAt(-1);
        InvalidateVisual();
    }

    private void PointAt(int at)
    {
        if (at == _pointed) return;
        _pointed = at;
        Pointed?.Invoke(at, at < 0 ? 0 : (at + 0.5) * ActualWidth / Count);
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

        int bars = Count;
        if (bars == 0) return;
        double step = w / bars, gap = step >= 8 ? 2 : step >= 4 ? 1 : 0, top = Math.Max(1, Top);

        for (int i = 0; i < bars; i++)
        {
            bool chosen = _from >= 0 && _pointed >= 0 && i >= Math.Min(_from, _pointed) && i <= Math.Max(_from, _pointed);
            if (chosen || i == _pointed) dc.DrawRectangle(chosen ? Chosen : Under, null, new Rect(i * step, 0, step, h));

            double total = 0;
            foreach (var s in Series!) total += s.Values[i];
            if (total <= 0) continue;

            // Something is never drawn as nothing: the least is a line along the floor.
            double height = Math.Max(1.5, Math.Min(1, total / top) * (h - 1)), x = i * step + gap / 2, width = Math.Max(1, step - gap), y = h - 1;
            double round = Math.Min(3, Math.Min(width / 2, height));
            dc.PushClip(new CombinedGeometry(new RectangleGeometry(new Rect(x, h - 1 - height, width, height), round, round),
                                             new RectangleGeometry(new Rect(x, h - 1 - Math.Max(0, height - round), width, Math.Max(0, height - round)))));
            int drawn = 0;
            foreach (var s in Series!)
            {
                double part = s.Values[i] / total * height;
                if (part <= 0) continue;
                // A hairline of the page between two colours, where both are tall enough to keep one.
                double between = drawn++ > 0 && part > 3 ? 1 : 0;
                dc.DrawRectangle(s.Fill, null, new Rect(x, y - part, width, part - between));
                y -= part;
            }
            dc.Pop();
        }
    }

    internal static SolidColorBrush Solid(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// A day to a row and an hour to a column, darker to brighter by how much was used: when, rather
/// than how much.
/// </summary>
public sealed class HourMap : FrameworkElement
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(
        nameof(Rows), typeof(IReadOnlyList<long[]>), typeof(HourMap),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<long[]>? Rows
    {
        get => (IReadOnlyList<long[]>?)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    /// The row, the hour and the middle of that cell, or -1.
    public event Action<int, int, Point>? Pointed;
    public event Action<int, int>? Pressed;

    // One hue, from the page's own colour up. The first is for nothing at all.
    // Public because the page shows them as the key.
    public static readonly Brush[] Shades =
    {
        NetworkGraph.Solid(0xFF, 0x1B, 0x1B, 0x22), NetworkGraph.Solid(0xFF, 0x2C, 0x26, 0x4A), NetworkGraph.Solid(0xFF, 0x46, 0x39, 0x7C),
        NetworkGraph.Solid(0xFF, 0x66, 0x52, 0xB4), NetworkGraph.Solid(0xFF, 0x8B, 0x6C, 0xF0), NetworkGraph.Solid(0xFF, 0xC0, 0xAD, 0xFC),
    };

    private static readonly Pen Around = new(NetworkGraph.Solid(0xFF, 0xEC, 0xEC, 0xF1), 1);
    static HourMap() => Around.Freeze();

    private (int Row, int Hour) _pointed = (-1, -1);

    private (int, int) At(MouseEventArgs e)
    {
        if (Rows is not { Count: > 0 } rows || ActualWidth <= 0 || ActualHeight <= 0) return (-1, -1);
        var p = e.GetPosition(this);
        return (Math.Clamp((int)(p.Y / ActualHeight * rows.Count), 0, rows.Count - 1), Math.Clamp((int)(p.X / ActualWidth * 24), 0, 23));
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); PointAt(At(e)); }
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); PointAt((-1, -1)); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { base.OnMouseLeftButtonUp(e); if (At(e) is (>= 0, _) and var (row, hour)) Pressed?.Invoke(row, hour); }

    private void PointAt((int Row, int Hour) at)
    {
        if (at == _pointed) return;
        _pointed = at;
        int rows = Rows?.Count ?? 1;
        Pointed?.Invoke(at.Row, at.Hour, at.Row < 0 ? default : new Point((at.Hour + 0.5) * ActualWidth / 24, (at.Row + 0.5) * ActualHeight / rows));
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (Rows is not { Count: > 0 } rows) return;

        double cw = w / 24, ch = h / rows.Count, most = Math.Max(1, rows.Max(r => r.Max()));
        for (int r = 0; r < rows.Count; r++)
            for (int hour = 0; hour < 24; hour++)
            {
                // By the root of the amount: one evening's download would otherwise leave every
                // other hour the same shade.
                double share = Math.Sqrt(rows[r][hour] / most);
                int shade = rows[r][hour] <= 0 ? 0 : Math.Clamp((int)Math.Ceiling(share * (Shades.Length - 1)), 1, Shades.Length - 1);
                var cell = new Rect(hour * cw + 1, r * ch + 1, Math.Max(1, cw - 2), Math.Max(1, ch - 2));
                dc.DrawRoundedRectangle(Shades[shade], _pointed == (r, hour) ? Around : null, cell, 3, 3);
            }
    }
}
