namespace Pulse.Models.Network;

/// <summary>
/// A place as it is counted and kept: its name, then the country it was in, where that is known.
/// </summary>
/// <remarks>
/// One text, "example.com", a tab and "US", because one site is often in several countries and
/// each is its own amount. Neither a site's name nor an address can hold a tab, and a record
/// made before countries were known reads as the same places without one.
/// </remarks>
public static class PlaceKey
{
    /// The whole home network is one place: which computer at home is nobody's question here.
    public const string Local = "local";

    /// From Windows' own record (<see cref="PastUse"/>), which knows how much and not where, nor
    /// whether it stayed at home. So it counts towards no data limit.
    public const string Past = "past";

    public static string Of(string name, string country) => country.Length == 0 ? name : name + '\t' + country;

    public static string Name(string key) => key.IndexOf('\t') is var tab and >= 0 ? key[..tab] : key;

    /// Two letters, or empty when it is not known.
    public static string Country(string key) => key.IndexOf('\t') is var tab and >= 0 ? key[(tab + 1)..] : "";
}
