using System.Windows;
using System.Windows.Controls;
using Size = System.Windows.Size;

namespace Pulse.Views;

/// <summary>
/// Holds what is inside it to a steady width, so a number going from "9" to "10" and back does
/// not move everything around it.
/// </summary>
/// <remarks>
/// Grows at once when more room is needed. Gives room back only when it has not been needed for
/// half a minute, or when <see cref="LetGo"/> says that what is shown is something else now. With
/// the numbers changing twice a second, the straight overlay would otherwise change its width
/// more than once a second.
/// </remarks>
public class SteadyWidth : Decorator
{
    private static readonly TimeSpan GiveBackAfter = TimeSpan.FromSeconds(30);

    private double _held, _neededSince;
    private DateTime _lastFull;

    protected override Size MeasureOverride(Size constraint)
    {
        var size = base.MeasureOverride(constraint);
        // Just let go: the content's own width, all through this layout pass. The first measure
        // after letting go can still report what was shown before, as what is inside is measured
        // after this; held, that width stayed (switching the overlay from the straight line to
        // the list kept the line's width, and the list stretched across it).
        if (_lettingGo) { (_held, _neededSince, _lastFull) = (size.Width, 0, DateTime.UtcNow); return new Size(Math.Min(size.Width, constraint.Width), size.Height); }
        return new Size(Math.Min(Hold(size.Width, DateTime.UtcNow), constraint.Width), size.Height);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        // Arranged means measured through: held again from here.
        _lettingGo = false;
        return base.ArrangeOverride(arrangeSize);
    }

    private bool _lettingGo;

    /// The width to take for a content this wide, at this moment.
    internal double Hold(double width, DateTime now)
    {
        if (width >= _held)
        {
            (_held, _neededSince, _lastFull) = (width, 0, now);
            return _held;
        }

        _neededSince = Math.Max(_neededSince, width);
        if (now - _lastFull >= GiveBackAfter) (_held, _neededSince, _lastFull) = (_neededSince, 0, now);
        return _held;
    }

    /// What is inside has changed for good: other tiles, another look or size.
    public void LetGo()
    {
        _held = _neededSince = 0;
        _lettingGo = true;
        InvalidateMeasure();
        InvalidateArrange();
    }
}

/// <summary>
/// The overlay's outermost part: a steady width, and always a whole number of screen pixels in
/// both directions.
/// </summary>
/// <remarks>
/// A window is a whole number of pixels, so WPF rounds it up, but drew the panel at the size it
/// had asked for: 801.26 in a window 802 wide. Against a screen edge the rest was a see-through
/// line one pixel wide between the panel and the edge, there or not as the numbers changed.
/// </remarks>
public sealed class WholePixels : SteadyWidth
{
    protected override Size MeasureOverride(Size constraint)
    {
        var size = base.MeasureOverride(constraint);
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        return new Size(RoundUp(size.Width, dpi.DpiScaleX), RoundUp(size.Height, dpi.DpiScaleY));
    }

    /// Up to the next whole pixel; a hair over one, from the arithmetic, is that one.
    internal static double RoundUp(double size, double scale) => Math.Ceiling(size * scale - 0.001) / scale;
}
