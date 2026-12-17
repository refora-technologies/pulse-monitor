using System.Runtime.InteropServices;

namespace Pulse.Services.InGame;

/// <summary>
/// The windows on screen that a game or another program may be drawing in, whether or not they are
/// in front, and whether one can be seen.
/// </summary>
internal static class ProgramWindows
{
    /// Smaller than this it is a tool or a notice, and the overlay would cover most of it.
    internal const int LeastWidth = 480, LeastHeight = 270;

    /// The topmost first, and only one for each program: its topmost.
    public static List<(int Pid, IntPtr Window)> OnScreenNow()
    {
        var found = new List<(int, IntPtr)>();
        var seen = new HashSet<uint> { (uint)Environment.ProcessId };
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || !MayDraw(GetWindowLongW(window, ExStyle)) || !GetClientRect(window, out var size)) return true;
            if (size.Right < LeastWidth || size.Bottom < LeastHeight || !IsOnScreen(window) || IsCovered(window)) return true;
            GetWindowThreadProcessId(window, out uint pid);
            if (pid != 0 && seen.Add(pid)) found.Add(((int)pid, window));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// Not a tool window, nor one that lets clicks through or cannot be activated: those are other
    /// programs' overlays, and the desktop's own parts.
    internal static bool MayDraw(int exStyle) => (exStyle & (ToolWindow | Transparent | NoActivate)) == 0;

    /// <summary>
    /// Whether a window can be seen: there, shown, not minimised, and not hidden by Windows (another
    /// virtual desktop, for one). A game that stops drawing while behind something else also stops
    /// reporting, and its status going stale brings the window overlay back.
    /// </summary>
    public static bool IsOnScreen(IntPtr window)
    {
        if (!IsWindow(window) || !IsWindowVisible(window) || IsIconic(window)) return false;
        return DwmGetWindowAttribute(window, Cloaked, out int cloaked, sizeof(int)) != 0 || cloaked == 0;
    }

    /// <summary>Whether other windows lie over all of it, as far as nine places across it tell.</summary>
    /// <remarks>The one in front never is. Windows that let clicks through, as overlays do, do not count.</remarks>
    public static bool IsCovered(IntPtr window)
    {
        if (window == GetForegroundWindow() || !GetWindowRect(window, out var r)) return false;
        for (int x = 1; x <= 9; x += 4)
            for (int y = 1; y <= 9; y += 4)
            {
                var there = WindowFromPoint(new POINT { X = r.Left + (r.Right - r.Left) * x / 10, Y = r.Top + (r.Bottom - r.Top) * y / 10 });
                if (there == window || GetAncestor(there, Root) == window) return false;
            }
        return true;
    }

    private const int ExStyle = -20, ToolWindow = 0x80, Transparent = 0x20, NoActivate = 0x08000000, Cloaked = 14;
    private const uint Root = 2;

    private delegate bool EnumProc(IntPtr window, IntPtr parameter);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
