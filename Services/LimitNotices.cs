using System.Runtime.InteropServices;
using System.Windows.Threading;
using Pulse.Models;
using Pulse.Models.Network;
using Pulse.ViewModels;

namespace Pulse.Services;

/// <summary>
/// Tells when a data limit is close or reached: once each, and not over a full-screen game, a
/// film or a presentation. What came up meanwhile is told after it, the latest for each limit.
/// </summary>
public sealed class LimitNotices : IDisposable
{
    private readonly Action<string, string> _show;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _later;
    private readonly Dictionary<string, (LimitState State, int Percent)> _waiting = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="show">Shows a notice: its title and its text.</param>
    public LimitNotices(Action<string, string> show)
    {
        _show = show;
        _later = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(20) };
        _later.Tick += (_, _) => Tell();
        NetworkLimitService.Instance.News += OnNews;
    }

    private void OnNews(LimitState state, int percent) => _dispatcher.BeginInvoke(() =>
    {
        _waiting[state.Limit.App] = (state, percent);
        Tell();
    });

    private void Tell()
    {
        // Windows shows one at a time, so the next waits for the timer.
        if (_waiting.Count > 0 && MayInterrupt())
        {
            var (app, (state, percent)) = _waiting.First();
            _waiting.Remove(app);
            // Over since, or the limit was removed: no longer news.
            if (state.Next > DateOnly.FromDateTime(DateTime.Now) && NetworkLimitService.Instance.States().Any(s => ReferenceEquals(s.Limit, state.Limit)))
            {
                var (title, text) = Words(state, percent);
                _show(title, text);
            }
        }
        _later.IsEnabled = _waiting.Count > 0;
    }

    private static (string Title, string Text) Words(LimitState state, int percent)
    {
        string most = NetworkText.Plain(NetworkText.Amount(state.Limit.Bytes)), used = NetworkText.Amount(state.Used);
        string name = state.Limit.IsEverything ? "" : NetworkNames.App(state.Limit.File).Name;
        string next = NetworkUseViewModel.Day(state.Next.ToDateTime(TimeOnly.MinValue), "d MMM");
        bool day = state.Limit.Every == LimitEvery.Day;
        string again = day ? Lang.T("It starts again at midnight.") : Lang.T("It starts again on {0}.", next);

        if (percent < 100)
            return (state.Limit.IsEverything ? Lang.T("{0} of your {1} used", used, most) : Lang.T("{0} has used {1} of its {2}", name, used, most), again);
        if (state.IsPaused)
            return (day ? Lang.T("{0} is off the internet until midnight", name) : Lang.T("{0} is off the internet until {1}", name, next),
                Lang.T("It reached the {0} you set. Click to open Pulse, where you can let it continue.", most));
        return (state.Limit.IsEverything ? Lang.T("Your data limit of {0} is reached", most) : Lang.T("{0} has reached its limit of {1}", name, most), again);
    }

    /// Windows' own answer to "may something pop up now": not over a full-screen program, a game or
    /// a presentation, nor while nobody is signed in to see it.
    private static bool MayInterrupt() => SHQueryUserNotificationState(out int state) != 0 || state is 5 or 6 or 7;

    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);

    public void Dispose()
    {
        NetworkLimitService.Instance.News -= OnNews;
        _later.Stop();
    }
}
