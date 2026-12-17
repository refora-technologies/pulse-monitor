using System.IO;
using System.Globalization;
using System.Text;

namespace Pulse.Models.Network;

/// One minute of one app talking to one place. Minute counts from midnight, local time.
public readonly record struct MinuteUse(int Minute, string App, string Place, long Down, long Up);

/// <summary>
/// What each app sent and received, where, minute by minute, kept on this PC.
/// </summary>
/// <remarks>
/// <para>
/// One small text file per day, only ever added to, one line a minute. A crash or a power cut can
/// spoil the last line and nothing else, and reading skips a line it cannot use. Nothing is written
/// for a minute with no traffic.
/// </para>
/// <para>
/// A day older than <see cref="MinuteDays"/> is rewritten by the hour, which keeps three months to
/// a few megabytes, and one older than the chosen time is deleted.
/// </para>
/// </remarks>
public sealed class NetworkHistory
{
    /// How long the detail is by the minute before it is kept by the hour.
    public const int MinuteDays = 7;

    /// Places kept per app and minute. The rest of that minute is kept as one amount.
    public const int PlacesPerMinute = 12;

    /// And per app and hour, once a day is kept by the hour.
    public const int PlacesPerHour = 30;

    private const string Header = "pulse-network 1";

    private readonly string _folder;
    private readonly object _lock = new();

    // The minute being counted, not yet written.
    private DateTime _minute;
    private readonly Dictionary<(string App, string Place), (long Down, long Up)> _pending = new();

    // The names already written to the open day's file, with their numbers there.
    private DateOnly _openDay;
    private Names _apps = new(), _places = new();

    public NetworkHistory(string folder) => _folder = folder;

    /// How many days are kept besides today. Besides, because thirty must reach back over the whole
    /// of a month with 31, or a monthly limit would lose its first day on its last.
    public int KeepDays { get; set; } = 90;

    /// Why the last write failed, or null. The page says so rather than showing totals that quietly stopped.
    public string? Problem { get; private set; }

    public void Add(NetworkReading reading, DateTime now)
    {
        lock (_lock)
        {
            var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
            if (minute != _minute) { WritePending(); _minute = minute; }

            foreach (var use in reading.Uses)
            {
                if (use.Total <= 0) continue;
                var key = (use.App, use.Place);
                var had = _pending.GetValueOrDefault(key);
                _pending[key] = (had.Down + use.Down, had.Up + use.Up);
            }
        }
    }

    /// Adds hours of a day from somewhere else than Pulse's own counting, each as its first minute.
    public void AddPast(DateOnly day, IReadOnlyCollection<MinuteUse> uses)
    {
        lock (_lock)
        {
            WritePending();
            Forget();       // the names it adds are numbered after the ones in the file
            var path = PathOf(day);
            Directory.CreateDirectory(_folder);
            var had = ReadFile(path);
            Names apps = new(had.Apps), places = new(had.Places);
            var text = new StringBuilder();
            if (!had.Exists) text.Append(Header).Append('\n');
            else if (!had.EndsCleanly) text.Append("x\n");
            foreach (var hour in uses.GroupBy(u => u.Minute).OrderBy(h => h.Key))
            {
                var line = new StringBuilder("m ").Append(hour.Key.ToString(CultureInfo.InvariantCulture));
                foreach (var use in hour.GroupBy(u => (u.App, u.Place)))
                {
                    int app = apps.Number(text, 'a', use.Key.App), place = places.Number(text, 'p', use.Key.Place);
                    line.Append(CultureInfo.InvariantCulture, $" {app},{place},{use.Sum(u => u.Down)},{use.Sum(u => u.Up)}");
                }
                text.Append(line).Append('\n');
            }
            File.AppendAllText(path, text.ToString());
        }
    }

    /// Writes the minute so far. Called when Pulse closes, so the last minute is not lost.
    public void Flush() { lock (_lock) WritePending(); }

    /// Everything recorded for one day, the minute being counted included.
    public List<MinuteUse> Read(DateOnly day)
    {
        lock (_lock)
        {
            var list = ReadFile(PathOf(day)).Uses;
            if (DateOnly.FromDateTime(_minute) == day)
                foreach (var ((app, place), (down, up)) in _pending)
                    list.Add(new(MinuteOf(_minute), app, place, down, up));
            return list;
        }
    }

    /// The days there is something for, oldest first.
    public List<DateOnly> Days()
    {
        lock (_lock)
        {
            var days = Files().Select(f => f.Day).ToList();
            var current = DateOnly.FromDateTime(_minute);
            if (_pending.Count > 0 && !days.Contains(current)) days.Add(current);
            days.Sort();
            return days;
        }
    }

    /// Deletes everything recorded, the current minute too.
    public void Clear()
    {
        lock (_lock)
        {
            _pending.Clear();
            Forget();
            foreach (var (path, _) in Files()) File.Delete(path);
        }
    }

    /// Deletes days past their time and makes older ones smaller. Run once a day.
    public void Tidy(DateOnly today)
    {
        lock (_lock)
        {
            foreach (var (path, day) in Files())
            {
                try
                {
                    int age = today.DayNumber - day.DayNumber;
                    if (age > Math.Max(1, KeepDays)) { File.Delete(path); continue; }
                    if (age > MinuteDays && day != _openDay) MakeHourly(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Problem = ex.Message;   // tried again tomorrow
                }
            }
        }
    }

    // ── The file ───────────────────────────────────────────────────────────
    //
    //   pulse-network 1h            the format, and "h" once it is by the hour
    //   a C:\...\browser.exe        the next app, numbered from 0 in order
    //   p example.com               the next place, likewise
    //   m 615 0,0,5120,300 0,1,9,9  a minute, then app, place, down, up for each pair

    private void WritePending()
    {
        if (_pending.Count == 0) return;
        var day = DateOnly.FromDateTime(_minute);
        var path = PathOf(day);
        try
        {
            Directory.CreateDirectory(_folder);
            var text = new StringBuilder();

            if (day != _openDay || !File.Exists(path))
            {
                _openDay = day;
                var known = ReadFile(path);
                _apps = new(known.Apps); _places = new(known.Places);
                if (!known.Exists) text.Append(Header).Append('\n');
                else if (!known.EndsCleanly) text.Append("x\n");   // spoils a number cut short by a crash, so it is not read as a smaller one
            }

            var rows = _pending.GroupBy(p => p.Key.App)
                .SelectMany(app => NetworkLine.Fold(app.Select(p => new NetworkUse(p.Key.App, p.Key.Place, p.Value.Down, p.Value.Up)).ToList(), PlacesPerMinute))
                .ToList();
            var line = new StringBuilder("m ").Append(MinuteOf(_minute).ToString(CultureInfo.InvariantCulture));
            foreach (var use in rows)
            {
                int app = _apps.Number(text, 'a', use.App), place = _places.Number(text, 'p', use.Place);
                line.Append(CultureInfo.InvariantCulture, $" {app},{place},{use.Down},{use.Up}");
            }
            text.Append(line).Append('\n');

            File.AppendAllText(path, text.ToString());
            _pending.Clear();
            Problem = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept and tried again with the next minute's, unless the disk stays unwritable for so
            // long that keeping them would grow without end.
            Problem = ex.Message;
            Forget();
            if (_pending.Count > 20_000) _pending.Clear();
        }
    }

    private void Forget() { _openDay = default; _apps = new(); _places = new(); }

    /// The names in one file and the number each has there: its place among the lines of its kind.
    private sealed class Names
    {
        private readonly Dictionary<string, int> _numbers = new();
        private int _lines;

        public Names() { }
        public Names(List<string> inFile) { foreach (var name in inFile) _numbers.TryAdd(name, _lines++); }

        /// The name's number, with a line for it added to the text the first time.
        public int Number(StringBuilder text, char kind, string name)
        {
            name = name.Replace('\n', ' ').Replace('\r', ' ');
            if (_numbers.TryGetValue(name, out var i)) return i;
            text.Append(kind).Append(' ').Append(name).Append('\n');
            return _numbers[name] = _lines++;
        }
    }

    private sealed class Day
    {
        public bool Exists, EndsCleanly = true, Hourly;
        public readonly List<string> Apps = new(), Places = new();
        public readonly List<MinuteUse> Uses = new();
    }

    private static Day ReadFile(string path)
    {
        var day = new Day();
        string text;
        try
        {
            if (!File.Exists(path)) return day;
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return day; }

        day.Exists = text.Length > 0;
        day.EndsCleanly = text.Length == 0 || text[^1] == '\n';
        foreach (var row in text.Split('\n'))
        {
            if (row.StartsWith(Header, StringComparison.Ordinal)) day.Hourly = row.EndsWith('h');
            else if (row.StartsWith("a ", StringComparison.Ordinal)) day.Apps.Add(row[2..]);
            else if (row.StartsWith("p ", StringComparison.Ordinal)) day.Places.Add(row[2..]);
            else if (row.StartsWith("m ", StringComparison.Ordinal)) ReadMinute(row, day);
        }
        return day;
    }

    private static void ReadMinute(string row, Day day)
    {
        var parts = row.Split(' ');
        if (parts.Length < 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minute) || minute >= 24 * 60) return;
        foreach (var part in parts.Skip(2))
        {
            var n = part.Split(',');
            if (n.Length == 4
                && int.TryParse(n[0], NumberStyles.None, CultureInfo.InvariantCulture, out var app) && app < day.Apps.Count
                && int.TryParse(n[1], NumberStyles.None, CultureInfo.InvariantCulture, out var place) && place < day.Places.Count
                && long.TryParse(n[2], NumberStyles.None, CultureInfo.InvariantCulture, out var down)
                && long.TryParse(n[3], NumberStyles.None, CultureInfo.InvariantCulture, out var up))
                day.Uses.Add(new(minute, day.Apps[app], day.Places[place], down, up));
        }
    }

    private static void MakeHourly(string path)
    {
        var day = ReadFile(path);
        if (day.Hourly || !day.Exists) return;

        var text = new StringBuilder(Header).Append("h\n");
        Names apps = new(), places = new();
        foreach (var hour in day.Uses.GroupBy(u => u.Minute / 60).OrderBy(h => h.Key))
        {
            var line = new StringBuilder("m ").Append((hour.Key * 60).ToString(CultureInfo.InvariantCulture));
            var uses = hour.GroupBy(u => (u.App, u.Place)).Select(g => new NetworkUse(g.Key.App, g.Key.Place, g.Sum(u => u.Down), g.Sum(u => u.Up)));
            foreach (var use in uses.GroupBy(u => u.App).SelectMany(app => NetworkLine.Fold(app.ToList(), PlacesPerHour)))
            {
                int app = apps.Number(text, 'a', use.App), place = places.Number(text, 'p', use.Place);
                line.Append(CultureInfo.InvariantCulture, $" {app},{place},{use.Down},{use.Up}");
            }
            text.Append(line).Append('\n');
        }

        // Written beside it and then swapped in, so a power cut leaves the old file or the new one.
        var temp = path + ".new";
        File.WriteAllText(temp, text.ToString());
        File.Move(temp, path, overwrite: true);
    }

    private static int MinuteOf(DateTime t) => t.Hour * 60 + t.Minute;

    private string PathOf(DateOnly day) => Path.Combine(_folder, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".txt");

    private List<(string Path, DateOnly Day)> Files()
    {
        var list = new List<(string, DateOnly)>();
        if (!Directory.Exists(_folder)) return list;
        foreach (var path in Directory.EnumerateFiles(_folder, "*.txt"))
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                list.Add((path, day));
        return list;
    }
}
