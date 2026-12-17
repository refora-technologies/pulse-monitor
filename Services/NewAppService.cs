using Pulse.Models.Network;

namespace Pulse.Services;

/// <summary>
/// Notices an app using the internet for the first time, when that is asked for.
/// </summary>
public sealed class NewAppService
{
    private static readonly Lazy<NewAppService> LazyInstance = new(() => new NewAppService());
    public static NewAppService Instance => LazyInstance.Value;

    /// With less recorded than this every app would be news.
    public const int DaysToLearn = 3;

    private readonly object _gate = new();
    private readonly NewApps _apps = new();
    private bool _started;
    private DateOnly _learned;

    /// The app's file. Raised on the thread that reads from the sensor host.
    public event Action<string>? Found;

    /// Nothing is told yet, as there is too little to compare with.
    public bool IsLearning => NetworkUseService.Instance.History.Days().Count < DaysToLearn;

    public void Start()
    {
        if (_started) return;
        _started = true;
        NetworkUseService.Instance.Updated += OnUsed;
        NetworkUseService.Instance.Switched += () => { lock (_gate) _learned = default; };
        NetworkPastService.Instance.Filled += () => { lock (_gate) _learned = default; };      // more days to know apps from
        SettingsService.Instance.SettingsChanged += (_, _) => { if (!SettingsService.Instance.Settings.TellNewApps) lock (_gate) _learned = default; };
    }

    private void OnUsed(NetworkReading reading)
    {
        if (!SettingsService.Instance.Settings.TellNewApps) return;

        List<string> found;
        lock (_gate)
        {
            // Read again each day, as old days go, and after the history is cleared. What is in
            // this reading is in the history by now, so nothing is news the first time round.
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (_learned != today)
            {
                _learned = today;
                var history = NetworkUseService.Instance.History;
                _apps.Learn(history.Days().Select(history.Read));
                return;
            }
            found = _apps.In(reading);
            if (_apps.Days < DaysToLearn) return;
        }
        foreach (var file in found) Found?.Invoke(file);
    }
}
