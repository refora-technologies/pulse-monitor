using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Pulse.Models.Network;

/// An app on this PC: what the Start menu calls it, and the program it starts.
public sealed record InstalledApp(string Name, string File);

/// One entry of the Start menu. A Store app has a folder and an id, any other has a target.
public readonly record struct StartMenuEntry(string Name, string Target, string Arguments, string Folder, string Id);

/// <summary>
/// Which entries of the Start menu are apps, for choosing one.
/// </summary>
public static class StartMenu
{
    /// <summary>
    /// Programs of their own, each once and by name. Not uninstallers, documents and websites, not
    /// what comes with Windows, and not a website a browser shows as an app, whose traffic is the
    /// browser's.
    /// </summary>
    public static List<InstalledApp> Apps(IEnumerable<StartMenuEntry> entries, string windowsFolder)
    {
        var apps = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        // One program often has several entries. The plain one, without arguments, has the app's own
        // name; the others open a part of it.
        foreach (var entry in entries.OrderBy(e => e.Arguments.Length > 0))
        {
            var file = entry.Target.Length > 0 ? entry.Target : entry.Folder.Length > 0 ? ProgramIn(entry.Folder, entry.Id) : null;
            if (file is null || !file.Contains('\\') || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (file.StartsWith(windowsFolder + "\\", StringComparison.OrdinalIgnoreCase) || NotTheApp.IsMatch(file)) continue;
            apps.TryAdd(NetworkSummary.AppKey(file), new InstalledApp(entry.Name, file));
        }
        return apps.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static readonly Regex NotTheApp = new(@"\\(unins|uninst)[^\\]*(\\[^\\]*)?\.exe$|_proxy\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// The program of a Store app by its folder alone, when its id is not known: the first it has.
    public static string? ProgramIn(string folder) => ProgramIn(folder, "");

    /// The program a Store app starts, from the description in its folder. One that is only a website has none.
    private static string? ProgramIn(string folder, string id)
    {
        try
        {
            var app = XDocument.Load(Path.Combine(folder, "AppxManifest.xml")).Descendants().Where(e => e.Name.LocalName == "Application")
                .FirstOrDefault(e => id.Length == 0 ? e.Attribute("Executable") is not null : id.EndsWith("!" + (string?)e.Attribute("Id"), StringComparison.OrdinalIgnoreCase));
            return (string?)app?.Attribute("Executable") is { Length: > 0 } program ? Path.GetFullPath(Path.Combine(folder, program)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return null;
        }
    }
}
