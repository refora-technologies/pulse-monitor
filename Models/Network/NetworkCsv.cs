using System.Globalization;
using System.IO;

namespace Pulse.Models.Network;

/// <summary>
/// The record of network use as a table any spreadsheet opens: one line for each time, app and place.
/// </summary>
/// <remarks>
/// A program is given by its name and file, never its folder: folders carry the name of the
/// person whose PC it is, and this file is made to be handed to somebody.
/// </remarks>
public static class NetworkCsv
{
    /// <param name="days">Each day and what was recorded on it, oldest first.</param>
    /// <param name="from">Nothing before this is written, nor from <paramref name="until"/> on.</param>
    /// <param name="byHour">One line an hour rather than a minute, for a stretch whose older days are kept by the hour.</param>
    /// <param name="separator">What this PC's spreadsheets expect between two columns.</param>
    /// <param name="app">An app's name and file.</param>
    /// <param name="place">A place's name.</param>
    /// <param name="country">A country's name, from its code.</param>
    /// <returns>How many lines were written, the headings aside.</returns>
    public static int Write(TextWriter to, IEnumerable<(DateOnly Day, List<MinuteUse> Uses)> days, DateTime from, DateTime until, bool byHour, char separator,
        Func<string, (string Name, string File)> app, Func<string, string> place, Func<string, string> country,
        string? onlyApp = null, string? onlyPlace = null, string? onlyCountry = null)
    {
        Line(byHour ? "Hour" : "Time", "App", "Program", "Place", "Country", "Received (bytes)", "Sent (bytes)");
        int lines = 0;
        foreach (var (day, uses) in days)
        {
            var midnight = day.ToDateTime(TimeOnly.MinValue);
            var rows = uses
                .Where(u => midnight.AddMinutes(u.Minute) >= from && midnight.AddMinutes(u.Minute) < until
                    && (onlyApp is null || string.Equals(onlyApp, NetworkSummary.AppKey(u.App), StringComparison.OrdinalIgnoreCase))
                    && (onlyPlace is null || onlyPlace == PlaceKey.Name(u.Place))
                    && (onlyCountry is null || onlyCountry == (PlaceKey.Name(u.Place) == PlaceKey.Local ? PlaceKey.Local : PlaceKey.Country(u.Place))))
                .GroupBy(u => (Minute: byHour ? u.Minute / 60 * 60 : u.Minute, App: app(u.App), Place: place(PlaceKey.Name(u.Place)), Country: country(PlaceKey.Country(u.Place))))
                .OrderBy(g => g.Key.Minute);
            foreach (var row in rows)
            {
                Line(midnight.AddMinutes(row.Key.Minute).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    row.Key.App.Name, row.Key.App.File, row.Key.Place, row.Key.Country,
                    row.Sum(u => u.Down).ToString(CultureInfo.InvariantCulture), row.Sum(u => u.Up).ToString(CultureInfo.InvariantCulture));
                lines++;
            }
        }
        return lines;

        void Line(params string[] values) => to.Write(string.Join(separator, values.Select(v => Value(v, separator))) + "\r\n");
    }

    /// <summary>
    /// One value, quoted where it has to be.
    /// </summary>
    /// <remarks>
    /// A program chooses its own name and a website its address, and a spreadsheet runs a value
    /// that begins like a formula. An apostrophe in front makes it plain text.
    /// </remarks>
    private static string Value(string value, char separator)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.IndexOfAny(new[] { separator, '"', '\r', '\n' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
