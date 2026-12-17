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

                ref var bar = ref line[(int)(at.Ticks / step.Ticks)];
                bar.Down += use.Down; bar.Up += use.Up;
                down += use.Down;     up += use.Up;
            }
        }
        var home = most.GroupBy(m => parts[m.Key].Name)
            .ToDictionary(g => g.Key, g => PlaceKey.Country(g.MaxBy(m => m.Value.Down + m.Value.Up).Key), StringComparer.Ordinal);
        return new NetworkSummary
        {
            Down = down, Up = up, Bars = line,
            Apps = Rank(apps, files), Places = Rank(places, null).Select(p => p with { Country = home[p.Name] }).ToList(), Countries = Rank(countries, null),
        };
    }

    /// The same amounts per second over this long, with bars that are speeds already.
    public NetworkSummary AsSpeeds(long milliseconds, IReadOnlyList<(long Down, long Up)> bars)
    {
        long Rate(long bytes) => bytes * 1000 / Math.Max(1, milliseconds);
        List<NetworkRank> Rates(IReadOnlyList<NetworkRank> of) => of.Select(r => r with { Down = Rate(r.Down), Up = Rate(r.Up) }).ToList();
        return new NetworkSummary { Down = Rate(Down), Up = Rate(Up), Bars = bars, Apps = Rates(Apps), Places = Rates(Places), Countries = Rates(Countries) };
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

    /// "Everywhere else" and a country not known go last whatever their size: they
    /// are not places to compare with the others.
    private static List<NetworkRank> Rank(Dictionary<string, (long Down, long Up)> of, Dictionary<string, string>? files) =>
        of.Select(x => new NetworkRank(x.Key, x.Value.Down, x.Value.Up, files?.GetValueOrDefault(x.Key) ?? ""))
          .OrderBy(x => x.Name.Length == 0).ThenByDescending(x => x.Total).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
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

    /// Three figures at most: 1.25, 12.5, 125.
    private static string Short(double n) =>
        n.ToString(n >= 99.95 ? "0" : n >= 9.995 ? "0.0" : "0.00", CultureInfo.CurrentCulture);
}
