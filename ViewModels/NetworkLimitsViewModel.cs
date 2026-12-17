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
    public IReadOnlyList<LimitRow> Apps { get => _apps; private set => Set(ref _apps, value); }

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
    private List<AppChoice> _all = new();

    public bool IsEditing { get => _isEditing; private set => Set(ref _isEditing, value); }
    public bool IsNew => _editing is null;
    public string EditTitle => IsNew ? Lang.T("New data limit") : Lang.T("Change the limit");

    public bool ForEverything { get => _forEverything; private set { if (Set(ref _forEverything, value)) Shown(); } }
    public bool ForOneApp => !ForEverything;
    public bool PicksApp => ForOneApp && IsNew;
    public bool ChangesApp => ForOneApp && !IsNew;
    public string Amount { get => _amount; set { Set(ref _amount, value); Problem = ""; } }
    public bool InGb { get => _inGb; private set { if (Set(ref _inGb, value)) OnPropertyChanged(nameof(InMb)); } }
    public bool InMb => !InGb;
    public bool IsDay => _every == LimitEvery.Day;
    public bool IsWeek => _every == LimitEvery.Week;
    public bool IsMonth => _every == LimitEvery.Month;
    public string StartDay { get => _startDay; set { Set(ref _startDay, value); Problem = ""; } }
    /// In GB, for everything only.
    public string Already { get => _already; set { Set(ref _already, value); Problem = ""; } }
    public bool Tell { get => _tell; set => Set(ref _tell, value); }
    public bool PauseApp { get => _pauseApp; set => Set(ref _pauseApp, value); }
    public string Problem { get => _problem; private set { if (Set(ref _problem, value)) OnPropertyChanged(nameof(HasProblem)); } }
    public bool HasProblem => Problem.Length > 0;

    public string FindApp { get => _find; set { if (Set(ref _find, value)) OnPropertyChanged(nameof(Choices)); } }
    public IReadOnlyList<AppChoice> Choices => _all.Where(a => NetworkText.Matches(FindApp, a.Name, a.Detail)).Take(50).ToList();
    public AppChoice? App { get => _app; set { if (Set(ref _app, value)) { Problem = ""; Shown(); } } }
    public bool HasApp => App is not null;

    /// Windows and its services are told about, never paused.
    public bool CanPauseApp => ForOneApp && App is { } a && AppPause.CanPause(a.File);
    public bool CannotPauseApp => ForOneApp && App is not null && !CanPauseApp;

    private void Shown()
    {
        foreach (var name in new[] { nameof(IsNew), nameof(EditTitle), nameof(ForEverything), nameof(ForOneApp), nameof(PicksApp), nameof(ChangesApp), nameof(HasApp), nameof(CanPauseApp), nameof(CannotPauseApp), nameof(IsDay), nameof(IsWeek), nameof(IsMonth), nameof(Choices) }) OnPropertyChanged(name);
    }

    public void New()
    {
        _editing = null;
        Fill(new NetworkLimit(), everything: !HasEverything, null);
        // The apps of the last month, the largest first: one of those is what a limit is for.
        var history = NetworkUseService.Instance.History;
        Task.Run(() =>
        {
            var from = DateTime.Today.AddDays(-29);
            var days = history.Days().Where(d => d >= DateOnly.FromDateTime(from)).Select(d => (d, history.Read(d))).ToList();
            return NetworkSummary.Of(days, from, TimeSpan.FromDays(30), 1).Apps.Where(a => a.File.Length > 0).Select(a => AppChoice.Of(a.Name, a.File)).ToList();
        }).ContinueWith(task => { if (!task.IsFaulted) { _all = task.Result; OnPropertyChanged(nameof(Choices)); } }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    public void Edit(LimitRow row)
    {
        _editing = row.State.Limit;
        Fill(_editing, _editing.IsEverything, _editing.IsEverything ? null : AppChoice.Of(_editing.App, _editing.File));
    }

    private void Fill(NetworkLimit limit, bool everything, AppChoice? app)
    {
        bool gb = limit.Bytes == 0 || limit.Bytes >= 1L << 30;
        _inGb = gb; _every = limit.Every; _tell = limit.Tell; _pauseApp = limit.Pause; _problem = ""; _find = "";
        _amount = limit.Bytes == 0 ? "" : Number(limit.Bytes / (gb ? 1L << 30 : 1L << 20));
        _startDay = limit.StartDay.ToString(CultureInfo.CurrentCulture);
        var (from, _) = limit.Stretch(DateOnly.FromDateTime(DateTime.Now), CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek);
        _already = limit.AlreadyIn(from) is > 0 and var a ? Number(a / (double)(1L << 30)) : "";
        _forEverything = everything; _app = app;
        OnPropertyChanged("");
        IsEditing = true;
    }

    private static string Number(double n) => Math.Round(n, 2).ToString("0.##", CultureInfo.CurrentCulture);

    public void Cancel() { IsEditing = false; _editing = null; }
    public void ChooseFor(bool everything) => ForEverything = everything;
    public void ChooseUnit(bool gb) => InGb = gb;
    public void ChooseEvery(LimitEvery every) { _every = every; Shown(); }

    public void Done()
    {
        if (ForOneApp && App is null) { Problem = Lang.T("Choose an app first."); return; }
        if (!Read(Amount, out var amount) || amount <= 0 || amount > 1_000_000) { Problem = Lang.T("How much? A number such as 20."); return; }
        int day = 1; double already = 0;
        if (IsMonth && (!int.TryParse(StartDay.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out day) || day is < 1 or > 31)) { Problem = Lang.T("The day of the month is from 1 to 31."); return; }
        if (ForEverything && Already.Trim().Length > 0 && (!Read(Already, out already) || already < 0 || already > 1_000_000)) { Problem = Lang.T("What is already used is a number of GB, or empty."); return; }

        var limit = new NetworkLimit
        {
            App = ForEverything ? "" : App!.Key, File = ForEverything ? "" : App!.File, Bytes = (long)(amount * (InGb ? 1L << 30 : 1L << 20)),
            Every = _every, StartDay = day, Tell = Tell, Pause = PauseApp && CanPauseApp, Already = (long)(already * (1L << 30)),
        };
        limit.AlreadyFrom = limit.Stretch(DateOnly.FromDateTime(DateTime.Now), CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek).From;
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
public sealed record AppChoice(string Key, string File, string Name, string Detail, ImageSource? Icon)
{
    public static AppChoice Of(string key, string file) { var (name, detail, icon) = NetworkNames.App(file); return new(key, file, name, detail, icon); }
    public string Glyph => Icon is not null ? "" : AppPause.CanPause(File) ? "\uE737" : "\uE713";
}

/// One limit as the card shows it.
public sealed class LimitRow
{
    public LimitState State { get; }
    public AppChoice? App { get; }

    public LimitRow(LimitState state)
    {
        State = state;
        if (!state.Limit.IsEverything) App = AppChoice.Of(state.Limit.App, state.Limit.File);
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
