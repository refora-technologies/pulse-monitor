using System.Globalization;
using System.IO;

namespace Pulse.Models.Network;

/// <summary>
/// Which hours to ask Windows about, and how the programs in its answers are called here.
/// </summary>
/// <remarks>
/// Windows keeps a record of its own: how much each program sent and received, by the hour, for up
/// to two months. It fills the hours Pulse was not there to count, before it was installed and
/// while it was closed. It does not know where the data went, nor what stayed at home.
/// </remarks>
public static class PastUse
{
    /// As far back as Windows answers.
    public const int MostDays = 60;

    /// <summary>The whole hours with nothing recorded, oldest first.</summary>
    /// <param name="recorded">The hours of a day there is a record of, 0 to 23.</param>
    public static List<DateTime> Missing(DateTime from, DateTime to, Func<DateOnly, IReadOnlySet<int>> recorded)
    {
        var hours = new List<DateTime>();
        var hour = from.Date.AddHours(from.Hour);
        if (hour < from) hour = hour.AddHours(1);
        IReadOnlySet<int> had = new HashSet<int>(); var day = DateOnly.MinValue;
        for (; hour.AddHours(1) <= to; hour = hour.AddHours(1))
        {
            var d = DateOnly.FromDateTime(hour);
            if (d != day) { day = d; had = recorded(d); }
            if (!had.Contains(hour.Hour)) hours.Add(hour);
        }
        return hours;
    }

    /// <summary>
    /// A program as Windows' record has it, as Pulse writes it: "\device\harddiskvolume3\a\b.exe"
    /// with its drive, and a Store app by the program in its folder.
    /// </summary>
    /// <param name="known">Programs already recorded, so one is not listed twice under two spellings.</param>
    /// <param name="drives">"\device\harddiskvolume3" to "C:".</param>
    /// <param name="storeProgram">The program of a Store app's family name, or null when it is gone.</param>
    public static string AppOf(string id, IReadOnlyCollection<string> known, IReadOnlyDictionary<string, string> drives, Func<string, string?> storeProgram)
    {
        if (id.Length == 0) return "";
        if (id.Equals("System", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"System\", StringComparison.OrdinalIgnoreCase)) return "System";
        string file;
        if (id.StartsWith('\\'))
        {
            var drive = drives.Keys.FirstOrDefault(d => id.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase));
            file = drive is null ? id : drives[drive] + id[drive.Length..];
        }
        else if (storeProgram(id) is { } program) file = program;
        else return id.IndexOf('_') is var tail and > 0 ? id[..tail] : id;

        var key = NetworkSummary.AppKey(file);
        return known.FirstOrDefault(k => string.Equals(k, file, StringComparison.OrdinalIgnoreCase)) ?? known.FirstOrDefault(k => NetworkSummary.SameApp(NetworkSummary.AppKey(k), key)) ?? file;
    }

    // ── How far it has got ─────────────────────────────────────────────────

    /// Never before From: the history was cleared then, or the counting switched on again. Nothing
    /// before To is asked about a second time.
    public readonly record struct Mark(DateTime From, DateTime To);

    public static Mark Load(string path)
    {
        try
        {
            var parts = File.ReadAllText(path).Split(' ');
            if (parts.Length == 2 && DateTime.TryParseExact(parts[0], "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                && DateTime.TryParseExact(parts[1], "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)) return new(from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }    // none yet
        return default;
    }

    public static void Save(string path, Mark mark)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, mark.From.ToString("s", CultureInfo.InvariantCulture) + " " + mark.To.ToString("s", CultureInfo.InvariantCulture));
    }
}
