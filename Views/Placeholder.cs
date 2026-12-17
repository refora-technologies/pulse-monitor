using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Size = System.Windows.Size;

namespace Pulse.Views;

/// <summary>
/// The shape of what is still being read: bars where a graph will stand, or rows where a list will.
/// </summary>
/// <remarks>It breathes while it is on show and only then: a movement nobody sees still costs the processor.</remarks>
public sealed class Placeholder : FrameworkElement
{
    /// Rows of a list rather than the bars of a graph.
    public bool Rows { get; set; }

    private const double RowHeight = 30;
    private static readonly Brush Faint = NetworkGraph.Solid(0x12, 0xFF, 0xFF, 0xFF);

    // Uneven, as real ones are.
    private static readonly double[] Shape = { .22, .30, .26, .41, .55, .47, .63, .78, .58, .66, .49, .37, .52, .71, .84, .62, .45, .38, .57, .48, .33, .42, .29, .24 };

    public Placeholder()
    {
        IsHitTestVisible = false;
        IsVisibleChanged += (_, _) => BeginAnimation(OpacityProperty, !IsVisible ? null : new DoubleAnimation(1, 0.45, TimeSpan.FromMilliseconds(800))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
    }

    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 0 : available.Width, Rows ? RowHeight * 5 : 0);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 40 || h < 20) return;
        if (Rows)
        {
            for (int i = 0; i * RowHeight + 20 < h; i++)
            {
                double y = i * RowHeight + 9;
                dc.DrawRoundedRectangle(Faint, null, new Rect(0, y - 2, 14, 14), 3, 3);
                dc.DrawRoundedRectangle(Faint, null, new Rect(24, y, Math.Max(20, w * (0.2 + 0.3 * Shape[i * 3 % Shape.Length])), 10), 3, 3);
                dc.DrawRoundedRectangle(Faint, null, new Rect(Math.Max(0, w - 54), y, 54, 10), 3, 3);
            }
            return;
        }
        double step = w / Shape.Length;
        for (int i = 0; i < Shape.Length; i++)
            dc.DrawRoundedRectangle(Faint, null, new Rect(i * step, h - h * Shape[i], Math.Max(2, step - 4), h * Shape[i]), 3, 3);
    }
}
