using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Pulse.Models;
using Pulse.Models.Network;
using Pulse.Services;
using Pulse.Views;

namespace Pulse.ViewModels;

/// <summary>
/// The data limits card on the Network page: how each limit stands, and setting one.
/// </summary>
public sealed class NetworkLimitsViewModel : BaseViewModel
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _again;
    private bool _watching;

    public NetworkLimitsViewModel()
    {
        _again = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(15) };
        _again.Tick += (_, _) => RefreshLine();
    }

    public bool Watching
    {
        get => _watching;
        set
        {
            if (_watching == value) return;
            _watching = value;
            if (value) { NetworkLimitService.Instance.Changed += OnChanged; _again.Start(); Refresh(); RefreshLine(); }
            else { NetworkLimitService.Instance.Changed -= OnChanged; _again.Stop(); Cancel(); }
        }
    }

    private void OnChanged() => _dispatcher.BeginInvoke(() => { if (_watching) Refresh(); });
    public override void RefreshLanguage() { base.RefreshLanguage(); Refresh(); RefreshLine(); }

    // ── How they stand ─────────────────────────────────────────────────────

    private LimitRow? _everything;
    public LimitRow? Everything { get => _everything; private set { if (Set(ref _everything, value)) OnPropertyChanged(nameof(HasEverything)); } }
    public bool HasEverything => Everything is not null;

    private IReadOnlyList<LimitRow> _apps = Array.Empty<LimitRow>();
    public IReadOnlyList<LimitRow> Apps { get => _apps; private set { if (Set(ref _apps, value)) OnPropertyChanged(nameof(HasApps)); } }
    public bool HasApps => Apps.Count > 0;

    private bool _hasAny, _refused;
    public bool HasAny { get => _hasAny; private set => Set(ref _hasAny, value); }

    /// Windows would not let an app be paused.
    public bool IsPauseRefused { get => _refused; private set => Set(ref _refused, value); }

    private void Refresh()
    {
        var states = NetworkLimitService.Instance.States();
        Everything = states.FirstOrDefault(s => s.Limit.IsEverything) is { } all ? new LimitRow(all) : null;
        Apps = states.Where(s => !s.Limit.IsEverything).OrderByDescending(s => s.Share).Select(s => new LimitRow(s)).ToList();
        HasAny = states.Count > 0;
        IsPauseRefused = NetworkLimitService.Instance.IsPauseRefused;
        if (!HasEverything) ShowLine = false;
    }

    public void Let(LimitRow row) => NetworkLimitService.Instance.Let(row.State.Limit);

    // ── The line climbing to the limit ─────────────────────────────────────

    private bool _showLine;
    public bool ShowLine { get => _showLine; private set { if (Set(ref _showLine, value)) OnPropertyChanged(nameof(LineText)); } }
    public string LineText => ShowLine ? Lang.T("Hide the graph") : Lang.T("Show the graph");
    public void ToggleLine() { ShowLine = !ShowLine && HasEverything; RefreshLine(); }

    private LimitLine? _line;
    public LimitLine? Line { get => _line; private set => Set(ref _line, value); }

    private void RefreshLine()
    {
        if (!_watching || !ShowLine || NetworkLimitService.Instance.States().FirstOrDefault(s => s.Limit.IsEverything) is not { } state) return;
        Task.Run(() =>
        {
            var start = state.From.ToDateTime(TimeOnly.MinValue); var end = state.Next.ToDateTime(TimeOnly.MinValue); var now = DateTime.Now;
            bool hours = state.Limit.Every == LimitEvery.Day; int steps = hours ? 24 : state.Next.DayNumber - state.From.DayNumber;
            var each = new long[steps]; var history = NetworkUseService.Instance.History;
            foreach (var day in history.Days().Where(d => d >= state.From && d < state.Next))
                foreach (var use in history.Read(day))
                    if (state.Limit.Counts("", use.Place)) each[hours ? use.Minute / 60 : day.DayNumber - state.From.DayNumber] += use.Down + use.Up;

            double at = (now - start) / (end - start) * steps;
            var points = new List<(double, double)> { (0, state.Limit.AlreadyIn(state.From)) };
            for (int i = 0; i < steps && i < at; i++) points.Add((Math.Min(i + 1, at), points[^1].Item2 + each[i]));
            return new LimitLine(points, steps, state.Limit.Bytes, NetworkLimit.Forecast((long)points[^1].Item2, start, end, now), state.Limit.Tell,
                hours ? Clock(start) : NetworkUseViewModel.Day(start, "d MMM"), hours ? Clock(now) : NetworkUseViewModel.Day(now, "d MMM"), hours ? Clock(end) : NetworkUseViewModel.Day(end.AddDays(-1), "d MMM"));
        }).ContinueWith(task =>
        {
            if (task.IsFaulted) LogService.Warn(nameof(NetworkLimitsViewModel), $"The limit's graph could not be drawn: {task.Exception!.InnerException?.GetType().Name}");
            else if (_watching) Line = task.Result;
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());

        static string Clock(DateTime at) => at.ToString("t", CultureInfo.CurrentCulture);
    }

    // ── Setting one ────────────────────────────────────────────────────────

    private NetworkLimit? _editing;
    private bool _isEditing, _forEverything, _tell = true, _pauseApp, _inGb = true;
    private string _amount = "", _startDay = "1", _already = "", _problem = "", _find = "";
    private LimitEvery _every = LimitEvery.Month;
    private AppChoice? _app;
    private List<AppChoice> _used = new(), _all = new();

    /// The apps on this PC, kept for the next time the list is opened and read again behind it.
    private static List<InstalledApp>? _installed;
    private bool _isLooking;

    /// What each app used on each of the last days, so a limit is chosen knowing it. Empty is everything.
    private Dictionary<string, Dictionary<DateOnly, long>> _daily = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEditing { get => _isEditing; private set => Set(ref _isEditing, value); }
    public bool IsNew => _editing is null;
    public string EditTitle => IsNew ? Lang.T("New data limit") : Lang.T("Change the limit");
    public string DoneText => IsNew ? Lang.T("Set limit") : Lang.T("Save");

    public bool ForEverything => _forEverything;
    public bool ForOneApp => !ForEverything;

    /// The list of apps stands only until one is chosen; then the rest of the form does.
    public bool PicksApp => ForOneApp && App is null;
    public bool HasApp => ForOneApp && App is not null;
    public bool CanPickAnother => HasApp && IsNew;
    public bool ShowsForm => ForEverything || App is not null;

    public string Amount { get => _amount; set { if (Set(ref _amount, value)) Typed(); } }
    public bool InGb => _inGb;
    public bool InMb => !InGb;
    public bool IsDay => _every == LimitEvery.Day;
    public bool IsWeek => _every == LimitEvery.Week;
    public bool IsMonth => _every == LimitEvery.Month;
    public string StartDay { get => _startDay; set { if (Set(ref _startDay, value)) Typed(); } }
    /// In GB, for everything only.
    public string Already { get => _already; set { if (Set(ref _already, value)) Typed(); } }
    public bool Tell { get => _tell; set { if (Set(ref _tell, value)) Explain(); } }
    public bool PauseApp { get => _pauseApp; set { if (Set(ref _pauseApp, value)) Explain(); } }

    /// What is wrong, and in which box. Said once Set limit is pressed, and taken back with the next key.
    public string Problem => _problem;
    private enum Box { None, Amount, Day, Already }
    private Box _wrong;
    public bool IsAmountWrong => _wrong == Box.Amount;
    public bool IsDayWrong => _wrong == Box.Day;
    public bool IsAlreadyWrong => _wrong == Box.Already;
    public bool IsLowerWrong => IsDayWrong || IsAlreadyWrong;

    private void Say(Box wrong, string problem)
    {
        if (_wrong == wrong && _problem == problem) return;
        (_wrong, _problem) = (wrong, problem);
        foreach (var name in new[] { nameof(Problem), nameof(IsAmountWrong), nameof(IsDayWrong), nameof(IsAlreadyWrong), nameof(IsLowerWrong) }) OnPropertyChanged(name);
    }

    public string FindApp { get => _find; set { if (Set(ref _find, value)) Found(); } }
    public IReadOnlyList<AppChoice> Choices { get; private set; } = Array.Empty<AppChoice>();

    /// The same with a heading over each part: what has been online, then the other apps on this PC.
    public IReadOnlyList<object> Rows { get; private set; } = Array.Empty<object>();
    public bool NoChoices => Choices.Count == 0;
    public string NothingText => _installed is null ? Lang.T("Looking for the apps on this PC…") : Lang.T("No app by that name. You can choose its program file instead.");

    private void Found()
    {
        Choices = _all.Where(a => NetworkText.Matches(FindApp, a.Name, a.Detail, a.Also)).ToList();
        Rows = Choices.GroupBy(a => a.IsUsed).SelectMany(g => g.Prepend<object>(new AppHeading(g.Key ? Lang.T("Used in the last 30 days") : Lang.T("Also on this PC")))).ToList();
        foreach (var name in new[] { nameof(Choices), nameof(Rows), nameof(NoChoices), nameof(NothingText) }) OnPropertyChanged(name);
    }
    public AppChoice? App => _app;

    /// Windows and its services are told about, never paused.
    public bool CanPauseApp => HasApp && AppPause.CanPause(App!.File);
    public bool CannotPauseApp => HasApp && !CanPauseApp;

    // What the limit will do, in words, as it is being set.
    private string _usual = "", _rule = "", _after = "", _warning = "";
    public string Usual { get => _usual; private set => Set(ref _usual, value); }
    public string Rule { get => _rule; private set => Set(ref _rule, value); }
    public string After { get => _after; private set => Set(ref _after, value); }
    public string Warning { get => _warning; private set { if (Set(ref _warning, value)) OnPropertyChanged(nameof(HasWarning)); } }
    public bool HasWarning => Warning.Length > 0;

    private void Typed() { Say(Box.None, ""); Explain(); }

    private void Shown()
    {
        foreach (var name in new[] { nameof(IsNew), nameof(EditTitle), nameof(DoneText), nameof(ForEverything), nameof(ForOneApp), nameof(PicksApp), nameof(HasApp), nameof(CanPickAnother), nameof(ShowsForm), nameof(App),
                                     nameof(CanPauseApp), nameof(CannotPauseApp), nameof(InGb), nameof(InMb), nameof(IsDay), nameof(IsWeek), nameof(IsMonth) }) OnPropertyChanged(name);
        if (PicksApp) Found();      // the list is not on show otherwise
        Explain();
    }

    /// A new limit: for everything, or for an app still to be chosen.
    public void New(bool forApp)
    {
        _editing = null;
        Fill(new NetworkLimit(), everything: !forApp, null);
        ReadUse();
    }

    /// A limit for this app: the one it has, or a new one.
    public void For(string key, string file)
    {
        _editing = NetworkLimitService.Instance.States().FirstOrDefault(s => NetworkSummary.SameApp(s.Limit.App, key))?.Limit;
        Fill(_editing ?? new NetworkLimit(), everything: false, _editing is null ? AppChoice.Of(key, file) : AppChoice.Of(_editing));
        ReadUse();
    }

    public void Edit(LimitRow row)
    {
        _editing = row.State.Limit;
        Fill(_editing, _editing.IsEverything, _editing.IsEverything ? null : AppChoice.Of(_editing));
        ReadUse();
    }

    private void Fill(NetworkLimit limit, bool everything, AppChoice? app)
    {
        bool gb = limit.Bytes == 0 || limit.Bytes >= 1L << 30;
        _inGb = gb; _every = limit.Every; _tell = limit.Tell; _pauseApp = limit.Pause; _wrong = Box.None; _problem = ""; _find = "";
        _amount = limit.Bytes == 0 ? "" : Number(limit.Bytes / (double)(gb ? 1L << 30 : 1L << 20));
        _startDay = limit.StartDay.ToString(CultureInfo.CurrentCulture);
        _already = limit.AlreadyIn(Stretch(limit).From) is > 0 and var a ? Number(a / (double)(1L << 30)) : "";
        _forEverything = everything; _app = app;
        OnPropertyChanged("");
        Found();
        Explain();
        IsEditing = true;
    }

    private static (DateOnly From, DateOnly Next) Stretch(NetworkLimit limit) =>
        limit.Stretch(DateOnly.FromDateTime(DateTime.Now), CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek);

    /// What each app used lately, read off the interface's thread. The largest first: one of those
    /// is what a limit is for.
    private void ReadUse()
    {
        var history = NetworkUseService.Instance.History;
        Task.Run(() =>
        {
            var daily = new Dictionary<string, Dictionary<DateOnly, long>>(StringComparer.OrdinalIgnoreCase) { [""] = new() };
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            var from = DateOnly.FromDateTime(DateTime.Now).AddDays(-30);
            foreach (var day in history.Days().Where(d => d >= from))
            {
                daily[""][day] = 0;         // a day something was recorded on, if only at home
                foreach (var use in history.Read(day))
                {
                    if (PlaceKey.Name(use.Place) is PlaceKey.Local or PlaceKey.Past) continue;
                    if (!keys.TryGetValue(use.App, out var key)) keys[use.App] = key = NetworkSummary.AppKey(use.App);
                    daily[""][day] += use.Down + use.Up;
                    if (key.Length == 0) continue;
                    files[key] = use.App;
                    if (!daily.TryGetValue(key, out var own)) daily[key] = own = new();
                    own[day] = own.GetValueOrDefault(day) + use.Down + use.Up;
                }
            }
            var all = daily.Where(d => d.Key.Length > 0).OrderByDescending(d => d.Value.Values.Sum())
                .Select(d => AppChoice.Of(d.Key, files[d.Key]) with { Used = NetworkText.Amount(d.Value.Values.Sum()) }).ToList();
            return (daily, all);
        }).ContinueWith(task =>
        {
            if (task.IsFaulted)
            {
                LogService.Warn(nameof(NetworkLimitsViewModel), $"What the apps used could not be read: {task.Exception!.InnerException?.GetType().Name}");
                return;
            }
            (_daily, _used) = task.Result;
            Together();
            Explain();
            ReadInstalled();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// The other apps on this PC, for a limit set before an app has used anything.
    private void ReadInstalled()
    {
        if (_isLooking) return;
        _isLooking = true;
        Task.Run(InstalledApps.Read).ContinueWith(task =>
        {
            _isLooking = false;
            if (task.IsFaulted) LogService.Warn(nameof(NetworkLimitsViewModel), $"The apps on this PC could not be read: {task.Exception!.InnerException?.GetType().Name}");
            _installed = task.IsFaulted ? _installed ?? new() : task.Result;
            Together();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// What has been online, the largest first, then every other app on this PC by its name.
    private void Together()
    {
        var limited = NetworkLimitService.Instance.States().Where(s => !s.Limit.IsEverything).Select(s => s.Limit.App).ToList();
        var others = (_installed ?? new()).Select(a => new AppChoice(NetworkSummary.AppKey(a.File), a.File, a.Name, AppChoice.FileName(a.File))).ToList();
        var all = new List<AppChoice>();
        foreach (var app in _used) all.Add(app with { IsUsed = true, Also = others.FirstOrDefault(o => NetworkSummary.SameApp(o.Key, app.Key))?.Name ?? "" });
        others.RemoveAll(o => _used.Any(a => NetworkSummary.SameApp(o.Key, a.Key)));
        _all = all.Concat(others).Select(a => a with { HasLimit = limited.Any(l => NetworkSummary.SameApp(l, a.Key)) }).ToList();
        Found();
    }

    private static string Number(double n) => Math.Round(n, 2).ToString("0.##", CultureInfo.CurrentCulture);

    public void Cancel() { IsEditing = false; _editing = null; }
    public void ChooseFor(bool everything) { _forEverything = everything; Say(Box.None, ""); Shown(); }
    public void ChooseUnit(bool gb) { _inGb = gb; Say(Box.None, ""); Shown(); }
    public void ChooseEvery(LimitEvery every) { _every = every; Say(Box.None, ""); Shown(); }

    /// An app from the list. One that has a limit already opens that one, so it is never set twice.
    public void Choose(AppChoice app)
    {
        if (app.HasLimit) { For(app.Key, app.File); return; }
        _app = app; Say(Box.None, "");
        Shown();
    }

    /// A program that is in no list, by its file.
    public void ChooseFile(string file)
    {
        var key = NetworkSummary.AppKey(file);
        Choose(_all.FirstOrDefault(a => NetworkSummary.SameApp(a.Key, key)) ?? AppChoice.Of(key, file));
    }

    public void ChooseAnother() { _app = null; Say(Box.None, ""); Shown(); }

    /// What is typed, or what is wrong with it.
    private (NetworkLimit? Limit, Box Wrong, string Problem) Typing()
    {
        if (PicksApp) return (null, Box.None, "");
        if (Amount.Trim().Length == 0) return (null, Box.Amount, Lang.T("Type how much, such as 20."));
        if (!Read(Amount, out var amount)) return (null, Box.Amount, Lang.T("This has to be a number, such as 20 or 1.5."));
        if (amount * (InGb ? 1024 : 1) < 1) return (null, Box.Amount, Lang.T("At least 1 MB."));
        if (amount / (InGb ? 1 : 1024) > 1_000_000) return (null, Box.Amount, Lang.T("That is more than Pulse can count to."));
        int day = 1; double already = 0;
        if (IsMonth && (!int.TryParse(StartDay.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out day) || day is < 1 or > 31)) return (null, Box.Day, Lang.T("The day of the month is from 1 to 31."));
        if (ForEverything && Already.Trim().Length > 0 && (!Read(Already, out already) || already < 0 || already > 1_000_000)) return (null, Box.Already, Lang.T("What is already used is a number of GB, or empty."));

        var limit = new NetworkLimit
        {
            App = ForEverything ? "" : App!.Key, File = ForEverything ? "" : App!.File, Name = ForEverything ? "" : App!.Name, Bytes = (long)(amount * (InGb ? 1L << 30 : 1L << 20)),
            Every = _every, StartDay = day, Tell = Tell, Pause = PauseApp && CanPauseApp, Already = (long)(already * (1L << 30)),
        };
        limit.AlreadyFrom = Stretch(limit).From;
        return (limit, Box.None, "");
    }

    private void Explain()
    {
        if (!ShowsForm) { Usual = Rule = After = Warning = ""; return; }
        var key = ForEverything ? "" : App!.Key; string name = ForEverything ? Lang.T("This PC") : App!.Name;
        var own = _daily.GetValueOrDefault(key); int recorded = _daily.TryGetValue("", out var all) ? all.Count : 0;

        // Usual is an average over days there is a record of, not over days Pulse was not there.
        int length = _every switch { LimitEvery.Day => 1, LimitEvery.Week => 7, _ => 30 };
        Usual = own is null || recorded == 0 ? ForEverything ? Lang.T("Nothing is recorded for it yet.") : Lang.T("Not seen online yet. If it goes online through another program of its own, that one shows in the list once it has.")
            : recorded < 3 ? Lang.T("Used so far: {0}", NetworkText.Amount(own.Values.Sum()))
            : _every switch
            {
                LimitEvery.Day  => Lang.T("Usually about {0} a day", NetworkText.Amount(own.Values.Sum() / recorded * length)),
                LimitEvery.Week => Lang.T("Usually about {0} a week", NetworkText.Amount(own.Values.Sum() / recorded * length)),
                _               => Lang.T("Usually about {0} a month", NetworkText.Amount(own.Values.Sum() / recorded * length)),
            };

        if (Typing().Limit is not { } limit) { Rule = After = Warning = ""; return; }
        string most = NetworkText.Plain(NetworkText.Amount(limit.Bytes));
        var (from, next) = Stretch(limit); var again = NetworkUseViewModel.Day(next.ToDateTime(TimeOnly.MinValue), _every == LimitEvery.Week ? "dddd d MMM" : "d MMM");
        Rule = _every switch
        {
            LimitEvery.Day  => Lang.T("{0}: at most {1} a day. It starts again at midnight.", name, most),
            LimitEvery.Week => Lang.T("{0}: at most {1} a week. It starts again on {2}.", name, most, again),
            _               => Lang.T("{0}: at most {1} a month. It starts again on {2}.", name, most, again),
        };
        string warn = NetworkText.Plain(NetworkText.Amount(limit.Bytes / 100 * NetworkLimit.WarnPercent));
        After = limit.Pause ? Tell ? Lang.T("You are told at {0}. At {1} it goes off the internet until it starts again.", warn, most) : Lang.T("At {0} it goes off the internet until it starts again.", most)
            : Tell ? Lang.T("You are told at {0} and at {1}. Nothing is stopped.", warn, most) : Lang.T("You see it here only. Nothing is stopped.");

        long used = (own?.Where(d => d.Key >= from).Sum(d => d.Value) ?? 0) + limit.AlreadyIn(from);
        Warning = !limit.IsReached(used) ? ""
            : limit.Pause ? Lang.T("{0} is used already, so it goes off the internet right away.", NetworkText.Amount(used))
            : Lang.T("{0} is used already, so the limit is reached right away.", NetworkText.Amount(used));
    }

    public void Done()
    {
        var (limit, wrong, problem) = Typing();
        Say(wrong, problem);
        if (limit is null) return;
        NetworkLimitService.Instance.Put(limit);
        Cancel(); Refresh(); RefreshLine();
    }

    public void RemoveEdited()
    {
        if (_editing is { } limit) NetworkLimitService.Instance.Remove(limit);
        Cancel(); Refresh();
    }

    /// "1.5" and "1,5" alike, whichever this PC writes.
    private static bool Read(string text, out double number) =>
        double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number);
}

/// An app a limit can be for.
public sealed record AppChoice(string Key, string File, string Name, string Detail)
{
    /// Over the last month, for the list.
    public string Used { get; init; } = "";
    public bool HasLimit { get; init; }
    public bool IsUsed { get; init; }

    /// What the Start menu calls it, when the program's own file says something else.
    public string Also { get; init; } = "";

    /// <summary>Read from the program's file when it is first drawn.</summary>
    /// <remarks>
    /// Bound with IsAsync, so not on the interface's thread: an antivirus may hold up the first
    /// look into a program for many seconds (18 were measured for one).
    /// </remarks>
    public ImageSource? Icon => NetworkNames.App(File).Icon;

    /// Until then, or when it has none.
    public string Glyph => AppPause.CanPause(File) ? "\uE737" : "\uE713";

    public static AppChoice Of(string key, string file) { var (name, detail, _) = NetworkNames.App(file); return new(key, file, name, detail); }
    public static AppChoice Of(NetworkLimit limit) => string.IsNullOrEmpty(limit.Name) ? Of(limit.App, limit.File) : new(limit.App, limit.File, limit.Name, FileName(limit.File));
    public static string FileName(string file) => file[(file.LastIndexOf('\\') + 1)..];
}

/// Over a part of the list of apps.
public sealed record AppHeading(string Text);

/// One limit as the card shows it.
public sealed class LimitRow
{
    public LimitState State { get; }
    public AppChoice? App { get; }

    public LimitRow(LimitState state)
    {
        State = state;
        if (!state.Limit.IsEverything) App = AppChoice.Of(state.Limit);
    }

    private static readonly Brush Fine = NetworkGraph.Solid(0xFF, 0x8B, 0x6C, 0xF0), Close = NetworkGraph.Solid(0xFF, 0xD9, 0xA0, 0x33), Over = NetworkGraph.Solid(0xFF, 0xEB, 0x62, 0x63);

    public string Name => App?.Name ?? "";
    public string Used => NetworkText.Amount(State.Used);
    public string Most => NetworkText.Plain(NetworkText.Amount(State.Limit.Bytes));
    public string OfMost => Lang.T("of {0}", Most);
    public string UsedOfMost => Lang.T("{0} of {1}", Used, Most);

    private bool IsOver => State.Limit.IsReached(State.Used);
    private bool IsClose => State.Limit.IsClose(State.Used);
    public Brush Bar => IsOver ? Over : IsClose ? Close : Fine;
    public bool IsFine => !IsClose;
    public GridLength Filled => new(Math.Clamp(State.Share, 0, 1), GridUnitType.Star);
    public GridLength Rest => new(1 - Math.Clamp(State.Share, 0, 1), GridUnitType.Star);

    /// Where an even pace would be today, for the mark on the bar.
    private double Pace => Math.Clamp((DateTime.Now - Start) / (End - Start), 0, 1);
    public GridLength PaceBefore => new(Pace, GridUnitType.Star);
    public GridLength PaceAfter => new(1 - Pace, GridUnitType.Star);
    private DateTime Start => State.From.ToDateTime(TimeOnly.MinValue);
    private DateTime End => State.Next.ToDateTime(TimeOnly.MinValue);

    public string Every => State.Limit.Every switch { LimitEvery.Day => Lang.T("a day"), LimitEvery.Week => Lang.T("a week"), _ => Lang.T("a month") };
    public string Title => State.Limit.Every switch { LimitEvery.Day => Lang.T("Today"), LimitEvery.Week => Lang.T("This week"), _ => Lang.T("This month") };
    public string Again => State.Limit.Every == LimitEvery.Day ? Lang.T("starts again at midnight") : Lang.T("starts again on {0}", NetworkUseViewModel.Day(End, "d MMM"));

    private long? Ahead => NetworkLimit.Forecast(State.Used, Start, End, DateTime.Now);
    public string Forecast => IsOver ? Lang.T("The limit is reached.") : Ahead is { } n ? Lang.T("About {0} by the end, at this pace", NetworkText.Amount(n)) : Lang.T("Too early to say where it is heading.");
    public bool IsHeadingOver => !IsOver && Ahead is { } n && n > State.Limit.Bytes;
    public string HeadingOver => IsHeadingOver ? Lang.T("{0} too much", NetworkText.Amount(Ahead!.Value - State.Limit.Bytes)) : "";

    public bool IsPaused => State.IsPaused;
    public string Note => IsPaused ? State.Limit.Every == LimitEvery.Day ? Lang.T("Off the internet until midnight") : Lang.T("Off the internet until {0}", NetworkUseViewModel.Day(End, "d MMM"))
        : IsOver ? State.Limit.LetFrom == State.From && State.Limit.Pause ? Lang.T("Reached, and let to continue") : Lang.T("Reached") : "";
    public bool HasNote => Note.Length > 0;
}

/// The climb towards a limit: how much by when, and where it is heading.
public sealed record LimitLine(IReadOnlyList<(double At, double Used)> Points, int Steps, long Limit, long? Forecast, bool Warns, string Start, string Now, string End);
