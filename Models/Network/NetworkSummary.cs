using System.Globalization;
using System.Text.RegularExpressions;

namespace Pulse.Models.Network;

/// One name in a ranked list, an app or a place, with its amounts. For an app, the file it was
/// last seen as: <see cref="NetworkSummary.AppKey"/> leaves version numbers out of the name. For a
/// place, the country most of it was exchanged with.
public readonly record struct NetworkRank(string Name, long Down, long Up, string File = "", string Country = "")
{
    public long Total => Down + Up;
}

/// <summary>
/// The history turned into what the Network page shows for a stretch of time: the totals, the
/// bars, and who and where, largest first.
/// </summary>
/// <remarks>
/// Choosing an app narrows everything but the list of apps, and the same for a place and a country,
/// so the other choices stay in sight and each list answers for the others.
/// </remarks>
public sealed class NetworkSummary
{
    public long Down { get; private init; }
    public long Up { get; private init; }

    /// Amounts per step of time, oldest first.
    public IReadOnlyList<(long Down, long Up)> Bars { get; private init; } = Array.Empty<(long, long)>();

    /// Each app's share of every bar, both ways together, by the same keys as <see cref="Apps"/>.
    public IReadOnlyDictionary<string, long[]> AppBars { get; private init; } = new Dictionary<string, long[]>();

    public IReadOnlyList<NetworkRank> Apps { get; private init; } = Array.Empty<NetworkRank>();
    public IReadOnlyList<NetworkRank> Places { get; private init; } = Array.Empty<NetworkRank>();

    /// By code, with <see cref="PlaceKey.Local"/> for the home network and empty for not known.
    public IReadOnlyList<NetworkRank> Countries { get; private init; } = Array.Empty<NetworkRank>();

    /// <param name="days">Each day and what was recorded on it.</param>
    /// <param name="from">When the first bar starts, local time.</param>
    /// <param name="step">How long each bar covers.</param>
    /// <param name="bars">How many there are.</param>
    public static NetworkSummary Of(IEnumerable<(DateOnly Day, List<MinuteUse> Uses)> days, DateTime from, TimeSpan step, int bars, string? app = null, string? place = null, string? country = null)
    {
        var line = new (long Down, long Up)[bars];
        var apps = new Dictionary<string, (long Down, long Up)>(StringComparer.OrdinalIgnoreCase);
        var places = new Dictionary<string, (long Down, long Up)>(StringComparer.Ordinal);
        var countries = new Dictionary<string, (long Down, long Up)>(StringComparer.Ordinal);
        var parts = new Dictionary<string, (string Name, string Country)>(StringComparer.Ordinal);   // place as kept, in two
        var most = new Dictionary<string, (long Down, long Up)>(StringComparer.Ordinal);           // place as kept, to its amount
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // key to the last file
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);               // file to key
        var appBars = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
        long down = 0, up = 0;

        foreach (var (day, uses) in days)
        {
            var midnight = day.ToDateTime(TimeOnly.MinValue);
            foreach (var use in uses)
            {
                var at = midnight.AddMinutes(use.Minute) - from;
                if (at < TimeSpan.Zero || at >= step * bars) continue;

                if (!keys.TryGetValue(use.App, out var key)) keys[use.App] = key = AppKey(use.App);
                files[key] = use.App;

                bool appFits   = app is null   || string.Equals(app, key, StringComparison.OrdinalIgnoreCase);
                if (!parts.TryGetValue(use.Place, out var part))
                {
                    var name = PlaceKey.Name(use.Place);
                    parts[use.Place] = part = (name, name == PlaceKey.Local ? PlaceKey.Local : PlaceKey.Country(use.Place));
                }
                bool placeFits   = place is null   || place == part.Name;
                bool countryFits = country is null || country == part.Country;
                if (placeFits && countryFits) Add(apps, key, use);
                if (appFits && countryFits) { Add(places, part.Name, use); Add(most, use.Place, use); }
                if (appFits && placeFits) Add(countries, part.Country, use);
                if (!appFits || !placeFits || !countryFits) continue;

                int index = (int)(at.Ticks / step.Ticks);
                if (!appBars.TryGetValue(key, out var own)) appBars[key] = own = new long[bars];
                own[index] += use.Down + use.Up;
                ref var bar = ref line[index];
                bar.Down += use.Down; bar.Up += use.Up;
                down += use.Down;     up += use.Up;
            }
        }
        var home = most.GroupBy(m => parts[m.Key].Name)
            .ToDictionary(g => g.Key, g => PlaceKey.Country(g.MaxBy(m => m.Value.Down + m.Value.Up).Key), StringComparer.Ordinal);
        return new NetworkSummary
        {
            Down = down, Up = up, Bars = line, AppBars = appBars,
            Apps = Rank(apps, files), Places = Rank(places, null).Select(p => p with { Country = home[p.Name] }).ToList(), Countries = Rank(countries, null),
        };
    }

    /// The same amounts per second over this long, with the bars of another summary, each of which
    /// covers this many seconds.
    public NetworkSummary AsSpeeds(long milliseconds, NetworkSummary line, int barSeconds)
    {
        long Rate(long bytes) => bytes * 1000 / Math.Max(1, milliseconds);
        List<NetworkRank> Rates(IReadOnlyList<NetworkRank> of) => of.Select(r => r with { Down = Rate(r.Down), Up = Rate(r.Up) }).ToList();
        return new NetworkSummary { Down = Rate(Down), Up = Rate(Up), Bars = line.Bars.Select(b => (b.Down / barSeconds, b.Up / barSeconds)).ToList(),
            AppBars = line.AppBars.ToDictionary(a => a.Key, a => a.Value.Select(v => v / barSeconds).ToArray(), StringComparer.OrdinalIgnoreCase), Apps = Rates(Apps), Places = Rates(Places), Countries = Rates(Countries) };
    }

    private static void Add(Dictionary<string, (long Down, long Up)> to, string name, in MinuteUse use)
    {
        var had = to.GetValueOrDefault(name);
        to[name] = (had.Down + use.Down, had.Up + use.Up);
    }

    // "...\Discord\app-1.0.9163\Discord.exe" and "...\WindowsApps\Spotify_1.2.3.0_x64__x\Spotify.exe"
    private static readonly Regex VersionFolder = new(@"\\(?:[A-Za-z]+-)?v?\d+(?:\.\d+)+(?=\\)", RegexOptions.CultureInvariant);
    private static readonly Regex VersionInName = new(@"_\d+(?:\.\d+)+_", RegexOptions.CultureInvariant);

    /// <summary>
    /// One name for an app across its updates: many install each version in a folder of its own,
    /// and a month of one program would otherwise be a list of its versions.
    /// </summary>
    public static string AppKey(string file) => VersionInName.Replace(VersionFolder.Replace(file, ""), "_");

    /// <summary>
    /// Whether two keys are one app. A Store app is everything in its own folder: some are started
    /// by one program and go online through another beside it.
    /// </summary>
    public static bool SameApp(string key, string other) => string.Equals(key, other, StringComparison.OrdinalIgnoreCase)
        || StoreFolder(key) is { Length: > 0 } folder && folder.Equals(StoreFolder(other), StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> StoreFolder(string key)
    {
        const string store = @"\WindowsApps\";
        int at = key.IndexOf(store, StringComparison.OrdinalIgnoreCase);
        int end = at < 0 ? -1 : key.IndexOf('\\', at + store.Length);
        return end < 0 ? default : key.AsSpan(0, end);
    }

    /// "Everywhere else" and a country not known go last whatever their size: they
    /// are not places to compare with the others.
    private static List<NetworkRank> Rank(Dictionary<string, (long Down, long Up)> of, Dictionary<string, string>? files) =>
        of.Select(x => new NetworkRank(x.Key, x.Value.Down, x.Value.Up, files?.GetValueOrDefault(x.Key) ?? ""))
          .OrderBy(x => x.Name.Length == 0).ThenByDescending(x => x.Total).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
}

/// <summary>
/// How a stretch of time is cut into bars, and how high a graph reaches.
/// </summary>
public static class NetworkScale
{
    private static readonly int[] Minutes = { 1, 2, 5, 10, 15, 30, 60, 120, 180, 360, 720, 1440, 7 * 1440 };
    public const int MostBars = 60;

    /// <summary>
    /// The finest bars that fit, each the same round length, filling the stretch exactly.
    /// </summary>
    /// <param name="byHour">Part of it is kept by the hour only, so nothing finer would be true.</param>
    public static (TimeSpan Step, int Bars) Fit(TimeSpan length, bool byHour)
    {
        foreach (var minutes in Minutes)
        {
            var step = TimeSpan.FromMinutes(minutes);
            if (byHour && minutes < 60 || length.Ticks % step.Ticks != 0 || length / step > MostBars) continue;
            return (step, (int)(length / step));
        }
        return (length, 1);
    }

    /// <summary>
    /// The round amount at the top of the scale, whose half is round too.
    /// </summary>
    /// <param name="unit">1024 for amounts; a rate in bits counts in thousands.</param>
    public static double Top(double most, double unit)
    {
        double scale = 1;
        while (most > scale * unit) scale *= unit;
        foreach (var n in new[] { 1, 2, 3, 4, 6, 8, 10, 20, 30, 40, 60, 80, 100, 200, 300, 400, 600, 800 })
            if (n < unit && n * scale >= most) return n * scale;
        return unit * scale;
    }

    /// <summary>
    /// How much is used in each hour of the day: a row for each day when there are few, and for
    /// more, a row for each day of the week with what is usual on it.
    /// </summary>
    /// <returns>Rows of 24, with the date or (for a usual day) any date of that weekday.</returns>
    public static List<(DateOnly Day, long[] Hours)> Hours(IReadOnlyList<(DateOnly Day, List<MinuteUse> Uses)> days, DateOnly from, DateOnly to, DayOfWeek first,
        string? app = null, string? place = null, string? country = null)
    {
        var rows = new Dictionary<DateOnly, long[]>();
        foreach (var (day, uses) in days)
        {
            if (day < from || day > to) continue;
            var row = rows[day] = new long[24];
            // The same choosing as the rest of the page, a day at a time.
            var one = NetworkSummary.Of(new[] { (day, uses) }, day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(1), 24, app, place, country);
            for (int h = 0; h < 24; h++) row[h] = one.Bars[h].Down + one.Bars[h].Up;
        }

        int count = to.DayNumber - from.DayNumber + 1;
        if (count <= 7) return Enumerable.Range(0, count).Select(i => from.AddDays(i)).Select(d => (d, rows.GetValueOrDefault(d) ?? new long[24])).ToList();

        // Days before the first one recorded are not days nothing was used on.
        var since = rows.Count > 0 ? rows.Keys.Min() : to;
        return Enumerable.Range(0, 7).Select(i => (DayOfWeek)(((int)first + i) % 7)).Select(weekday =>
        {
            var usual = new long[24]; int n = 0; var any = to;
            for (var d = since; d <= to; d = d.AddDays(1))
            {
                if (d.DayOfWeek != weekday) continue;
                n++; any = d;
                if (rows.TryGetValue(d, out var row)) for (int h = 0; h < 24; h++) usual[h] += row[h];
            }
            if (n == 0) any = Enumerable.Range(0, 7).Select(b => to.AddDays(-b)).First(d => d.DayOfWeek == weekday);
            else for (int h = 0; h < 24; h++) usual[h] /= n;
            return (any, usual);
        }).ToList();
    }
}

/// <summary>
/// Amounts and speeds as text. The same MB as Windows Explorer and its data usage page: 1,048,576 bytes.
/// </summary>
public static class NetworkText
{
    public static string Amount(long bytes)
    {
        double n = Math.Max(0, bytes);
        if (n < 1024) return n > 0 ? "1 KB" : "0 KB";       // never "0" for something that was sent
        string[] units = { "KB", "MB", "GB", "TB" };
        int u = -1;
        do { n /= 1024; u++; } while (n >= 999.5 && u < units.Length - 1);
        return Short(n) + " " + units[u];
    }

    /// A speed in the unit chosen in settings: bits for internet plans, bytes for downloads.
    public static string Speed(double bytesPerSecond, bool bits)
    {
        double n = Math.Max(0, bytesPerSecond);
        if (bits)
        {
            n = n * 8 / 1000;
            return n >= 999.5 ? Short(n / 1000) + " Mbps" : Short(n) + " Kbps";
        }
        n /= 1024;
        return n >= 999.5 ? Short(n / 1024) + " MB/s" : Short(n) + " KB/s";
    }

    /// A round amount on a scale, without the zeros that say nothing: "80 MB", "1.5 GB".
    public static string Plain(string text)
    {
        int end = text.LastIndexOf(' '); var point = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        return end > 0 && text.IndexOf(point, StringComparison.Ordinal) is > 0 and var at && at < end
            ? text[..end].TrimEnd('0').TrimEnd(point.ToCharArray()) + text[end..] : text;
    }

    /// <summary>
    /// A date the way its language writes it: "18 Dec", but "18. Dez" in German and "12月18日" in Chinese.
    /// No full stop at the end, as a date often ends a sentence.
    /// </summary>
    public static string Day(DateTime at, string format, CultureInfo culture)
    {
        if (culture.TwoLetterISOLanguageName == "en") return at.ToString(format, culture);
        static string Short(string pattern) => pattern.Replace("MMMM", "MMM").Replace("'de' ", "").Replace("'г'.", "").TrimEnd();
        string day = Short(culture.DateTimeFormat.MonthDayPattern);
        if (format.EndsWith(" d", StringComparison.Ordinal)) return at.ToString(format, culture) + (day.StartsWith("d.", StringComparison.Ordinal) ? "." : "");
        return at.ToString(format.Replace("d MMM", day).Replace("MMM yyyy", Short(culture.DateTimeFormat.YearMonthPattern)), culture).TrimEnd('.');
    }

    /// <summary>
    /// Whether every word typed is somewhere in these texts, whatever the capitals and accents:
    /// "espana" finds España.
    /// </summary>
    public static bool Matches(string typed, params string[] texts) =>
        typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(word => texts.Any(text =>
            CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0));

    /// Three figures at most: 1.25, 12.5, 125.
    private static string Short(double n) =>
        n.ToString(n >= 99.95 ? "0" : n >= 9.995 ? "0.0" : "0.00", CultureInfo.CurrentCulture);
}
