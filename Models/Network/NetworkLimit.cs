using System.Globalization;
using System.IO;
using Newtonsoft.Json;

namespace Pulse.Models.Network;

public enum LimitEvery { Day, Week, Month }

/// <summary>
/// A most that this PC, or one app on it, should use in a day, a week or a month. The home
/// network never counts: it uses nothing of an internet plan.
/// </summary>
public sealed class NetworkLimit
{
    public const int WarnPercent = 80;

    /// The app's key (<see cref="NetworkSummary.AppKey"/>), or empty for everything together.
    public string App { get; set; } = "";

    /// The file the app was last seen as, for its name and icon.
    public string File { get; set; } = "";

    /// What it was called where it was chosen. An app that has not been online yet goes by its name
    /// in the Start menu, which may not be the one in its file.
    public string Name { get; set; } = "";

    public long Bytes { get; set; }
    public LimitEvery Every { get; set; } = LimitEvery.Month;

    /// The day of the month it starts again. In a shorter month, the month's last day.
    public int StartDay { get; set; } = 1;

    /// Tell when 80 % is used and when all of it is.
    public bool Tell { get; set; } = true;

    /// Keep the app off the internet from when it is reached until it starts again.
    public bool Pause { get; set; }

    /// Used before Pulse was counting, in the stretch that began on <see cref="AlreadyFrom"/> only.
    public long Already { get; set; }
    public DateOnly AlreadyFrom { get; set; }

    /// What was last told: how many percent, and in which stretch. Each is told once.
    public int ToldPercent { get; set; }
    public DateOnly ToldFrom { get; set; }

    /// The stretch in which the app was let to continue after being paused.
    public DateOnly LetFrom { get; set; }

    [JsonIgnore] public bool IsEverything => App.Length == 0;

    /// The stretch a day is in: its first day, and the first day of the next.
    public (DateOnly From, DateOnly Next) Stretch(DateOnly today, DayOfWeek firstDayOfWeek)
    {
        switch (Every)
        {
            case LimitEvery.Day: return (today, today.AddDays(1));
            case LimitEvery.Week:
                var monday = today.AddDays(-(((int)today.DayOfWeek - (int)firstDayOfWeek + 7) % 7));
                return (monday, monday.AddDays(7));
            default:
                var from = Start(today.Year, today.Month);
                if (from > today) { var before = today.AddMonths(-1); from = Start(before.Year, before.Month); }
                var after = new DateOnly(from.Year, from.Month, 1).AddMonths(1);
                return (from, Start(after.Year, after.Month));
        }
        DateOnly Start(int year, int month) => new(year, month, Math.Clamp(StartDay, 1, DateTime.DaysInMonth(year, month)));
    }

    public long AlreadyIn(DateOnly from) => AlreadyFrom == from ? Math.Max(0, Already) : 0;

    public bool IsReached(long used) => Bytes > 0 && used >= Bytes;
    public bool IsClose(long used) => Bytes > 0 && used >= Bytes / 100.0 * WarnPercent;

    /// Whether the app should be off the internet now.
    public bool ShouldPause(long used, DateOnly from) => Pause && !IsEverything && IsReached(used) && LetFrom != from;

    /// <summary>What there is to tell now that this much is used: 80, 100, or nothing (0).</summary>
    /// <remarks>Remembers it, so it is told once in a stretch. Going straight past both tells only the last.</remarks>
    public int NewsAt(long used, DateOnly from)
    {
        int percent = IsReached(used) ? 100 : IsClose(used) ? WarnPercent : 0;
        if (percent == 0 || ToldFrom == from && ToldPercent >= percent) return 0;
        ToldFrom = from; ToldPercent = percent;
        return Tell ? percent : 0;
    }

    /// <summary>
    /// What it comes to by the end at the same pace, or null while it is too early to say:
    /// one busy first hour is not a month.
    /// </summary>
    public static long? Forecast(long used, DateTime from, DateTime next, DateTime now)
    {
        double part = (now - from) / (next - from);
        return part is < 0.1 or > 1 ? null : (long)(used / part);
    }

    /// Whether this app's traffic with this place counts: the app's own, and never the home network.
    public bool Counts(string appKey, string place) =>
        (IsEverything || NetworkSummary.SameApp(App, appKey)) && PlaceKey.Name(place) is not (PlaceKey.Local or PlaceKey.Past);

    // ── The file ───────────────────────────────────────────────────────────

    /// <summary>Beside the history, as it names apps too, and goes when that folder does.</summary>
    /// <returns>Empty when there is none, or it cannot be read.</returns>
    public static List<NetworkLimit> Load(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path)) return new();
            var list = JsonConvert.DeserializeObject<List<NetworkLimit?>>(System.IO.File.ReadAllText(path), Settings) ?? new();
            return list.OfType<NetworkLimit>().Where(l => l.App is not null && l.File is not null && l.Bytes > 0 && Enum.IsDefined(l.Every)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    /// Written beside it and swapped in, so a power cut leaves the old file or the new one.
    public static void Save(string path, IEnumerable<NetworkLimit> limits)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path + ".new", JsonConvert.SerializeObject(limits, Formatting.Indented, Settings));
        System.IO.File.Move(path + ".new", path, overwrite: true);
    }

    private static readonly JsonSerializerSettings Settings = new() { Culture = CultureInfo.InvariantCulture };
}
