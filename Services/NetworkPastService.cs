using System.IO;
using System.Runtime.InteropServices;
using Pulse.Models.Network;

namespace Pulse.Services;

/// <summary>
/// Fills the hours Pulse was not there to count from Windows' own record: before it was installed,
/// and while it was closed.
/// </summary>
/// <remarks>
/// Once after each start, the newest week first, on a quiet thread of its own. An hour Pulse counted
/// any of is left as Pulse has it. What was cleared, and what passed while the counting was switched
/// off, is not brought back.
/// </remarks>
public sealed class NetworkPastService : IDisposable
{
    private static readonly Lazy<NetworkPastService> LazyInstance = new(() => new NetworkPastService());
    public static NetworkPastService Instance => LazyInstance.Value;

    private static string PathOf => Path.Combine(DataFolder.Root, "network", "windows.mark");

    private readonly object _gate = new();
    private int _run;
    private volatile bool _busy;

    /// The first look back is under way, so there may soon be more to show.
    public bool IsBusy => _busy;

    /// Something was added, or there is nothing more to add.
    public event Action? Filled;

    public void Start()
    {
        int run;
        lock (_gate) run = ++_run;
        _busy = true;
        new Thread(() =>
        {
            Thread.Sleep(4000);         // the rest of Pulse starts first
            try { Fill(run); }
            // A record Windows will not give is one less thing to show, and no more than that.
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException)
            {
                LogService.Warn(nameof(NetworkPastService), $"Windows' own record of network use could not be read: {ex.GetType().Name} 0x{ex.HResult:X8}");
            }
            finally { lock (_gate) if (run == _run) _busy = false; }
            Filled?.Invoke();
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Earlier network use" }.Start();
    }

    /// The history was cleared, or the counting switched off: nothing before now is brought back.
    public void Forget()
    {
        lock (_gate)
        {
            _run++; _busy = false;
            var now = DateTime.Now;
            try { PastUse.Save(PathOf, new(now, now)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogService.Warn(nameof(NetworkPastService), $"It could not be noted from when to count: {ex.GetType().Name}");
            }
        }
    }

    public void Dispose() { lock (_gate) _run++; }

    private bool Goes(int run) { lock (_gate) return run == _run; }

    private void Fill(int run)
    {
        var history = NetworkUseService.Instance.History;
        var mark = PastUse.Load(PathOf);
        var now = DateTime.Now; var to = now.Date.AddHours(now.Hour);       // the hour that is not over is Pulse's
        var first = now.Date.AddDays(-Math.Min(history.KeepDays, PastUse.MostDays));
        foreach (var from in new[] { mark.From, mark.To }) if (from > first) first = from;

        IReadOnlySet<int> Recorded(DateOnly day) => history.Read(day).Select(u => u.Minute / 60).ToHashSet();
        if (PastUse.Missing(first, to, Recorded).Count > 0)
        {
            using var record = new WindowsNetworkRecord();
            var drives = Drives(); var store = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase); var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var known = history.Days().TakeLast(14).SelectMany(history.Read).Select(u => u.App).Where(a => a.Contains('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int hours = 0;

            for (var end = to; end > first; end = end.AddDays(-7))
            {
                var start = end.AddDays(-7) > first ? end.AddDays(-7) : first;
                var missing = PastUse.Missing(start, end, Recorded).ToHashSet();
                if (missing.Count == 0) continue;
                foreach (var day in record.Hours(missing.Min(), missing.Max().AddHours(1)).Where(h => missing.Contains(h.Hour)).GroupBy(h => DateOnly.FromDateTime(h.Hour)).OrderByDescending(d => d.Key))
                {
                    var uses = new List<MinuteUse>();
                    foreach (var hour in day)
                    {
                        if (!Goes(run)) return;
                        foreach (var use in record.Read(hour.Connection, hour.Hour)) uses.Add(new(hour.Hour.Hour * 60, Name(use.Id), PlaceKey.Past, use.Down, use.Up));
                    }
                    if (!Goes(run)) return;
                    if (uses.Count > 0) { history.AddPast(day.Key, uses); hours += uses.Select(u => u.Minute).Distinct().Count(); }
                }
                Filled?.Invoke();
            }
            if (hours > 0) LogService.Info(nameof(NetworkPastService), $"{hours} hours Pulse was not counting are filled from Windows' own record.");

            string Name(string id)
            {
                if (names.TryGetValue(id, out var name)) return name;
                name = PastUse.AppOf(id, known, drives, family => store.TryGetValue(family, out var p) ? p : store[family] = InstalledApps.StoreProgram(family));
                // The record is in small letters throughout; the file itself knows how it is written.
                if (name.Contains('\\') && !known.Contains(name) && File.Exists(name))
                    name = Directory.EnumerateFiles(Path.GetDirectoryName(name)!, Path.GetFileName(name)).FirstOrDefault() ?? name;
                return names[id] = name;
            }
        }
        lock (_gate) if (run == _run) PastUse.Save(PathOf, mark with { To = to });
    }

    private static Dictionary<string, string> Drives()
    {
        var drives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var text = new char[1024];
        for (char letter = 'A'; letter <= 'Z'; letter++)
            if (QueryDosDeviceW(letter + ":", text, (uint)text.Length) > 0) drives.TryAdd(new string(text, 0, Array.IndexOf(text, '\0')), letter + ":");
        return drives;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint QueryDosDeviceW(string device, [Out] char[] target, uint size);
}
