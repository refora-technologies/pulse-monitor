using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Pulse.Models;
using Pulse.Models.Network;
using Pulse.ViewModels;
using Brush = System.Windows.Media.Brush;
using FlowDirection = System.Windows.FlowDirection;
using FontFamily = System.Windows.Media.FontFamily;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Pulse.Views;

/// <summary>
/// What is used of a limit, climbing day by day towards it, and where that is heading.
/// </summary>
public sealed class LimitGraph : FrameworkElement
{
    public static readonly DependencyProperty LineProperty = DependencyProperty.Register(
        nameof(Line), typeof(LimitLine), typeof(LimitGraph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public LimitLine? Line
    {
        get => (LimitLine?)GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    private static readonly Brush Used = NetworkGraph.Solid(0xFF, 0x8B, 0x6C, 0xF0), Under = NetworkGraph.Solid(0x28, 0x8B, 0x6C, 0xF0), Most = NetworkGraph.Solid(0xFF, 0xEB, 0x62, 0x63),
        Close = NetworkGraph.Solid(0x90, 0xD9, 0xA0, 0x33), Bright = NetworkGraph.Solid(0xFF, 0xEC, 0xEC, 0xF1), Quiet = NetworkGraph.Solid(0xFF, 0x7C, 0x7C, 0x88), Behind = NetworkGraph.Solid(0xFF, 0x15, 0x15, 0x1B);
    private static readonly Pen Guide = PenOf(NetworkGraph.Solid(0x14, 0xFF, 0xFF, 0xFF), 1), UsedPen = PenOf(Used, 2), AheadPen = PenOf(Used, 2, 0.1, 2.6), MostPen = PenOf(Most, 1.5),
        ClosePen = PenOf(Close, 1, 4, 4), Ring = PenOf(Behind, 2);

    private static Pen PenOf(Brush brush, double width, params double[] dashes)
    {
        var pen = new Pen(brush, width) { LineJoin = PenLineJoin.Round, DashCap = PenLineCap.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (dashes.Length > 0) pen.DashStyle = new DashStyle(dashes, 0);
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (Line is not { Points.Count: > 0 } line || w < 120 || h < 60) return;

        var font = new Typeface(TryFindResource("Jakarta") as FontFamily ?? new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Text(string text, Brush brush) => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, font, 10, brush, dpi);

        const double Left = 56, Bottom = 20;
        double used = line.Points[^1].Used, ahead = line.Forecast ?? used;
        // Room over the limit for its own words, and for a line that goes past it, up to a point.
        double top = Math.Max(line.Limit * 1.18, Math.Min(Math.Max(used, ahead) * 1.08, Math.Max(used * 1.08, line.Limit * 1.6)));
        double X(double at) => Left + (w - Left) * at / line.Steps;
        double Y(double amount) => h - Bottom - (h - Bottom) * Math.Min(amount, top) / top;

        for (int q = 0; q < 4; q++)
        {
            double y = Math.Round(Y(line.Limit * q / 4.0)) + 0.5;
            dc.DrawLine(Guide, new Point(Left, y), new Point(w, y));
            if (q > 0) dc.DrawText(Text(NetworkText.Plain(NetworkText.Amount(line.Limit * q / 4)), Quiet), new Point(0, y - 7));
        }

        var climb = line.Points.Select(p => new Point(X(p.At), Y(p.Used))).ToList();
        var area = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(climb[0].X, Y(0)), true, true);
            g.PolyLineTo(climb, false, false);
            g.LineTo(new Point(climb[^1].X, Y(0)), false, false);
        }
        dc.DrawGeometry(Under, null, area);
        var path = new StreamGeometry();
        using (var g = path.Open())
        {
            g.BeginFigure(climb[0], false, false);
            g.PolyLineTo(climb.Skip(1).ToList(), true, true);
        }
        dc.DrawGeometry(null, UsedPen, path);

        var now = climb[^1];
        if (line.Forecast is { } end && end > used)
        {
            // Cut where it leaves the graph, rather than bent along its edge.
            double share = end <= top ? 1 : (top - used) / (end - used);
            dc.DrawLine(AheadPen, now, new Point(now.X + (w - now.X) * share, Y(used + (end - used) * share)));
        }

        if (line.Warns)
        {
            double warn = Math.Round(Y(line.Limit / 100.0 * NetworkLimit.WarnPercent)) + 0.5;
            dc.DrawLine(ClosePen, new Point(Left, warn), new Point(w, warn));
            // Far over the limit the two lines close up, and there is no room for both to be named.
            if (warn - Y(line.Limit) > 18) dc.DrawText(Text(Lang.T("told at {0} %", NetworkLimit.WarnPercent), Quiet), new Point(Left + 6, warn - 16));
        }
        double limit = Math.Round(Y(line.Limit)) + 0.5;
        dc.DrawLine(MostPen, new Point(Left, limit), new Point(w, limit));
        dc.DrawText(Text(Lang.T("your limit, {0}", NetworkText.Plain(NetworkText.Amount(line.Limit))), Bright), new Point(Left + 6, limit - 16));

        dc.DrawEllipse(Used, Ring, now, 5, 5);
        var here = Text(NetworkText.Amount((long)used), Bright);
        // After it and under the line, or near the right edge, before it and over the line.
        dc.DrawText(here, now.X + 10 + here.Width <= w ? new Point(now.X + 10, Math.Min(h - Bottom - 15, now.Y + 6)) : new Point(now.X - 10 - here.Width, Math.Max(0, now.Y - 18)));

        dc.DrawText(Text(line.Start, Quiet), new Point(Left, h - 13));
        var last = Text(line.End, Quiet);
        var today = Text(line.Now, Quiet);
        dc.DrawText(last, new Point(w - last.Width, h - 13));
        double middle = now.X - today.Width / 2;
        if (middle > Left + 50 && middle + today.Width < w - last.Width - 12) dc.DrawText(today, new Point(middle, h - 13));
    }
}
