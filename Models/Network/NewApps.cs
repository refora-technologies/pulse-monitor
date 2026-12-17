namespace Pulse.Models.Network;

/// <summary>
/// Which apps have used the internet before, as far as the record goes back, and which have not.
/// </summary>
/// <remarks>
/// There is no list beside the history: an app is known while it is in what is kept. So clearing
/// the history forgets the apps with it, and nothing remembers a name for longer than was chosen.
/// </remarks>
public sealed class NewApps
{
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    /// Days with something recorded, when the apps were last read.
    public int Days { get; private set; }

    /// Takes the apps of the record as known, in place of what was known before.
    public void Learn(IEnumerable<List<MinuteUse>> days)
    {
        _known.Clear();
        Days = 0;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uses in days)
        {
            Days++;
            foreach (var use in uses)
                if (IsInternet(use.Place) && keys.Add(use.App)) _known.Add(NetworkSummary.AppKey(use.App));
        }
    }

    /// <summary>
    /// The files of the apps in this reading that were not known, each given once.
    /// </summary>
    /// <remarks>
    /// Windows' services are left out: which of them talks when is Windows' business, and several
    /// do so for the first time after every update.
    /// </remarks>
    public List<string> In(NetworkReading reading)
    {
        var found = new List<string>();
        foreach (var use in reading.Uses)
        {
            if (use.Total <= 0 || !IsInternet(use.Place) || !use.App.Contains('\\') || use.App.Contains('|')) continue;
            if (_known.Add(NetworkSummary.AppKey(use.App))) found.Add(use.App);
        }
        return found;
    }

    private static bool IsInternet(string place) => PlaceKey.Name(place) != PlaceKey.Local;
}
