using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Pulse.Models;
using Pulse.Models.Network;
using Pulse.Services;
using Pulse.Views;

namespace Pulse.ViewModels;

public enum NetworkPeriod { Now, Today, Week, Month, All }

/// What the graph shows: received and sent, each app's share, or which hours of the day.
public enum NetworkView { Total, Apps, Hours }

/// <summary>
/// The Network page's own part: which apps used the connection, where the data went and how much,
/// right now, or over today, a week, a month or everything that is kept.
/// </summary>
/// <remarks>
/// Works only while its page is on show. Reading a day's file and adding it up happens off the
/// interface's thread, and a result that arrives after another was asked for is dropped.
/// </remarks>
public sealed class NetworkUseViewModel : BaseViewModel
{
    /// Rows in each list until "Show more".
    private const int Short = 8, Long = 60;

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _again;
    private bool _watching;
    private int _asked;

    /// Days before today, which no longer change, so months are not read again every few seconds.
    private ConcurrentDictionary<DateOnly, List<MinuteUse>> _days = new();

    public NetworkUseViewModel()
    {
        _again = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(15) };
        _again.Tick += (_, _) => { if (Period != NetworkPeriod.Now) Refresh(); };
        _slow = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
        _slow.Tick += (_, _) => { _slow.Stop(); IsLoading = true; };
    }

    // ── While it is read ───────────────────────────────────────────────────

    private readonly DispatcherTimer _slow;
    private bool _isLoading, _isNaming, _hasShown;

    /// What was asked for is still being read. Only said when it takes long enough to notice: a
    /// flash of it would look like a fault.
    public bool IsLoading { get => _isLoading; private set { if (Set(ref _isLoading, value)) { OnPropertyChanged(nameof(IsListLoading)); OnPropertyChanged(nameof(ShowsGraph)); OnPropertyChanged(nameof(ShowsHours)); } } }

    /// The graph is there, the names and icons of its apps not yet.
    public bool IsListLoading => _isNaming || IsLoading;
    public bool ShowsGraph => IsBars && !IsLoading;
    public bool ShowsHours => IsHours && !IsLoading;

    /// Asked for something else than what is on show, so what is on show is not it.
    private void Asking() { _slow.Stop(); _slow.Start(); }

    private void Arrived(bool named)
    {
        _slow.Stop(); _hasShown = true;
        if (_isNaming == named) { _isNaming = !named; OnPropertyChanged(nameof(IsListLoading)); }
        IsLoading = false;
    }

    /// The data limits card, over what used the connection.
    public NetworkLimitsViewModel Limits { get; } = new();

    /// On while the page is on screen, off when it is not.
    public bool Watching
    {
        get => _watching;
        set
        {
            if (_watching == value) return;
            _watching = value;
            if (value)
            {
                NetworkUseService.Instance.Updated += OnUpdated;
                NetworkPastService.Instance.Filled += OnFilled;
                Limits.Watching = true;
                _again.Start();
                if (!_hasShown) Asking();
                Refresh();
            }
            else
            {
                NetworkUseService.Instance.Updated -= OnUpdated;
                NetworkPastService.Instance.Filled -= OnFilled;
                Limits.Watching = false;
                _again.Stop(); _slow.Stop();
                _days = new();
                _slots.Clear();
            }
        }
    }

    // ── What is asked for ──────────────────────────────────────────────────

    private NetworkPeriod _period = NetworkPeriod.Today;
    public NetworkPeriod Period
    {
        get => _period;
        set
        {
            bool zoomed = _zoom is not null;
            _zoom = null;
            if (!Set(ref _period, value)) { if (zoomed) { Looked(); Refresh(); } return; }
            Looked();
            foreach (var name in new[] { nameof(IsNow), nameof(IsToday), nameof(IsWeek), nameof(IsMonth), nameof(IsAll) }) OnPropertyChanged(name);
            Refresh();
        }
    }
    public bool IsNow => Period == NetworkPeriod.Now;
    public bool IsToday => Period == NetworkPeriod.Today;
    public bool IsWeek => Period == NetworkPeriod.Week;
    public bool IsMonth => Period == NetworkPeriod.Month;
    public bool IsAll => Period == NetworkPeriod.All;

    // ── How long it is kept ────────────────────────────────────────────────

    private static int Keep => SettingsService.Instance.Settings.NetworkKeepDays;
    private int _shorten;
    private DispatcherTimer? _shortenAgain;

    public bool IsKept30 => Keep == 30;
    public bool IsKept90 => Keep == 90;
    public bool IsKeptYear => Keep == 365;

    /// Everything kept, where that is more than the month already offered.
    public bool HasAll => Keep > 30;
    public string AllText => Keep == 365 ? Lang.T("1 year") : Lang.T("{0} days", Keep);

    /// What a second press will do, while it is waited for.
    public string KeepWarning => _shorten > 0 ? Lang.T("Press again to delete what is older") : "";

    public bool HasKeepWarning => _shorten > 0;

    /// Keeping it for less time deletes the days past it, so that takes a second press when there are any.
    public void KeepFor(int days)
    {
        _shortenAgain?.Stop();
        bool sure = _shorten == days;
        _shorten = 0;
        if (days != Keep)
        {
            var oldest = DateOnly.FromDateTime(DateTime.Now).AddDays(-days);
            if (!sure && days < Keep && NetworkUseService.Instance.History.Days().Any(d => d < oldest))
            {
                _shorten = days;
                _shortenAgain = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                _shortenAgain.Tick += (_, _) => { _shortenAgain!.Stop(); _shorten = 0; Warned(); };
                _shortenAgain.Start();
            }
            else
            {
                SettingsService.Instance.Settings.NetworkKeepDays = days;
                SettingsService.Instance.Save();
                foreach (var name in new[] { nameof(IsKept30), nameof(IsKept90), nameof(IsKeptYear), nameof(HasAll), nameof(AllText) }) OnPropertyChanged(name);
                if (IsAll && !HasAll) Period = NetworkPeriod.Month; else Refresh();
            }
        }
        Warned();
    }

    private void Warned() { OnPropertyChanged(nameof(KeepWarning)); OnPropertyChanged(nameof(HasKeepWarning)); }

    // ── Finding something ──────────────────────────────────────────────────

    private string _search = "";
    /// Narrows the two lists to what matches. The graph and the totals stay: choosing a row is what
    /// narrows those.
    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value ?? "")) { OnPropertyChanged(nameof(IsSearching)); Refresh(); } }
    }
    public bool IsSearching => !string.IsNullOrWhiteSpace(_search);

    private bool _noApps, _noPlaces;
    public bool NoApps { get => _noApps; private set => Set(ref _noApps, value); }
    public bool NoPlaces { get => _noPlaces; private set => Set(ref _noPlaces, value); }

    // ── How it is drawn ────────────────────────────────────────────────────

    private NetworkView _view;
    private (DateTime From, DateTime To)? _zoom;

    /// Hours of the day need days to compare, so over less than that the totals are drawn instead.
    private NetworkView View => _view == NetworkView.Hours && !HasHours ? NetworkView.Total : _view;
    public bool HasHours => Period is NetworkPeriod.Week or NetworkPeriod.Month or NetworkPeriod.All && _zoom is null;
    public bool IsTotal => View == NetworkView.Total;
    public bool IsByApp => View == NetworkView.Apps;
    public bool IsHours => View == NetworkView.Hours;
    public bool IsBars => View != NetworkView.Hours;
    public bool IsZoomed => _zoom is not null;
    public bool CanZoom => Period != NetworkPeriod.Now;
    public bool ShowZoomHint => IsTotal && CanZoom && !IsZoomed;

    public void Draw(NetworkView view) { if (_view == view) return; _view = view; Looked(); Refresh(); }

    /// Only the stretch from one bar to another, in finer bars where there are any.
    public void Zoom(int first, int last)
    {
        if (!CanZoom || first < 0 || last < first || last >= _count) return;
        var (from, to) = (_from + _step * first, _from + _step * (last + 1));
        if (Fit(from, to) is { Bars: < 2 } || first == 0 && last == _count - 1) return;
        _zoom = (from, to);
        Looked(); Refresh();
    }

    /// One hour of one day, from the map of hours. A usual Monday is not a day to look at.
    public void ZoomHour(int row, int hour)
    {
        if (Period != NetworkPeriod.Week || row < 0 || row >= _hourDays.Count) return;
        var from = _hourDays[row].ToDateTime(new TimeOnly(hour, 0));
        _zoom = (from, from.AddHours(1));
        Looked(); Refresh();
    }

    public void ZoomOut() { _zoom = null; Looked(); Refresh(); }

    private void Looked()
    {
        Tip = null;
        if (_watching) Asking();
        foreach (var name in new[] { nameof(HasHours), nameof(IsTotal), nameof(IsByApp), nameof(IsHours), nameof(IsBars), nameof(ShowsGraph), nameof(ShowsHours), nameof(IsZoomed), nameof(CanZoom), nameof(ShowZoomHint) }) OnPropertyChanged(name);
    }

    private string? _app, _place, _country, _appFile;

    /// An app is chosen, so a limit can be set for it from here.
    public bool CanLimitApp => IsOn && !string.IsNullOrEmpty(_app) && !string.IsNullOrEmpty(_appFile);
    public void LimitApp() { if (CanLimitApp) Limits.For(_app!, _appFile!); }

    private bool _allApps, _allPlaces, _countries;

    /// Chooses a row, or lets go of it when it is the one chosen.
    public void Choose(NetworkRow row)
    {
        string? now = row.Kind switch { NetworkList.Apps => _app, NetworkList.Places => _place, _ => _country };
        var next = now == row.Key ? null : row.Key;
        if (row.Kind == NetworkList.Apps) _app = next; else if (row.Kind == NetworkList.Places) _place = next; else _country = next;
        Refresh();
    }

    /// Only this app, whatever was chosen before: for a notice about it.
    public void ShowApp(string key)
    {
        (_app, _place, _country, _search) = (key, null, null, "");
        OnPropertyChanged(nameof(Search)); OnPropertyChanged(nameof(IsSearching));
        if (Period == NetworkPeriod.Now) Period = NetworkPeriod.Today; else Refresh();
    }

    public void ChooseAll() { _app = _place = _country = null; Refresh(); }

    /// Beside the apps stand the places, or the countries they are in.
    public bool ShowsCountries => _countries;
    public bool ShowsPlaces => !_countries;
    public void ShowCountries(bool on)
    {
        if (!Set(ref _countries, on, nameof(ShowsCountries))) return;
        OnPropertyChanged(nameof(ShowsPlaces));
        Refresh();
    }

    public void ShowMore(bool apps)
    {
        if (apps) _allApps = !_allApps; else _allPlaces = !_allPlaces;
        Refresh();
    }

    /// Counting itself, kept in settings.
    public bool IsOn
    {
        get => SettingsService.Instance.Settings.CountNetworkUse;
        set
        {
            if (IsOn == value) return;
            SettingsService.Instance.Settings.CountNetworkUse = value;
            SettingsService.Instance.Save();
            OnPropertyChanged();
            Refresh();
        }
    }

    /// Told when an app uses the internet for the first time.
    public bool TellNewApps
    {
        get => SettingsService.Instance.Settings.TellNewApps;
        set
        {
            if (TellNewApps == value) return;
            SettingsService.Instance.Settings.TellNewApps = value;
            SettingsService.Instance.Save();
            OnPropertyChanged(); OnPropertyChanged(nameof(NewAppsNote));
        }
    }

    /// Why there may be nothing told yet: with no record, every app would be new.
    public string NewAppsNote => TellNewApps && NewAppService.Instance.IsLearning
        ? Lang.T("Starts once {0} days are recorded, so your usual apps are known.", NewAppService.DaysToLearn) : "";

    // ── What is shown ──────────────────────────────────────────────────────

    private string _down = "", _up = "", _when = "", _message = "", _top = "", _half = "", _start = "", _middle = "", _end = "", _choice = "";
    public string Down { get => _down; private set => Set(ref _down, value); }
    public string Up { get => _up; private set => Set(ref _up, value); }

    /// What the two amounts cover.
    public string When { get => _when; private set => Set(ref _when, value); }

    /// Why there is nothing to show, or empty.
    public string Message { get => _message; private set { if (Set(ref _message, value)) OnPropertyChanged(nameof(HasMessage)); } }
    public bool HasMessage => Message.Length > 0;

    /// The scale, written at the graph's upper edge and at half its height.
    public string Top { get => _top; private set => Set(ref _top, value); }
    public string Half { get => _half; private set => Set(ref _half, value); }
    private double _topAmount = 1;
    public double TopAmount { get => _topAmount; private set => Set(ref _topAmount, value); }
    public string Start { get => _start; private set => Set(ref _start, value); }
    public string Middle { get => _middle; private set => Set(ref _middle, value); }
    public string End { get => _end; private set => Set(ref _end, value); }

    /// The app or place the page is narrowed to, or empty.
    public string Choice { get => _choice; private set { if (Set(ref _choice, value)) OnPropertyChanged(nameof(HasChoice)); } }
    public bool HasChoice => Choice.Length > 0;

    private IReadOnlyList<GraphSeries> _series = Array.Empty<GraphSeries>();
    public IReadOnlyList<GraphSeries> Series { get => _series; private set => Set(ref _series, value); }

    private IReadOnlyList<GraphKey> _keys = Array.Empty<GraphKey>();
    /// What each colour is, when the graph is by app.
    public IReadOnlyList<GraphKey> Keys { get => _keys; private set => Set(ref _keys, value); }

    private IReadOnlyList<long[]> _hours = Array.Empty<long[]>();
    private IReadOnlyList<string> _hourNames = Array.Empty<string>();
    private List<DateOnly> _hourDays = new();
    public IReadOnlyList<long[]> Hours { get => _hours; private set => Set(ref _hours, value); }
    public IReadOnlyList<string> HourNames { get => _hourNames; private set => Set(ref _hourNames, value); }

    private IReadOnlyList<NetworkRow> _apps = Array.Empty<NetworkRow>(), _places = Array.Empty<NetworkRow>();
    public IReadOnlyList<NetworkRow> Apps { get => _apps; private set => Set(ref _apps, value); }
    public IReadOnlyList<NetworkRow> Places { get => _places; private set => Set(ref _places, value); }

    private string _moreApps = "", _morePlaces = "";
    public string MoreApps { get => _moreApps; private set { if (Set(ref _moreApps, value)) OnPropertyChanged(nameof(HasMoreApps)); } }
    public string MorePlaces { get => _morePlaces; private set { if (Set(ref _morePlaces, value)) OnPropertyChanged(nameof(HasMorePlaces)); } }
    public bool HasMoreApps => MoreApps.Length > 0;
    public bool HasMorePlaces => MorePlaces.Length > 0;

    private DateTime _from;
    private TimeSpan _step;
    private int _count;
    private NetworkSummary? _shown;

    private GraphTip? _tip;
    /// The figures of the bar or the hour under the mouse, or null.
    public GraphTip? Tip { get => _tip; private set { if (Set(ref _tip, value)) OnPropertyChanged(nameof(HasTip)); } }
    public bool HasTip => Tip is not null;

    private int _pointed = -1;

    /// The mouse is on a bar, or on none (-1).
    public void PointAt(int bar)
    {
        _pointed = bar;
        if (_shown is not { } s || bar < 0 || bar >= s.Bars.Count || !IsBars) { Tip = null; return; }
        var (down, up) = s.Bars[bar];
        var apps = s.AppBars.Select(a => (a.Key, Amount: a.Value[bar])).Where(a => a.Amount > 0).OrderByDescending(a => a.Amount).ToList();

        var rows = new List<GraphKey>();
        if (IsTotal)
        {
            rows.Add(new(ReceivedBrush, Lang.T("Received"), Text(down)));
            rows.Add(new(SentBrush, Lang.T("Sent"), Text(up)));
            rows.AddRange(apps.Take(3).Select(a => new GraphKey(System.Windows.Media.Brushes.Transparent, Name(a.Key), Text(a.Amount))));
        }
        else
        {
            var own = apps.Where(a => _drawn.Contains(a.Key)).ToList();
            rows.AddRange(own.Select(a => new GraphKey(Colour(a.Key), Name(a.Key), Text(a.Amount))));
            if (down + up - own.Sum(a => a.Amount) is > 0 and var rest) rows.Add(new(OtherBrush, Lang.T("Everything else"), Text(rest)));
        }
        Tip = new GraphTip(TimeOf(bar), down + up > 0 ? rows : new List<GraphKey> { new(null, Lang.T("Nothing"), "") });

        string Name(string key) => NetworkNames.App(s.Apps.FirstOrDefault(x => string.Equals(x.Name, key, StringComparison.OrdinalIgnoreCase)).File ?? key).Name;
    }

    /// The mouse is on an hour of the map, or on none.
    public void PointAtHour(int row, int hour)
    {
        if (row < 0 || row >= _hourDays.Count || row >= Hours.Count) { Tip = null; return; }
        var at = _hourDays[row].ToDateTime(new TimeOnly(hour, 0));
        bool usual = Period != NetworkPeriod.Week;
        Tip = new GraphTip((usual ? Day(at, "dddd") : Day(at, "ddd d MMM")) + ", " + Clock(at) + " – " + Clock(at.AddHours(1)),
            new[] { new GraphKey(null, usual ? Lang.T("Usually") : Lang.T("Received and sent"), Hours[row][hour] > 0 ? Text(Hours[row][hour]) : Lang.T("Nothing")) });
    }

    private string TimeOf(int bar)
    {
        if (Period == NetworkPeriod.Now) return Lang.T("{0} seconds ago", (_count - 1 - bar) * LiveSeconds);
        return Stretch(_from + _step * bar, _from + _step * (bar + 1), withDay: Period != NetworkPeriod.Today);
    }

    private static bool IsWholeDays((DateTime From, DateTime To) part) => part.From.TimeOfDay == TimeSpan.Zero && part.To.TimeOfDay == TimeSpan.Zero;

    private static string Stretch(DateTime from, DateTime to, bool withDay)
    {
        if (IsWholeDays((from, to))) return to - from > TimeSpan.FromDays(1) ? Day(from, "d MMM") + " – " + Day(to.AddDays(-1), "d MMM") : Day(from, "ddd d MMM");
        bool oneDay = from.Date == to.AddTicks(-1).Date;
        return (withDay || !oneDay ? Day(from, "ddd d MMM") + ", " : "") + Clock(from) + " – " + (oneDay ? "" : Day(to, "ddd d MMM") + ", ") + Clock(to);
    }

    // ── Colours ────────────────────────────────────────────────────────────
    // Checked against this page's background for people who see colours differently: next to each
    // other they stay apart. Past five, the rest of the apps share a grey.

    private static readonly System.Windows.Media.Brush ReceivedBrush = NetworkGraph.Solid(0xFF, 0x8B, 0x6C, 0xF0), SentBrush = NetworkGraph.Solid(0xFF, 0x22, 0xA7, 0xC0),
        OtherBrush = NetworkGraph.Solid(0xFF, 0x55, 0x55, 0x61);
    private static readonly System.Windows.Media.Brush[] AppBrushes =
    {
        NetworkGraph.Solid(0xFF, 0x8F, 0x7B, 0xEA), NetworkGraph.Solid(0xFF, 0x1A, 0x9E, 0x78), NetworkGraph.Solid(0xFF, 0xC9, 0x85, 0x00),
        NetworkGraph.Solid(0xFF, 0x39, 0x87, 0xE5), NetworkGraph.Solid(0xFF, 0xD5, 0x51, 0x81),
    };

    /// An app keeps its colour while the page is open, whatever the page is narrowed to.
    private readonly Dictionary<string, int> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _drawn = new(StringComparer.OrdinalIgnoreCase);

    private System.Windows.Media.Brush Colour(string app) => _drawn.Contains(app) && _slots.TryGetValue(app, out var slot) ? AppBrushes[slot] : OtherBrush;

    private void GiveColours(IReadOnlyList<string> largest)
    {
        _drawn.Clear();
        foreach (var app in largest.Take(AppBrushes.Length)) _drawn.Add(app);
        foreach (var app in _drawn)
        {
            if (_slots.ContainsKey(app)) continue;
            int free = Enumerable.Range(0, AppBrushes.Length).FirstOrDefault(i => !_slots.ContainsValue(i), -1);
            if (free < 0)
            {
                var gone = _slots.Keys.First(k => !_drawn.Contains(k));      // one not on show gives its up
                free = _slots[gone];
                _slots.Remove(gone);
            }
            _slots[app] = free;
        }
    }

    /// Days and months are words, so they are in Pulse's language; the clock is as Windows shows it.
    internal static string Day(DateTime at, string format)
    {
        var culture = CultureInfo.CurrentCulture;
        if (culture.TwoLetterISOLanguageName != Lang.Current.Split('-')[0])
        {
            try { culture = CultureInfo.GetCultureInfo(Lang.Current); }
            catch (CultureNotFoundException) { }        // a language Windows has no calendar words for
        }
        return NetworkText.Day(at, format, culture);
    }

    private static string Clock(DateTime at) => at.ToString("t", CultureInfo.CurrentCulture);

    private string Text(long amount) => Period == NetworkPeriod.Now
        ? NetworkText.Speed(amount, SettingsService.Instance.Settings.NetworkUnitBits)
        : NetworkText.Amount(amount);

    private void OnUpdated(NetworkReading reading) => _dispatcher.BeginInvoke(() =>
    {
        if (_watching && (Period == NetworkPeriod.Now || HasMessage)) Refresh();
    });

    /// Earlier days have more in them now.
    private void OnFilled() => _dispatcher.BeginInvoke(() => { if (_watching) { _days = new(); Refresh(); } });

    private bool _hasPast;
    /// Some of what is on show is from Windows' record, which does not know where the data went.
    public bool HasPast { get => _hasPast; private set => Set(ref _hasPast, value); }

    public override void RefreshLanguage() { base.RefreshLanguage(); Limits.RefreshLanguage(); Refresh(); }

    private void Refresh()
    {
        if (!_watching) return;
        int asked = ++_asked;
        var period = Period; var app = _app; var place = _place; var country = _country; bool countries = _countries;
        var known = _days; var zoom = _zoom; var view = View; var typed = _search;
        bool waitedFor = _slow.IsEnabled || IsLoading;

        Task.Run(() =>
        {
            var found = period == NetworkPeriod.Now ? Now(app, place, country) : Past(period, zoom, view, app, place, country, known);
            var s = found.Summary;

            // The names and icons are read from the programs themselves, and an antivirus may hold
            // up the first look into each. The graph does not wait for them.
            if (waitedFor && s.Apps.Take(Long).Any(a => !NetworkNames.IsKnown(a.File)))
                _dispatcher.BeginInvoke(() => { if (asked == _asked && _watching) Show(found, period, named: false); });
            return found with
            {
                Apps = Rows(s.Apps, NetworkList.Apps, app, period, typed),
                Places = countries ? Rows(s.Countries, NetworkList.Countries, country, period, typed) : Rows(s.Places, NetworkList.Places, place, period, typed),
                // What is chosen is named even while its list is not the one on show.
                Choice = new[] { app is null ? null : NetworkNames.App(s.Apps.FirstOrDefault(a => a.Name == app).File ?? app).Name,
                                 place is null ? null : NetworkNames.Place(place, "").Name, country is null ? null : NetworkNames.Country(country) }.OfType<string>().ToList(),
            };
        }).ContinueWith(task =>
        {
            if (asked != _asked || !_watching) return;
            if (task.IsFaulted)
            {
                LogService.Warn(nameof(NetworkUseViewModel), $"Network use could not be shown: {task.Exception!.InnerException?.GetType().Name}");
                Arrived(named: true);
                return;
            }
            Show(task.Result, period, named: true);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private sealed record Found(NetworkSummary Summary, DateTime From, TimeSpan Step, bool Any, List<NetworkRow> Apps, List<NetworkRow> Places, List<string> Choice)
    {
        public List<(DateOnly Day, long[] Hours)> Hours { get; init; } = new();
    }

    /// Whether the record of that day is by the hour by now, not by the minute.
    private static bool IsKeptByHour(DateTime at) => at.Date < DateTime.Today.AddDays(-NetworkHistory.MinuteDays);

    private static (DateTime From, TimeSpan Step, int Bars) Fit(DateTime from, DateTime to)
    {
        var (step, bars) = NetworkScale.Fit(to - from, IsKeptByHour(from));
        return (from, step, bars);
    }

    /// When a period starts, and the bars it is drawn as. Everything kept is drawn by the week.
    private static (DateTime From, TimeSpan Step, int Bars) Reach(NetworkPeriod period)
    {
        var midnight = DateTime.Today; int weeks = (Keep + 6) / 7;
        return period switch
        {
            NetworkPeriod.Today => (midnight, TimeSpan.FromMinutes(30), 48),
            NetworkPeriod.Week  => (midnight.AddDays(-6), TimeSpan.FromHours(6), 28),
            NetworkPeriod.All   => (midnight.AddDays(1 - 7 * weeks), TimeSpan.FromDays(7), weeks),
            _                   => (midnight.AddDays(-29), TimeSpan.FromDays(1), 30),
        };
    }

    private static List<(DateOnly, List<MinuteUse>)> Days(DateTime from, ConcurrentDictionary<DateOnly, List<MinuteUse>> known)
    {
        var history = NetworkUseService.Instance.History; var today = DateOnly.FromDateTime(DateTime.Now);
        return history.Days().Where(d => d >= DateOnly.FromDateTime(from) && d <= today)
            .Select(d => (d, d < today ? known.GetOrAdd(d, history.Read) : history.Read(d))).ToList();
    }

    private static Found Past(NetworkPeriod period, (DateTime From, DateTime To)? zoom, NetworkView view, string? app, string? place, string? country, ConcurrentDictionary<DateOnly, List<MinuteUse>> known)
    {
        var (from, step, bars) = zoom is { } z ? Fit(z.From, z.To) : Reach(period);
        var days = Days(from, known);
        var summary = NetworkSummary.Of(days, from, step, bars, app, place, country);
        return new Found(summary, from, step, days.Any(d => d.Item2.Count > 0), new(), new(), new())
        {
            Hours = view != NetworkView.Hours ? new()
                : NetworkScale.Hours(days, DateOnly.FromDateTime(from), DateOnly.FromDateTime(DateTime.Now), CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek, app, place, country),
        };
    }

    /// Seconds to a bar of the live view.
    private const int LiveSeconds = 5;

    /// <summary>
    /// The last few minutes, as speeds. The lists are the last few readings together, so a program
    /// that sends now and then does not jump in and out of them.
    /// </summary>
    private static Found Now(string? app, string? place, string? country)
    {
        var recent = NetworkUseService.Instance.Recent();
        var day = DateOnly.MinValue; var start = day.ToDateTime(TimeOnly.MinValue); var minute = TimeSpan.FromMinutes(1);
        int bars = (int)NetworkUseService.LiveReach.TotalSeconds / LiveSeconds;

        // Bars stand on whole steps of the clock and only finished ones are drawn, so what is
        // drawn slides along instead of changing its height.
        long width = TimeSpan.FromSeconds(LiveSeconds).Ticks, end = DateTime.UtcNow.Ticks / width * width, first = end - bars * width;
        var spread = new List<MinuteUse>();
        foreach (var (at, reading) in recent)
        {
            long to = at.Ticks, from = to - TimeSpan.FromMilliseconds(reading.Milliseconds).Ticks;
            for (long bar = Math.Max(0, (from - first) / width); bar < bars && first + bar * width < to; bar++)
            {
                double share = (double)(Math.Min(to, first + (bar + 1) * width) - Math.Max(from, first + bar * width)) / Math.Max(1, to - from);
                if (share <= 0) continue;
                foreach (var u in reading.Uses) spread.Add(new((int)bar, u.App, u.Place, (long)(u.Down * share), (long)(u.Up * share)));
            }
        }
        var line = NetworkSummary.Of(new[] { (day, spread) }, start, minute, bars, app, place, country);

        var last = recent.TakeLast(3).Select(r => r.Reading).ToList(); long ms = Math.Max(1, last.Sum(r => r.Milliseconds));
        var all = NetworkSummary.Of(new[] { (day, last.SelectMany(r => r.Uses).Select(u => new MinuteUse(0, u.App, u.Place, u.Down, u.Up)).ToList()) }, start, minute, 1, app, place, country);
        return new Found(all.AsSpeeds(ms, line, LiveSeconds), default, default, recent.Count > 0, new(), new(), new());
    }

    private void Show(Found found, NetworkPeriod period, bool named)
    {
        Arrived(named);
        var s = found.Summary;
        _from = found.From; _step = found.Step; _count = s.Bars.Count; _shown = s;

        (Down, Up) = (Text(s.Down), Text(s.Up));
        When = _zoom is { } z ? Stretch(z.From, z.To, withDay: true) : period switch
        {
            NetworkPeriod.Now   => Lang.T("Right now"),
            NetworkPeriod.Today => Lang.T("Today"),
            NetworkPeriod.Week  => Lang.T("Last 7 days"),
            NetworkPeriod.All   => Keep == 365 ? Lang.T("Last 12 months") : Lang.T("Last {0} days", Keep),
            _                   => Lang.T("Last 30 days"),
        };

        // By app, the largest five keep their colours in the list under the graph too.
        GiveColours(s.Apps.Select(a => a.Name).Where(a => s.AppBars.ContainsKey(a)).ToList());
        if (IsByApp)
        {
            var drawn = _drawn.OrderBy(a => _slots[a]).ToList();
            var rest = new long[s.Bars.Count];
            for (int i = 0; i < rest.Length; i++) rest[i] = s.Bars[i].Down + s.Bars[i].Up - drawn.Sum(a => s.AppBars[a][i]);
            Series = drawn.Select(a => new GraphSeries(Colour(a), s.AppBars[a])).Append(new GraphSeries(OtherBrush, rest)).ToList();
            Keys = drawn.Select(a => new GraphKey(Colour(a), NetworkNames.Quick(s.Apps.First(x => x.Name == a).File), ""))
                .Concat(rest.Any(v => v > 0) ? new[] { new GraphKey(OtherBrush, Lang.T("Everything else"), "") } : Array.Empty<GraphKey>()).ToList();
        }
        else Series = new[] { new GraphSeries(ReceivedBrush, s.Bars.Select(b => b.Down).ToList()), new GraphSeries(SentBrush, s.Bars.Select(b => b.Up).ToList()) };

        if (IsHours)
        {
            _hourDays = found.Hours.Select(h => h.Day).ToList();
            HourNames = _hourDays.Select(d => Day(d.ToDateTime(TimeOnly.MinValue), period == NetworkPeriod.Week ? "ddd d" : "ddd")).ToList();
            Hours = found.Hours.Select(h => h.Hours).ToList();
        }

        double most = s.Bars.Count == 0 ? 0 : s.Bars.Max(b => b.Down + b.Up);
        bool bits = period == NetworkPeriod.Now && SettingsService.Instance.Settings.NetworkUnitBits;
        TopAmount = bits ? NetworkScale.Top(Math.Max(most * 8, 8000), 1000) / 8 : NetworkScale.Top(Math.Max(most, 1024), 1024);
        Top = NetworkText.Plain(Text((long)TopAmount)); Half = NetworkText.Plain(Text((long)(TopAmount / 2)));
        if (_pointed >= 0 && IsBars) PointAt(_pointed);

        string weeks = Keep == 365 ? "MMM yyyy" : "d MMM";
        (Start, Middle, End) = _zoom is { } part ? (Edge(part.From), "", IsWholeDays(part) ? Day(part.To.AddDays(-1), "d MMM") : Edge(part.To)) : period switch
        {
            NetworkPeriod.Now   => (Lang.T("{0} minutes ago", (int)NetworkUseService.LiveReach.TotalMinutes), "", Lang.T("Now")),
            NetworkPeriod.Today => (Clock(_from), Clock(_from + _step * 24), Clock(_from + _step * 48)),
            NetworkPeriod.Week  => (At(0, "ddd d"), At(12, "ddd d"), At(24, "ddd d")),
            NetworkPeriod.All   => (At(0, weeks), At(s.Bars.Count / 2, weeks), Day(DateTime.Today, weeks)),
            _                   => (At(0, "d MMM"), At(15, "d MMM"), At(29, "d MMM")),
        };
        string At(int bar, string format) => Day(_from + _step * bar, format);
        string Edge(DateTime at) => _zoom is { } all && IsWholeDays(all) ? Day(at, "d MMM") : at.TimeOfDay == TimeSpan.Zero || _step >= TimeSpan.FromHours(1) ? Day(at, "d MMM") + ", " + Clock(at) : Clock(at);

        Apps = found.Apps.Take(_allApps ? Long : Short).Select(a => IsByApp ? a with { Colour = Colour(a.Key) } : a).ToList();
        Places = found.Places.Take(_allPlaces ? Long : Short).ToList();
        MoreApps = More(found.Apps.Count, _allApps);
        OnPropertyChanged(nameof(NewAppsNote));
        MorePlaces = More(found.Places.Count, _allPlaces);
        NoApps = named && IsSearching && found.Apps.Count == 0;
        NoPlaces = named && IsSearching && found.Places.Count == 0;
        if (named) Choice = string.Join(" · ", found.Choice);
        _appFile = _app is null ? null : s.Apps.FirstOrDefault(a => a.Name == _app).File;
        OnPropertyChanged(nameof(CanLimitApp));

        HasPast = s.Places.Any(p => p.Name == PlaceKey.Past);

        Message = !IsOn && !found.Any ? Lang.T("Switch this on to see which apps use your connection, where the data goes, and how much. It's counted and kept on this PC only.")
                : found.Any ? ""
                : NetworkPastService.Instance.IsBusy && period != NetworkPeriod.Now ? Lang.T("Getting what Windows recorded before Pulse was here…")
                : NetworkUseService.Instance.IsRefused ? Lang.T("Windows didn't let Pulse count network use. Pulse tries again every minute, and the reason is in its log.")
                : NetworkUseService.Instance.Latest is null ? Lang.T("Waiting for the first numbers. They come with the sensor readings.")
                : Lang.T("Nothing has used the network yet.");

        // Zero is a figure too, and there is none to give.
        if (HasMessage) (Down, Up) = ("--", "--");
    }

    private static string More(int count, bool all) =>
        count <= Short ? "" : all ? Lang.T("Show fewer") : Lang.T("Show {0} more", Math.Min(count, Long) - Short);

    private static List<NetworkRow> Rows(IReadOnlyList<NetworkRank> ranks, NetworkList kind, string? chosen, NetworkPeriod period, string typed)
    {
        long most = ranks.Count == 0 ? 0 : ranks.Max(r => r.Total);
        bool all = string.IsNullOrWhiteSpace(typed);
        return (all ? ranks.Take(Long) : ranks).Select(r =>
        {
            var (name, detail, icon) = kind switch
            {
                NetworkList.Apps   => NetworkNames.App(r.File),
                NetworkList.Places => NetworkNames.Place(r.Name, r.Country),
                _                  => (NetworkNames.Country(r.Name), "", null),
            };
            return new NetworkRow(r.Name, kind, name, detail, icon ?? CountryFlags.Of(kind switch { NetworkList.Countries => r.Name, NetworkList.Places => r.Country, _ => "" }), r.Down, r.Up, most == 0 ? 0 : (double)r.Total / most, string.Equals(r.Name, chosen, StringComparison.OrdinalIgnoreCase), period == NetworkPeriod.Now);
        }).Where(r => all || NetworkText.Matches(typed, r.Name, r.Detail, r.Key)).Take(Long).ToList();
    }

    // ── Saving it as a file ────────────────────────────────────────────────

    private string _saved = "";
    private DispatcherTimer? _savedGone;

    /// "Save as CSV", and for a moment after, how that went.
    public string SaveText => _saved.Length > 0 ? _saved : Lang.T("Save as CSV");

    /// Writes what the page shows, the app or place it is narrowed to included, as a table.
    public async Task Save(string path)
    {
        var (from, until) = _zoom ?? (Reach(Period).From, DateTime.MaxValue);
        bool byHour = IsKeptByHour(from);
        var app = _app; var place = _place; var country = _country; var known = _days;
        // Excel reads a file laid out with the separator Windows is set to, which is a semicolon
        // wherever the comma is the decimal point.
        char separator = CultureInfo.CurrentCulture.TextInfo.ListSeparator == ";" ? ';' : ',';
        try
        {
            await Task.Run(() =>
            {
                // With the mark that tells Excel the names are not in an old Windows alphabet.
                using var to = new StreamWriter(path, append: false, new UTF8Encoding(true));
                NetworkCsv.Write(to, Days(from, known), from, until, byHour, separator, NetworkNames.File, p => NetworkNames.Place(p, "").Name,
                    c => c.Length > 0 ? NetworkNames.Country(c) : "", app, place, country);
            });
            _saved = Lang.T("Saved");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Warn(nameof(NetworkUseViewModel), $"Network use could not be saved as a file: {ex.GetType().Name}");
            _saved = Lang.T("Couldn't save the file");
        }
        _savedGone?.Stop();
        _savedGone = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _savedGone.Tick += (_, _) => { _savedGone!.Stop(); _saved = ""; OnPropertyChanged(nameof(SaveText)); };
        _savedGone.Start();
        OnPropertyChanged(nameof(SaveText));
    }

    // ── Clearing ───────────────────────────────────────────────────────────

    private bool _sure;
    private DispatcherTimer? _unsure;

    /// "Clear history", and once pressed, what a second press will do.
    public string ClearText => _sure ? Lang.T("Press again to delete it all") : Lang.T("Clear history");

    /// Deletes on the second press within a few seconds; one press by mistake deletes nothing.
    public void Clear()
    {
        _unsure?.Stop();
        if (_sure)
        {
            try { NetworkUseService.Instance.Clear(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogService.Warn(nameof(NetworkUseViewModel), $"The network history could not be cleared: {ex.GetType().Name}");
            }
            _app = _place = _country = null;
            _days = new();
            Refresh();
        }
        else
        {
            _unsure = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _unsure.Tick += (_, _) => { _unsure!.Stop(); _sure = false; OnPropertyChanged(nameof(ClearText)); };
            _unsure.Start();
        }
        _sure = !_sure;
        OnPropertyChanged(nameof(ClearText));
    }
}

/// A colour, what it stands for, and an amount. With no colour, the name starts where one would be.
public sealed record GraphKey(System.Windows.Media.Brush? Colour, string Name, string Amount);

/// What the mouse is on in the graph: when, and the figures.
public sealed record GraphTip(string Title, IReadOnlyList<GraphKey> Rows);

public enum NetworkList { Apps, Places, Countries }

/// One app, place or country in the Network page's lists.
public sealed record NetworkRow(string Key, NetworkList Kind, string Name, string Detail, ImageSource? Icon, long Down, long Up, double Share, bool IsChosen, bool Speeds)
{
    /// The app's colour in the graph, when the graph is by app.
    public System.Windows.Media.Brush? Colour { get; init; }
    public bool HasColour => Colour is not null;

    public bool IsApp => Kind == NetworkList.Apps;

    /// Stands in for a missing icon: a gear for Windows and its services, a window for a program, a
    /// house for the home network, and a globe for a place whose country is not known.
    public string Glyph => Icon is not null ? ""
        : !IsApp ? Key == PlaceKey.Local ? "\uE80F" : "\uE774"
        : Key == ProcessNames.Windows || Key.Contains('|') ? "\uE713" : "\uE737";

    private string Text(long n) => Speeds ? NetworkText.Speed(n, SettingsService.Instance.Settings.NetworkUnitBits) : NetworkText.Amount(n);
    public string DownText => Text(Down);
    public string UpText => Text(Up);

    /// The bar behind the row: its share of the largest one's amount.
    public GridLength Filled => new(Math.Clamp(Share, 0, 1), GridUnitType.Star);
    public GridLength Rest => new(1 - Math.Clamp(Share, 0, 1), GridUnitType.Star);
}

/// <summary>
/// The small flags beside countries and websites, cut from one picture (Resources/Network/pack-flags.py).
/// </summary>
internal static class CountryFlags
{
    private const int Width = 32, Height = 24;

    private static readonly Lazy<BitmapSource?> Sheet = new(() =>
    {
        try
        {
            var sheet = new BitmapImage();
            sheet.BeginInit();
            sheet.UriSource = new Uri("pack://application:,,,/Resources/Icons/flags.png");
            sheet.CacheOption = BitmapCacheOption.OnLoad;
            sheet.EndInit();
            sheet.Freeze();
            return sheet;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            return null;        // a globe stands in
        }
    });

    private static readonly ConcurrentDictionary<string, ImageSource?> Known = new();

    /// The flag for a country's two letters, or null for anything else.
    public static ImageSource? Of(string code)
    {
        if (code.Length != 2 || code[0] is < 'A' or > 'Z' || code[1] is < 'A' or > 'Z') return null;
        return Known.GetOrAdd(code, c =>
        {
            if (Sheet.Value is not { } sheet) return null;
            var flag = new CroppedBitmap(sheet, new Int32Rect((c[1] - 'A') * Width, (c[0] - 'A') * Height, Width, Height));
            flag.Freeze();
            return flag;
        });
    }
}

/// <summary>
/// What an app, a place or a country is called on the page, and an app's icon. Read from the program's own
/// file once and remembered.
/// </summary>
internal static class NetworkNames
{
    private static readonly ConcurrentDictionary<string, (string Name, string Detail, ImageSource? Icon)> Known = new(StringComparer.OrdinalIgnoreCase);

    public static (string Name, string Detail, ImageSource? Icon) App(string file)
    {
        if (file == ProcessNames.Unknown) return (Lang.T("Programs that have closed"), "", null);
        if (file == ProcessNames.Windows) return ("Windows", Lang.T("file sharing and Windows itself"), null);

        int bar = file.IndexOf('|');
        if (bar > 0) return (Known.GetOrAdd(file, f => (ServiceName(f[(bar + 1)..]), "", null)).Name, Lang.T("Windows service"), null);
        return Known.GetOrAdd(file, Read);
    }

    /// Whether an app can be named without opening its program.
    public static bool IsKnown(string file) => file == ProcessNames.Unknown || file == ProcessNames.Windows || Known.ContainsKey(file);

    /// Its name if that is known, and the file's until it is.
    public static string Quick(string file) => IsKnown(file) ? App(file).Name : file.Contains('|') ? file[(file.IndexOf('|') + 1)..] : Path.GetFileNameWithoutExtension(file);

    /// An app's name, and the file it is without its folder.
    public static (string Name, string File) File(string file)
    {
        int bar = file.IndexOf('|');
        return (App(file).Name, bar > 0 ? file[(bar + 1)..] : file.Contains('\\') ? Path.GetFileName(file) : "");
    }

    /// A place by its name, with the country most of it was in beside it.
    public static (string Name, string Detail, ImageSource? Icon) Place(string place, string country) => place switch
    {
        ""                          => (Lang.T("Everywhere else"), "", null),
        NetworkWatcher.LocalNetwork => (Lang.T("Your own network"), "", null),
        PlaceKey.Past               => (Lang.T("Not known"), Lang.T("from Windows' own record"), null),
        _ => (place, country.Length > 0 ? Country(country) : IPAddress.TryParse(place, out _) ? Lang.T("address with no name") : "", null),
    };

    /// A country's name in Pulse's language, from the names Windows itself carries.
    public static string Country(string code)
    {
        if (code.Length == 0) return Lang.T("Not known");
        if (code == PlaceKey.Local) return Lang.T("Your own network");
        return CountryNames.GetOrAdd((Lang.Current, code), key =>
        {
            try
            {
                var name = new char[128];
                int length = uloc_getDisplayCountry("und_" + key.Code, key.Language, name, name.Length, out int error);
                return error <= 0 && length is > 0 and <= 128 ? new string(name, 0, length) : key.Code;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return key.Code;        // Windows 10 before 2019
            }
        });
    }

    private static readonly ConcurrentDictionary<(string Language, string Code), string> CountryNames = new();

    private static (string, string, ImageSource?) Read(string file)
    {
        string exe = Path.GetFileName(file), name = Path.GetFileNameWithoutExtension(file);
        ImageSource? icon = null;
        try
        {
            if (System.IO.File.Exists(file))
            {
                if (FileVersionInfo.GetVersionInfo(file).FileDescription?.Trim() is { Length: > 0 and < 60 } described) name = described;
                using var image = System.Drawing.Icon.ExtractAssociatedIcon(file);
                if (image is not null)
                {
                    icon = Imaging.CreateBitmapSourceFromHIcon(image.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
                    icon.Freeze();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
        {
            // Uninstalled since, or not ours to read: its file name says enough.
        }
        return (name, exe, icon);
    }

    private static string ServiceName(string service)
    {
        var manager = OpenSCManagerW(null, null, 1);
        if (manager == 0) return service;
        try
        {
            var text = new char[512]; uint length = (uint)text.Length;
            return GetServiceDisplayNameW(manager, service, text, ref length) ? new string(text, 0, (int)length) : service;
        }
        finally { CloseServiceHandle(manager); }
    }

    [DllImport("icu.dll", CharSet = CharSet.Unicode)] private static extern int uloc_getDisplayCountry([MarshalAs(UnmanagedType.LPStr)] string locale, [MarshalAs(UnmanagedType.LPStr)] string inLanguage, [Out] char[] name, int size, out int error);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern nint OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern bool GetServiceDisplayNameW(nint manager, string service, [Out] char[] name, ref uint length);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(nint handle);
}
