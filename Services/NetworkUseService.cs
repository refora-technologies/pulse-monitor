using System.IO;
using Pulse.Models.Network;

namespace Pulse.Services;

/// <summary>
/// What this PC used the network for: asks the sensor host to count it, keeps the history, and
/// hands the latest to the Network page.
/// </summary>
/// <remarks>
/// The history names programs and sites, so it stays in one folder on this PC, is never sent
/// anywhere, and is never written to Pulse's log or its diagnostics file. Turning it off stops the
/// counting itself, not only the showing.
/// </remarks>
public sealed class NetworkUseService : IDisposable
{
    private static readonly Lazy<NetworkUseService> LazyInstance = new(() => new NetworkUseService());
    public static NetworkUseService Instance => LazyInstance.Value;

    private readonly object _gate = new();
    private bool _on, _started;
    private DateOnly _day;
    private long _today;

    // Old days are deleted whether or not anything is being counted: switching it off must not
    // keep what was recorded for longer.
    private readonly System.Threading.Timer _tidy;

    private NetworkUseService() => _tidy = new System.Threading.Timer(_ => Tidy());

    public NetworkHistory History { get; } = new(Path.Combine(DataFolder.Root, "network"));

    /// The last traffic received, and when. Null until the first, and again once turned off.
    public NetworkReading? Latest { get; private set; }

    /// Received and sent since midnight, or null while it is not being counted.
    public long? TodayBytes { get { lock (_gate) return _on && Latest is not null ? _today : null; } }

    /// Windows would not let the sensor host count it. The host keeps trying.
    public bool IsRefused { get; private set; }

    /// Raised on the thread that reads from the sensor host, once per reading.
    public event Action<NetworkReading>? Updated;

    public void Start()
    {
        lock (_gate)
        {
            if (_started) return;
            _started = true;
        }
        HardwareService.Instance.NetworkUsed += OnUsed;
        SettingsService.Instance.SettingsChanged += OnSettings;
        Apply();
        TidyNow();
    }

    private void OnSettings(object? sender, EventArgs e) => Apply();

    private void Apply()
    {
        var settings = SettingsService.Instance.Settings;
        lock (_gate)
        {
            if (History.KeepDays != settings.NetworkKeepDays) { History.KeepDays = settings.NetworkKeepDays; if (_started) TidyNow(); }
            if (_on == settings.CountNetworkUse) return;
            _on = settings.CountNetworkUse;
            if (!_on) { History.Flush(); Latest = null; IsRefused = false; }
        }
        HardwareService.Instance.CountNetwork(settings.CountNetworkUse);
    }

    private void OnUsed(NetworkReading reading)
    {
        lock (_gate)
        {
            if (!_on) return;       // one already on its way when it was turned off
            IsRefused = !reading.IsCounted;
            if (IsRefused) { Latest = null; return; }

            var now = DateTime.Now;
            History.Add(reading, now);
            var today = DateOnly.FromDateTime(now);
            if (_day != today) { _day = today; _today = History.Read(today).Sum(u => u.Down + u.Up); }      // this reading included
            else _today += reading.Uses.Sum(u => u.Total);
            Latest = reading;
        }
        Updated?.Invoke(reading);
    }

    private void TidyNow() => _tidy.Change(TimeSpan.Zero, TimeSpan.FromHours(6));

    private void Tidy()
    {
        try { History.Tidy(DateOnly.FromDateTime(DateTime.Now)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Warn(nameof(NetworkUseService), $"Old network history could not be deleted: {ex.GetType().Name}");
        }
    }

    /// Deletes everything recorded.
    public void Clear()
    {
        lock (_gate) { History.Clear(); _day = default; }
    }

    /// Writes the last minute. Windows ending the session does not wait for an orderly close.
    public void Flush() => History.Flush();

    public void Dispose()
    {
        _tidy.Dispose();
        if (!_started) return;
        HardwareService.Instance.NetworkUsed -= OnUsed;
        SettingsService.Instance.SettingsChanged -= OnSettings;
        History.Flush();
    }
}
