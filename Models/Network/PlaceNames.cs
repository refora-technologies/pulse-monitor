using System.Net;

namespace Pulse.Models.Network;

/// <summary>
/// Names for addresses, from the lookups this PC made itself.
/// </summary>
/// <remarks>
/// Nothing is looked up for this: Windows already asked what "example.com" is before the program
/// connected, and the answer is remembered here. An address no lookup explains, as with a browser
/// that does its own encrypted lookups, is shown as the address.
/// </remarks>
public sealed class PlaceNames
{
    public const int MaxNames = 8192;

    private readonly object _lock = new();
    private readonly Dictionary<NetAddress, (string Site, long Order)> _names = new();
    private long _order;

    public int Count { get { lock (_lock) return _names.Count; } }

    /// <summary>
    /// Takes one answered lookup. <paramref name="results"/> is Windows' own text for it:
    /// "type: 5 www.example.net;93.184.216.34;::ffff:93.184.216.34;".
    /// </summary>
    public void Learn(string? query, string? results)
    {
        if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(results) || IPAddress.TryParse(query, out _)) return;
        var site = Site(query);
        if (site.Length == 0) return;

        foreach (var part in results.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("type:", StringComparison.OrdinalIgnoreCase) || !IPAddress.TryParse(part, out var ip)) continue;
            var address = NetAddress.From(ip);
            if (address.IsOwnPc) continue;      // how blocked sites are answered by some filters

            lock (_lock)
            {
                if (_names.Count >= MaxNames && !_names.ContainsKey(address)) Forget();
                _names[address] = (site, ++_order);
            }
        }
    }

    public string? Find(NetAddress address)
    {
        lock (_lock) return _names.TryGetValue(address, out var n) ? n.Site : null;
    }

    /// Drops the half learned longest ago.
    private void Forget()
    {
        var cut = _names.Values.Select(v => v.Order).Order().ElementAt(_names.Count / 2);
        foreach (var old in _names.Where(n => n.Value.Order <= cut).Select(n => n.Key).ToList()) _names.Remove(old);
    }

    /// <summary>
    /// The site a name belongs to: "r3---sn-4g5e.googlevideo.com" is googlevideo.com.
    /// </summary>
    /// <remarks>
    /// Large services spread one thing over thousands of names, so the full name would fill a list
    /// with noise, and it can say more about what someone looked at than Pulse needs to keep.
    /// </remarks>
    public static string Site(string name)
    {
        name = name.Trim().TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0 || name.Length > 253) return "";
        foreach (var c in name) if (char.IsControl(c) || c is ' ' or ';' or ',') return "";

        var labels = name.Split('.');
        if (labels.Any(l => l.Length == 0)) return "";
        if (labels.Length <= 2) return name;

        // "example.co.uk": a two-letter country with a general word before it is one ending.
        bool twoPart = labels[^1].Length == 2
            && labels[^2] is "co" or "com" or "net" or "org" or "gov" or "edu" or "ac" or "go" or "or" or "ne";
        return string.Join('.', labels[^(twoPart ? 3 : 2)..]);
    }
}
