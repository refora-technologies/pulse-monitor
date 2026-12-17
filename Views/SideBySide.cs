using System.Windows;
using System.Windows.Controls;
using Size = System.Windows.Size;

namespace Pulse.Views;

/// <summary>
/// Two things next to each other where there is room for both, and one under the other where
/// there is not, so a small window cuts nothing off.
/// </summary>
public sealed class SideBySide : System.Windows.Controls.Panel
{
    /// The space between the two, across or down.
    public double Gap { get; set; } = 24;
    public double RowGap { get; set; } = 10;

    /// Above zero, both get the same width, and neither is ever narrower than this beside the
    /// other. At zero each takes the room it needs, the second one against the right edge.
    public double Halves { get; set; }

    private bool _beside;

    private (UIElement? First, UIElement? Second) Both() =>
        (Children.Count > 0 ? Children[0] : null, Children.Count > 1 ? Children[1] : null);

    protected override Size MeasureOverride(Size available)
    {
        var (a, b) = Both();
        if (a is null || b is null) { a?.Measure(available); return a?.DesiredSize ?? default; }
        double width = available.Width, height = double.PositiveInfinity;

        if (Halves > 0) _beside = width >= 2 * Halves + Gap;
        else
        {
            a.Measure(new Size(double.PositiveInfinity, height));
            b.Measure(new Size(double.PositiveInfinity, height));
            _beside = b.DesiredSize.Width == 0 || a.DesiredSize.Width + Gap + b.DesiredSize.Width <= width;
        }

        if (_beside && Halves > 0 && !double.IsInfinity(width))
        {
            var half = new Size((width - Gap) / 2, height);
            a.Measure(half); b.Measure(half);
        }
        else if (!_beside)
        {
            a.Measure(new Size(width, height)); b.Measure(new Size(width, height));
        }
        double wanted = _beside ? a.DesiredSize.Width + Gap + b.DesiredSize.Width : Math.Max(a.DesiredSize.Width, b.DesiredSize.Width);
        return new Size(double.IsInfinity(width) ? wanted : width, _beside
            ? Math.Max(a.DesiredSize.Height, b.DesiredSize.Height)
            : a.DesiredSize.Height + RowGap + b.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var (a, b) = Both();
        if (a is null || b is null) { a?.Arrange(new Rect(final)); return final; }
        if (!_beside)
        {
            a.Arrange(new Rect(0, 0, final.Width, a.DesiredSize.Height));
            b.Arrange(new Rect(0, a.DesiredSize.Height + RowGap, final.Width, b.DesiredSize.Height));
        }
        else if (Halves > 0)
        {
            double half = Math.Max(0, (final.Width - Gap) / 2);
            a.Arrange(new Rect(0, 0, half, final.Height));
            b.Arrange(new Rect(half + Gap, 0, half, final.Height));
        }
        else
        {
            double w = Math.Min(final.Width, b.DesiredSize.Width);
            a.Arrange(new Rect(0, 0, Math.Max(0, final.Width - w), final.Height));
            b.Arrange(new Rect(final.Width - w, 0, w, final.Height));
        }
        return final;
    }
}
