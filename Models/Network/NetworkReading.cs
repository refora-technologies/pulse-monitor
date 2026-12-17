using System.Globalization;
using Newtonsoft.Json;

namespace Pulse.Models.Network;

/// What one app exchanged with one place (<see cref="PlaceKey"/>), in bytes. A place with no name
/// is "everywhere else".
public readonly record struct NetworkUse(string App, string Place, long Down, long Up)
{
    [JsonIgnore] public long Total => Down + Up;
}

/// <summary>
/// The traffic between two readings: who, where, and how much.
/// </summary>
public sealed class NetworkReading
{
    /// How long this covers, for turning amounts into speeds.
    public long Milliseconds { get; init; }
    public List<NetworkUse> Uses { get; init; } = new();

    /// Sent in place of a reading when Windows would not let the traffic be counted, so the page
    /// can say so instead of looking as if nothing used the network.
    public static readonly NetworkReading NotCounted = new();
    [JsonIgnore] public bool IsCounted => Milliseconds > 0;
}

/// <summary>
/// One <see cref="NetworkReading"/> as a line from the sensor host.
/// </summary>
/// <remarks>
/// Names once, then rows of numbers pointing at them, because the same app is usually in many
/// rows. Prefixed like the sensor tree, so a Pulse that does not know the line ignores it.
/// </remarks>
public static class NetworkLine
{
    public const string Prefix = "#pulse-network ";

    /// More rows than this in one reading are folded together, smallest first, so a line stays
    /// small whatever a program does.
    public const int MaxRows = 200;

    private sealed class Wire
    {
        [JsonProperty("ms")] public long Milliseconds { get; set; }
        [JsonProperty("a")]  public List<string> Apps { get; set; } = new();
        [JsonProperty("p")]  public List<string> Places { get; set; } = new();
        [JsonProperty("u")]  public List<long[]> Uses { get; set; } = new();
    }

    private static readonly JsonSerializerSettings Settings = new()
    {
        Formatting = Formatting.None, Culture = CultureInfo.InvariantCulture,
        StringEscapeHandling = StringEscapeHandling.EscapeNonAscii,
    };

    public static string? Write(NetworkReading reading)
    {
        var wire = new Wire { Milliseconds = reading.Milliseconds };
        var apps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var places = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var use in Fold(reading.Uses, MaxRows))
            wire.Uses.Add(new[] { Index(apps, wire.Apps, use.App), Index(places, wire.Places, use.Place), use.Down, use.Up });

        var json = JsonConvert.SerializeObject(wire, Settings);
        return json.IndexOfAny(new[] { '\n', '\r' }) >= 0 ? null : Prefix + json + "\n";
    }

    public static NetworkReading? TryRead(string? line)
    {
        if (line is null || !line.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            if (JsonConvert.DeserializeObject<Wire>(line[Prefix.Length..], Settings) is not { } wire) return null;
            var reading = new NetworkReading { Milliseconds = Math.Max(0, wire.Milliseconds) };
            foreach (var u in wire.Uses)
                if (u is { Length: 4 } && u[0] >= 0 && u[0] < wire.Apps.Count && u[1] >= 0 && u[1] < wire.Places.Count && u[2] >= 0 && u[3] >= 0)
                    reading.Uses.Add(new(wire.Apps[(int)u[0]], wire.Places[(int)u[1]], u[2], u[3]));
            return reading;
        }
        catch (JsonException)
        {
            return null;    // half a line from a host that died while writing it
        }
    }

    /// <summary>
    /// Nothing lost and few rows: past <paramref name="max"/>, the smallest are added together per
    /// app and country, and past <see cref="FoldedCountries"/> countries, per app.
    /// </summary>
    public static List<NetworkUse> Fold(List<NetworkUse> uses, int max)
    {
        if (uses.Count <= max) return uses;
        var sorted = uses.OrderByDescending(u => u.Total).ToList();
        var kept = sorted.Take(max).ToList();
        foreach (var app in sorted.Skip(max).GroupBy(u => u.App, StringComparer.OrdinalIgnoreCase))
        {
            int countries = 0;
            foreach (var country in app.GroupBy(u => PlaceKey.Country(u.Place)).OrderByDescending(g => g.Sum(u => u.Total)))
            {
                var place = PlaceKey.Of("", countries++ < FoldedCountries ? country.Key : "");
                long down = country.Sum(u => u.Down), up = country.Sum(u => u.Up);
                int at = kept.FindIndex(u => u.Place == place && string.Equals(u.App, app.Key, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) kept[at] = kept[at] with { Down = kept[at].Down + down, Up = kept[at].Up + up };
                else kept.Add(new(app.Key, place, down, up));
            }
        }
        return kept;
    }

    /// Countries an app's folded places keep. A program that talks to computers all over the world
    /// would otherwise grow a row for each.
    public const int FoldedCountries = 10;

    private static long Index(Dictionary<string, int> known, List<string> list, string name)
    {
        if (known.TryGetValue(name, out var i)) return i;
        known[name] = list.Count; list.Add(name);
        return list.Count - 1;
    }
}
