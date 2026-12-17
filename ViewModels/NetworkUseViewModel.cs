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

namespace Pulse.ViewModels;

public enum NetworkPeriod { Now, Today, Week, Month, All }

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
    private readonly Queue<NetworkReading> _recent = new();
    private bool _watching;
    private int _asked;

    /// Days before today, which no longer change, so months are not read again every few seconds.
    private ConcurrentDictionary<DateOnly, List<MinuteUse>> _days = new();

    public NetworkUseViewModel()
    {
        _again = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(15) };
        _again.Tick += (_, _) => { if (Period != NetworkPeriod.Now) Refresh(); };
    }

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
                _again.Start();
                Refresh();
            }
            else
            {
                NetworkUseService.Instance.Updated -= OnUpdated;
                _again.Stop();
                _recent.Clear();
                _days = new();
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
            if (!Set(ref _period, value)) return;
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
            var oldest = DateOnly.FromDateTime(DateTime.Now).AddDays(1 - days);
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

    private string? _app, _place, _country;
    private bool _allApps, _allPlaces, _countries;

    /// Chooses a row, or lets go of it when it is the one chosen.
    public void Choose(NetworkRow row)
    {
        string? now = row.Kind switch { NetworkList.Apps => _app, NetworkList.Places => _place, _ => _country };
        var next = now == row.Key ? null : row.Key;
        if (row.Kind == NetworkList.Apps) _app = next; else if (row.Kind == NetworkList.Places) _place = next; else _country = next;
        Refresh();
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
            _recent.Clear();
            Refresh();
        }
    }

    // ── What is shown ──────────────────────────────────────────────────────

    private string _down = "", _up = "", _when = "", _message = "", _top = "", _start = "", _middle = "", _end = "", _choice = "";
    public string Down { get => _down; private set => Set(ref _down, value); }
    public string Up { get => _up; private set => Set(ref _up, value); }

    /// What the two amounts cover: the period, or the bar under the mouse.
    public string When { get => _when; private set => Set(ref _when, value); }

    /// Why there is nothing to show, or empty.
    public string Message { get => _message; private set { if (Set(ref _message, value)) OnPropertyChanged(nameof(HasMessage)); } }
    public bool HasMessage => Message.Length > 0;

    public string Top { get => _top; private set => Set(ref _top, value); }
    public string Start { get => _start; private set => Set(ref _start, value); }
    public string Middle { get => _middle; private set => Set(ref _middle, value); }
    public string End { get => _end; private set => Set(ref _end, value); }

    /// The app or place the page is narrowed to, or empty.
    public string Choice { get => _choice; private set { if (Set(ref _choice, value)) OnPropertyChanged(nameof(HasChoice)); } }
    public bool HasChoice => Choice.Length > 0;

    private IReadOnlyList<(long Down, long Up)> _bars = Array.Empty<(long, long)>();
    public IReadOnlyList<(long Down, long Up)> Bars { get => _bars; private set => Set(ref _bars, value); }

    private IReadOnlyList<NetworkRow> _apps = Array.Empty<NetworkRow>(), _places = Array.Empty<NetworkRow>();
    public IReadOnlyList<NetworkRow> Apps { get => _apps; private set => Set(ref _apps, value); }
    public IReadOnlyList<NetworkRow> Places { get => _places; private set => Set(ref _places, value); }

    private string _moreApps = "", _morePlaces = "";
    public string MoreApps { get => _moreApps; private set { if (Set(ref _moreApps, value)) OnPropertyChanged(nameof(HasMoreApps)); } }
    public string MorePlaces { get => _morePlaces; private set { if (Set(ref _morePlaces, value)) OnPropertyChanged(nameof(HasMorePlaces)); } }
    public bool HasMoreApps => MoreApps.Length > 0;
    public bool HasMorePlaces => MorePlaces.Length > 0;

    private (string Down, string Up, string When) _whole;
    private DateTime _from;
    private TimeSpan _step;

    /// The mouse is on a bar, or on none (-1): its time and amounts stand where the totals are.
    public void PointAt(int bar)
    {
        if (bar < 0 || bar >= Bars.Count) { (Down, Up, When) = _whole; return; }
        var (down, up) = Bars[bar];
        Down = Text(down); Up = Text(up);
        if (Period == NetworkPeriod.Now) { When = _whole.When; return; }
        var at = _from + _step * bar;
        When = _step > TimeSpan.FromDays(1) ? Day(at, "d MMM") + " – " + Day(at + _step - TimeSpan.FromDays(1), "d MMM")
            : _step == TimeSpan.FromDays(1) ? Day(at, "ddd d MMM")
            : (Period == NetworkPeriod.Today ? "" : Day(at, "ddd d MMM") + ", ") + Clock(at) + " – " + Clock(at + _step);
    }

    /// Days and months are words, so they are in Pulse's language; the clock is as Windows shows it.
    private static string Day(DateTime at, string format)
    {
        var culture = CultureInfo.CurrentCulture;
        if (culture.TwoLetterISOLanguageName != Lang.Current.Split('-')[0])
        {
            try { culture = CultureInfo.GetCultureInfo(Lang.Current); }
            catch (CultureNotFoundException) { }        // a language Windows has no calendar words for
        }
        return at.ToString(format, culture);
    }

    private static string Clock(DateTime at) => at.ToString("t", CultureInfo.CurrentCulture);

    private string Text(long amount) => Period == NetworkPeriod.Now
        ? NetworkText.Speed(amount, SettingsService.Instance.Settings.NetworkUnitBits)
        : NetworkText.Amount(amount);

    private void OnUpdated(NetworkReading reading) => _dispatcher.BeginInvoke(() =>
    {
        if (!_watching) return;
        _recent.Enqueue(reading);
        while (_recent.Count > 30) _recent.Dequeue();
        if (Period == NetworkPeriod.Now || HasMessage) Refresh();
    });

    public override void RefreshLanguage() { base.RefreshLanguage(); Refresh(); }

    private void Refresh()
    {
        if (!_watching) return;
        int asked = ++_asked;
        var period = Period; var app = _app; var place = _place; var country = _country; bool countries = _countries;
        var recent = _recent.ToList(); var known = _days;

        Task.Run(() =>
        {
            var found = period == NetworkPeriod.Now ? Now(recent, app, place, country) : Past(period, app, place, country, known);
            var s = found.Summary;
            return found with
            {
                Apps = Rows(s.Apps, NetworkList.Apps, app, period),
                Places = countries ? Rows(s.Countries, NetworkList.Countries, country, period) : Rows(s.Places, NetworkList.Places, place, period),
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
                return;
            }
            Show(task.Result, period);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private sealed record Found(NetworkSummary Summary, DateTime From, TimeSpan Step, bool Any, List<NetworkRow> Apps, List<NetworkRow> Places, List<string> Choice);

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

    private static Found Past(NetworkPeriod period, string? app, string? place, string? country, ConcurrentDictionary<DateOnly, List<MinuteUse>> known)
    {
        var (from, step, bars) = Reach(period);
        var days = Days(from, known);
        var summary = NetworkSummary.Of(days, from, step, bars, app, place, country);
        return new Found(summary, from, step, days.Any(d => d.Item2.Count > 0), new(), new(), new());
    }

    /// The last minute, as speeds. The lists are the last few readings together, so a program that
    /// sends now and then does not jump in and out of them.
    private static Found Now(List<NetworkReading> recent, string? app, string? place, string? country)
    {
        var day = DateOnly.MinValue; var start = day.ToDateTime(TimeOnly.MinValue); var minute = TimeSpan.FromMinutes(1);
        var bars = new (long, long)[30]; int at = 30 - recent.Count;
        foreach (var r in recent)
        {
            var one = NetworkSummary.Of(new[] { (day, Uses(new[] { r })) }, start, minute, 1, app, place, country);
            bars[at++] = (PerSecond(one.Down, r.Milliseconds), PerSecond(one.Up, r.Milliseconds));
        }
        var last = recent.TakeLast(3).ToList(); long ms = Math.Max(1, last.Sum(r => r.Milliseconds));
        var all = NetworkSummary.Of(new[] { (day, Uses(last)) }, start, minute, 1, app, place, country);
        return new Found(all.AsSpeeds(ms, bars), default, default, recent.Count > 0, new(), new(), new());

        static List<MinuteUse> Uses(IEnumerable<NetworkReading> from) => from.SelectMany(r => r.Uses).Select(u => new MinuteUse(0, u.App, u.Place, u.Down, u.Up)).ToList();
        static long PerSecond(long bytes, long ms) => bytes * 1000 / Math.Max(1, ms);
    }

    private void Show(Found found, NetworkPeriod period)
    {
        var s = found.Summary;
        _from = found.From; _step = found.Step;
        Bars = s.Bars;

        _whole = (Text(s.Down), Text(s.Up), period switch
        {
            NetworkPeriod.Now   => Lang.T("Right now"),
            NetworkPeriod.Today => Lang.T("Today"),
            NetworkPeriod.Week  => Lang.T("Last 7 days"),
            NetworkPeriod.All   => Keep == 365 ? Lang.T("Last 12 months") : Lang.T("Last {0} days", Keep),
            _                   => Lang.T("Last 30 days"),
        });
        (Down, Up, When) = _whole;

        long top = s.Bars.Count == 0 ? 0 : s.Bars.Max(b => b.Down + b.Up);
        Top = top > 0 ? Text(top) : "";
        string weeks = Keep == 365 ? "MMM yyyy" : "d MMM";
        (Start, Middle, End) = period switch
        {
            NetworkPeriod.Now   => (Lang.T("A minute ago"), "", Lang.T("Now")),
            NetworkPeriod.Today => (Clock(_from), Clock(_from + _step * 24), Clock(_from + _step * 48)),
            NetworkPeriod.Week  => (At(0, "ddd d"), At(12, "ddd d"), At(24, "ddd d")),
            NetworkPeriod.All   => (At(0, weeks), At(s.Bars.Count / 2, weeks), Day(DateTime.Today, weeks)),
            _                   => (At(0, "d MMM"), At(15, "d MMM"), At(29, "d MMM")),
        };
        string At(int bar, string format) => Day(_from + _step * bar, format);

        Apps = found.Apps.Take(_allApps ? Long : Short).ToList();
        Places = found.Places.Take(_allPlaces ? Long : Short).ToList();
        MoreApps = More(found.Apps.Count, _allApps);
        MorePlaces = More(found.Places.Count, _allPlaces);
        Choice = string.Join(" · ", found.Choice);

        Message = !IsOn && !found.Any ? Lang.T("Switch this on to see which apps use your connection, where the data goes, and how much. It's counted and kept on this PC only.")
                : found.Any ? ""
                : NetworkUseService.Instance.IsRefused ? Lang.T("Windows didn't let Pulse count network use. Pulse tries again every minute, and the reason is in its log.")
                : NetworkUseService.Instance.Latest is null ? Lang.T("Waiting for the first numbers. They come with the sensor readings.")
                : Lang.T("Nothing has used the network yet.");

        // Zero is a figure too, and there is none to give.
        if (HasMessage) { _whole = ("--", "--", _whole.When); (Down, Up, When) = _whole; }
    }

    private static string More(int count, bool all) =>
        count <= Short ? "" : all ? Lang.T("Show fewer") : Lang.T("Show {0} more", Math.Min(count, Long) - Short);

    private static List<NetworkRow> Rows(IReadOnlyList<NetworkRank> ranks, NetworkList kind, string? chosen, NetworkPeriod period)
    {
        long most = ranks.Count == 0 ? 0 : ranks.Max(r => r.Total);
        return ranks.Take(Long).Select(r =>
        {
            var (name, detail, icon) = kind switch
            {
                NetworkList.Apps   => NetworkNames.App(r.File),
                NetworkList.Places => NetworkNames.Place(r.Name, r.Country),
                _                  => (NetworkNames.Country(r.Name), "", null),
            };
            return new NetworkRow(r.Name, kind, name, detail, icon, r.Down, r.Up, most == 0 ? 0 : (double)r.Total / most, string.Equals(r.Name, chosen, StringComparison.OrdinalIgnoreCase), period == NetworkPeriod.Now);
        }).ToList();
    }

    // ── Saving it as a file ────────────────────────────────────────────────

    private string _saved = "";
    private DispatcherTimer? _savedGone;

    /// "Save as CSV", and for a moment after, how that went.
    public string SaveText => _saved.Length > 0 ? _saved : Lang.T("Save as CSV");

    /// Writes what the page shows, the app or place it is narrowed to included, as a table.
    public async Task Save(string path)
    {
        var (from, _, _) = Reach(Period); bool byHour = Period is NetworkPeriod.Month or NetworkPeriod.All;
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
                NetworkCsv.Write(to, Days(from, known), from, byHour, separator, NetworkNames.File, p => NetworkNames.Place(p, "").Name,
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

public enum NetworkList { Apps, Places, Countries }

/// One app, place or country in the Network page's lists.
public sealed record NetworkRow(string Key, NetworkList Kind, string Name, string Detail, ImageSource? Icon, long Down, long Up, double Share, bool IsChosen, bool Speeds)
{
    public bool IsApp => Kind == NetworkList.Apps;

    /// Stands in for a missing icon: a gear for Windows and its services, a window for a program.
    public string Glyph => Icon is not null ? "" : Key == ProcessNames.Windows || Key.Contains('|') ? "\uE713" : "\uE737";

    private string Text(long n) => Speeds ? NetworkText.Speed(n, SettingsService.Instance.Settings.NetworkUnitBits) : NetworkText.Amount(n);
    public string DownText => Text(Down);
    public string UpText => Text(Up);

    /// The bar behind the row: its share of the largest one's amount.
    public GridLength Filled => new(Math.Clamp(Share, 0, 1), GridUnitType.Star);
    public GridLength Rest => new(1 - Math.Clamp(Share, 0, 1), GridUnitType.Star);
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
