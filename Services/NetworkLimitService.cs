using System.Globalization;
using System.IO;
using Pulse.Models.Network;

namespace Pulse.Services;

/// One limit and how it stands.
public sealed record LimitState(NetworkLimit Limit, long Used, DateOnly From, DateOnly Next, bool IsPaused)
{
    public double Share => Limit.Bytes <= 0 ? 0 : (double)Used / Limit.Bytes;
}

/// <summary>
/// The data limits: adds up what each has used, tells when one is close or reached, and keeps an
/// app off the internet where that was asked for.
/// </summary>
/// <remarks>
/// Only what Pulse counted is known: this PC, while Pulse runs. The limits name apps, so they are
/// kept beside the history and, like it, never reach the log or the diagnostics file.
/// </remarks>
public sealed class NetworkLimitService : IDisposable
{
    private static readonly Lazy<NetworkLimitService> LazyInstance = new(() => new NetworkLimitService());
    public static NetworkLimitService Instance => LazyInstance.Value;

    private readonly object _gate = new();
    private readonly AppPause _pause = new(Log);
    private readonly Dictionary<NetworkLimit, (DateOnly From, DateOnly Next, long Used)> _counted = new();

    /// Every file an app was seen as since Pulse started: an update moves many to a new folder.
    private readonly Dictionary<string, HashSet<string>> _files = new(StringComparer.OrdinalIgnoreCase);
    private List<NetworkLimit> _limits = new();
    private bool _started, _pauseRefused;

    // Midnight ends a pause whether or not a reading comes to notice it.
    private readonly System.Threading.Timer _clock;

    private NetworkLimitService() => _clock = new System.Threading.Timer(_ => Check(null));

    private static string PathOf => Path.Combine(DataFolder.Root, "network", "limits.json");

    /// After each reading, and after any change.
    public event Action? Changed;

    /// 80 or 100 percent of a limit is used, and it is to be told.
    public event Action<LimitState, int>? News;

    /// Windows would not let an app be paused; the page says so.
    public bool IsPauseRefused { get { lock (_gate) return _pauseRefused; } }

    public void Start()
    {
        lock (_gate)
        {
            if (_started) return;
            _started = true;
            _limits = NetworkLimit.Load(PathOf);
        }
        NetworkUseService.Instance.Updated += OnUsed;
        // A pause is for now; with the counting off there is nothing to say when it should end.
        NetworkUseService.Instance.Switched += OnSwitched;
        _clock.Change(TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    public List<LimitState> States()
    {
        lock (_gate) return _limits.Select(State).ToList();
    }

    /// Adds a limit, or puts it in the place of the one for the same app.
    public void Put(NetworkLimit limit)
    {
        lock (_gate)
        {
            _limits.RemoveAll(l => string.Equals(l.App, limit.App, StringComparison.OrdinalIgnoreCase));
            _limits.Add(limit);
            _counted.Clear();
            Save();
        }
        Check(null);
    }

    public void Remove(NetworkLimit limit)
    {
        lock (_gate) { _limits.Remove(limit); _counted.Remove(limit); Save(); }
        Check(null);
    }

    /// Lets a paused app continue until the limit starts again.
    public void Let(NetworkLimit limit)
    {
        lock (_gate) { limit.LetFrom = State(limit).From; Save(); }
        Check(null);
    }

    private void OnUsed(NetworkReading reading) => Check(reading);

    private void OnSwitched()
    {
        lock (_gate) _counted.Clear();      // off, or the history cleared: counted again from what there is
        Check(null);
    }

    private void Check(NetworkReading? reading)
    {
        var news = new List<(LimitState, int)>();
        lock (_gate)
        {
            if (_limits.Count == 0 && _pause.Paused.Count == 0) { if (reading is not null) return; }
            else
            {
                var today = DateOnly.FromDateTime(DateTime.Now);
                bool told = false;
                foreach (var limit in _limits)
                {
                    var (from, next) = limit.Stretch(today, CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek);
                    // Counted whole when it starts or changes, and by each reading after that. A
                    // whole count already has this reading, as the history has it first.
                    if (!_counted.TryGetValue(limit, out var had) || had.From != from) had = (from, next, Whole(limit, from, today));
                    else if (reading is not null) had.Used += reading.Uses.Where(u => limit.Counts(NetworkSummary.AppKey(u.App), u.Place)).Sum(u => u.Total);
                    _counted[limit] = had;

                    var state = State(limit);
                    int percent = limit.NewsAt(state.Used, from);
                    told |= limit.ToldFrom == from && percent > 0;
                    if (percent > 0) news.Add((state, percent));
                }
                if (told) Save();
                if (reading is not null) Remember(reading);
                Pause();
            }
        }
        // Outside the lock: whoever listens may ask for the states.
        foreach (var (state, percent) in news) News?.Invoke(state with { IsPaused = IsPaused(state.Limit) }, percent);
        Changed?.Invoke();
    }

    private static long Whole(NetworkLimit limit, DateOnly from, DateOnly today)
    {
        var history = NetworkUseService.Instance.History;
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        long used = 0;
        foreach (var day in history.Days().Where(d => d >= from && d <= today))
            foreach (var use in history.Read(day))
            {
                if (!keys.TryGetValue(use.App, out var key)) keys[use.App] = key = NetworkSummary.AppKey(use.App);
                if (limit.Counts(key, use.Place)) used += use.Down + use.Up;
            }
        return used;
    }

    private void Remember(NetworkReading reading)
    {
        foreach (var use in reading.Uses)
        {
            var key = NetworkSummary.AppKey(use.App);
            if (!_limits.Any(l => l.Pause && string.Equals(l.App, key, StringComparison.OrdinalIgnoreCase))) continue;
            if (!_files.TryGetValue(key, out var files)) _files[key] = files = new(StringComparer.OrdinalIgnoreCase);
            files.Add(use.App);
        }
    }

    private void Pause()
    {
        var files = !SettingsService.Instance.Settings.CountNetworkUse ? new List<string>()
            : _limits.Where(l => l.ShouldPause(State(l).Used, State(l).From))
                .SelectMany(l => (_files.TryGetValue(l.App, out var seen) ? seen : Enumerable.Empty<string>()).Append(l.File))
                .Where(f => AppPause.CanPause(f) && File.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _pauseRefused = !_pause.Set(files);
    }

    private bool IsPaused(NetworkLimit limit)
    {
        lock (_gate) return !limit.IsEverything && _pause.Paused.Any(f => string.Equals(NetworkSummary.AppKey(f), limit.App, StringComparison.OrdinalIgnoreCase));
    }

    private LimitState State(NetworkLimit limit)
    {
        if (!_counted.TryGetValue(limit, out var c))
        {
            var (from, next) = limit.Stretch(DateOnly.FromDateTime(DateTime.Now), CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek);
            c = (from, next, 0);
        }
        return new(limit, c.Used + limit.AlreadyIn(c.From), c.From, c.Next, IsPaused(limit));
    }

    private void Save()
    {
        try { NetworkLimit.Save(PathOf, _limits); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Warn(nameof(NetworkLimitService), $"The data limits could not be saved: {ex.GetType().Name}");
        }
    }

    private static void Log(string level, string text)
    {
        if (level == "warn") LogService.Warn(nameof(AppPause), text); else LogService.Info(nameof(AppPause), text);
    }

    public void Dispose()
    {
        _clock.Dispose();
        if (_started)
        {
            NetworkUseService.Instance.Updated -= OnUsed;
            NetworkUseService.Instance.Switched -= OnSwitched;
        }
        lock (_gate) _pause.Dispose();
    }
}
