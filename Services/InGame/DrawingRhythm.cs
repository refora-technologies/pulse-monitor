namespace Pulse.Services.InGame;

/// <summary>
/// Whether a program that is not known to be a game draws all the time, as a game does, and when
/// it stops.
/// </summary>
/// <remarks>
/// Most programs draw only when something on their window changes. The overlay is part of what
/// they draw, so in one that has stopped it would stand still, showing readings from back then.
/// </remarks>
internal sealed class DrawingRhythm
{
    /// How long it draws without a break before the overlay goes in. Scrolling a page or a short
    /// animation is not drawing all the time.
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    /// How long it draws again, after it stopped, before the overlay comes back: longer than one
    /// frame counts as drawing (<see cref="StoppedMs"/>), so a click somewhere in it is not enough.
    public static readonly TimeSpan Back = TimeSpan.FromSeconds(2.5);

    /// <summary>The frames a second it takes.</summary>
    /// <remarks>
    /// None in particular at the widest reach: what matters there is that no frame is long in
    /// coming, and a recording of a screen plays at six a second with gaps of up to one.
    /// </remarks>
    public static float Enough(OverlayReach reach) => reach == OverlayReach.Most ? 0 : 20;

    /// Without a new frame for this long, it has stopped.
    public const ulong StoppedMs = 2000;

    private DateTime? _drawingSince, _backSince;

    /// It draws, and not yet for long enough.
    public bool IsSettling => _drawingSince is not null;

    /// It has stopped, and the overlay is out of it.
    public bool IsResting { get; private set; }

    /// Whether it has been drawing long enough to go in. Asked all along, so a break is seen.
    public bool HasSettled(float? fps, OverlayReach reach, DateTime now)
    {
        if (fps is not { } rate || rate < Enough(reach)) { _drawingSince = null; return false; }
        _drawingSince ??= now;
        return now - _drawingSince >= Settle;
    }

    /// <summary>Notes whether it drew just now, with the overlay in it.</summary>
    /// <returns>True at the moment it stopped.</returns>
    public bool HasJustStopped(bool drew, DateTime now)
    {
        if (!drew)
        {
            _backSince = null;
            if (IsResting) return false;
            return IsResting = true;
        }
        if (!IsResting) return false;
        _backSince ??= now;
        if (now - _backSince >= Back) { IsResting = false; _backSince = null; }
        return false;
    }
}
