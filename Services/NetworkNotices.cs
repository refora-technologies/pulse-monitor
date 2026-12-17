using System.Runtime.InteropServices;
using System.Windows.Threading;
using Pulse.Models;
using Pulse.Models.Network;
using Pulse.ViewModels;

namespace Pulse.Services;

/// <summary>
/// Tells when a data limit is close or reached, and when an app uses the internet for the first
/// time. Not over a full-screen game, a film or a presentation: what came up meanwhile is told
/// after it.
/// </summary>
public sealed class NetworkNotices : IDisposable
{
    private readonly Action<string, string, string?> _show;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _later;
    private readonly Dictionary<string, (LimitState State, int Percent)> _limits = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _newApps = new();

    /// <param name="show">Shows a notice: its title, its text, and the app to open the page at.</param>
    public NetworkNotices(Action<string, string, string?> show)
    {
        _show = show;
        _later = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(20) };
        _later.Tick += (_, _) => Tell();
        NetworkLimitService.Instance.News += OnLimit;
        NewAppService.Instance.Found += OnNewApp;
    }

    private void OnLimit(LimitState state, int percent) => _dispatcher.BeginInvoke(() =>
    {
        _limits[state.Limit.App] = (state, percent);        // the latest for each limit
        Tell();
    });

    /// Told with the next turn of the timer, so a program that starts three others is one notice.
    private void OnNewApp(string file) => _dispatcher.BeginInvoke(() =>
    {
        _newApps.Add(file);
        _later.Start();
    });

    private void Tell()
    {
        // Windows shows one at a time, so the next waits for the timer. Limits go first.
        if (MayInterrupt())
        {
            if (_limits.Count > 0)
            {
                var (app, (state, percent)) = _limits.First();
                _limits.Remove(app);
                // Over since, or the limit was removed: no longer news.
                if (state.Next > DateOnly.FromDateTime(DateTime.Now) && NetworkLimitService.Instance.States().Any(s => ReferenceEquals(s.Limit, state.Limit)))
                {
                    var (title, text) = Words(state, percent);
                    _show(title, text, null);
                }
            }
            else if (_newApps.Count > 0)
            {
                var files = _newApps.ToList();
                _newApps.Clear();
                if (SettingsService.Instance.Settings.TellNewApps)      // not switched off since
                {
                    var (title, text) = Words(files);
                    _show(title, text, files.Count == 1 ? NetworkSummary.AppKey(files[0]) : null);
                }
            }
        }
        _later.IsEnabled = _limits.Count > 0 || _newApps.Count > 0;
    }

    private static (string Title, string Text) Words(List<string> files)
    {
        int days = SettingsService.Instance.Settings.NetworkKeepDays;
        var names = files.Select(f => NetworkNames.App(f).Name).Distinct().ToList();
        return names.Count == 1
            ? (Lang.T("New on the internet: {0}", names[0]), Lang.T("It hasn't used the internet in the last {0} days. Click to see where it connects.", days))
            : (Lang.T("New on the internet: {0} apps", names.Count),
               string.Join(", ", names.Take(4)) + (names.Count > 4 ? ", …" : "") + ". " + Lang.T("Click to see what is using your connection."));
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
        NetworkLimitService.Instance.News -= OnLimit;
        NewAppService.Instance.Found -= OnNewApp;
        _later.Stop();
    }
}
