using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Pulse.Models;

/// <summary>
/// Pulse's text in the language the user chose.
/// </summary>
/// <remarks>
/// Part of the shared core (Core/Pulse.Core.csproj). The English text is in the code, where it is
/// used, and is what a translation is looked up by: <c>Lang.T("Reset order")</c>. A text a
/// language does not have is shown in English, so a translation may be unfinished, or older than
/// Pulse, and nothing breaks or goes blank.
///
/// A language is one gettext file, Languages\&lt;code&gt;.po, the format translators' own programs
/// open, built into Pulse. Languages\pulse.pot is the list of everything there is to translate;
/// tests\checks\languages.py writes it from the code and checks every language against it. See
/// docs\TRANSLATING.md.
///
/// Only text people read in Pulse is translated. The log and the diagnostics file stay in
/// English, so whoever receives one can read it.
/// </remarks>
public static class Lang
{
    /// The setting's value for "whatever Windows uses".
    public const string Automatic = "";
    public const string English   = "en";

    /// A language Pulse can be shown in, under its own name for itself.
    public sealed record Choice(string Code, string Name);

    private sealed record Language(Choice Choice, Dictionary<string, string> Texts);

    private static readonly Dictionary<string, string> None = new();
    private static List<Language> _languages = new();
    private static Dictionary<string, string> _texts = None;

    /// The language in use now, "en" for English.
    public static string Current { get; private set; } = English;

    /// Raised after the language changed, on the thread that changed it.
    public static event Action? Changed;

    /// English first, then every language Pulse has, by name.
    public static IReadOnlyList<Choice> Choices =>
        _languages.Select(l => l.Choice).OrderBy(c => c.Name, StringComparer.Ordinal).Prepend(new Choice(English, "English")).ToList();

    // ── looking a text up ────────────────────────────────────────────────────────

    public static string T(string english) => Find(null, english);

    /// With values: <c>T("Not in {0}", name)</c>. A translation may put them in another order.
    public static string T(string english, params object?[] values) => Fill(Find(null, english), english, values);

    /// For English words that need different translations in different places. The context says
    /// which one is meant, and is shown to the translator.
    public static string C(string context, string english) => Find(context, english);

    public static string C(string context, string english, params object?[] values) =>
        Fill(Find(context, english), english, values);

    /// Marks a text that is kept in English and looked up where it is shown, so that
    /// languages.py finds it. Returns it unchanged.
    public static string N(string english) => english;

    public static string N(string context, string english) => english;

    /// "A", "A and B", "A, B and C".
    public static string List(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => T("{0} and {1}", string.Join(C("between the things in a list", ", "), items.Take(items.Count - 1)), items[^1]),
    };

    private static string Key(string? context, string english) => context is null ? english : context + '\u0004' + english;

    private static string Find(string? context, string english) =>
        _texts.TryGetValue(Key(context, english), out var text) ? text : english;

    private static string Fill(string text, string english, object?[] values)
    {
        try { return string.Format(CultureInfo.CurrentCulture, text, values); }
        catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, english, values); }
    }

    // ── choosing a language ──────────────────────────────────────────────────────

    /// <summary>
    /// Reads the languages: the ones built in, then any .po file in <paramref name="folder"/>,
    /// which wins over a built-in one of the same code. The folder is how a translator sees
    /// their work in Pulse without building it.
    /// </summary>
    public static void Load(string? folder = null)
    {
        var found = new Dictionary<string, Language>(StringComparer.OrdinalIgnoreCase);
        var assembly = typeof(Lang).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            Add(name[ResourcePrefix.Length..^3], reader.ReadToEnd());
        }

        try
        {
            if (folder != null && Directory.Exists(folder))
                foreach (var file in Directory.EnumerateFiles(folder, "*.po"))
                    if (new FileInfo(file).Length <= LargestFile)
                        Add(Path.GetFileNameWithoutExtension(file), File.ReadAllText(file, Encoding.UTF8));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }  // the built-in languages are still there

        _languages = found.Values.ToList();

        void Add(string code, string po)
        {
            if (!CodeLooksRight.IsMatch(code) || code.Equals(English, StringComparison.OrdinalIgnoreCase)) return;
            var (texts, header) = ReadPo(po);
            if (texts.Count == 0) return;
            found[code] = new Language(new Choice(code, NameOf(code, header)), texts);
        }
    }

    private const string ResourcePrefix = "Pulse.Languages.";
    private const long LargestFile = 2_000_000;
    private static readonly Regex CodeLooksRight = new("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$", RegexOptions.CultureInvariant);

    /// <param name="setting">A language's code, or Automatic.</param>
    /// <param name="system">What the system is set to, such as "zh-CN".</param>
    public static void Use(string? setting, string system)
    {
        var language = string.IsNullOrEmpty(setting)
            ? _languages.FirstOrDefault(l => SameLanguage(l.Choice.Code, system))
            : _languages.FirstOrDefault(l => l.Choice.Code.Equals(setting, StringComparison.OrdinalIgnoreCase));
        var code = language?.Choice.Code ?? English;
        bool changed = code != Current || !ReferenceEquals(_texts, language?.Texts ?? None);
        _texts  = language?.Texts ?? None;
        Current = code;
        if (changed) Changed?.Invoke();
    }

    /// <summary>
    /// Whether a translation suits a system language: the same, or the same but for the country,
    /// so a German translation serves Austria. Simplified and Traditional Chinese are told apart,
    /// because .NET keeps the script between the language and the country.
    /// </summary>
    internal static bool SameLanguage(string code, string system)
    {
        try
        {
            CultureInfo a = CultureInfo.GetCultureInfo(code), b = CultureInfo.GetCultureInfo(system);
            if (a.Name == b.Name) return true;
            if (a.Name == b.Parent.Name || b.Name == a.Parent.Name) return true;
            return a.Parent.Name.Length > 0 && a.Parent.Name == b.Parent.Name;
        }
        catch (CultureNotFoundException) { return false; }
    }

    private static string NameOf(string code, IReadOnlyDictionary<string, string> header)
    {
        if (header.TryGetValue("X-Language-Name", out var name) && name.Length is > 0 and <= 40) return name;
        try { return CultureInfo.GetCultureInfo(code).NativeName; }
        catch (CultureNotFoundException) { return code; }
    }

    // ── the file format ──────────────────────────────────────────────────────────

    /// <summary>
    /// The finished texts in a gettext file, and its header. A text is left out, and so shown in
    /// English, when it is empty, marked fuzzy (a guess to be checked), or does not hold the same
    /// {0} places as the English: a value that cannot be shown would be a fault, not a wording.
    /// </summary>
    internal static (Dictionary<string, string> Texts, Dictionary<string, string> Header) ReadPo(string po)
    {
        var texts  = new Dictionary<string, string>(StringComparer.Ordinal);
        var header = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? context = null, id = null, text = null;
        bool fuzzy = false, nextFuzzy = false;
        char into = ' ';

        void Finish()
        {
            if (id is { Length: 0 } && text != null)
                foreach (var line in text.Split('\n'))
                    if (line.IndexOf(':') is > 0 and var colon) header[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            if (id is { Length: > 0 } && text is { Length: > 0 } && !fuzzy && SamePlaces(id, text))
                texts[Key(context, id)] = text;
            context = id = text = null;
            into = ' ';
        }

        foreach (var raw in po.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.StartsWith("#,", StringComparison.Ordinal)) { nextFuzzy |= line.Contains("fuzzy", StringComparison.Ordinal); continue; }
            if (line.Length == 0 || line[0] == '#') continue;

            if (line.StartsWith("msgctxt", StringComparison.Ordinal))
            {
                Finish();
                (fuzzy, nextFuzzy) = (nextFuzzy, false);
                context = Quoted(line); into = 'c';
            }
            else if (line.StartsWith("msgid", StringComparison.Ordinal))
            {
                if (into != 'c') { Finish(); (fuzzy, nextFuzzy) = (nextFuzzy, false); }
                id = Quoted(line); into = 'i';
            }
            else if (line.StartsWith("msgstr", StringComparison.Ordinal)) { text = Quoted(line); into = 's'; }
            else if (line[0] == '"')
            {
                if (into == 'c') context += Quoted(line);
                else if (into == 'i') id += Quoted(line);
                else if (into == 's') text += Quoted(line);
            }
        }
        Finish();
        return (texts, header);
    }

    /// What is between a line's first and last quotation mark, with \n, \t, \" and \\ read.
    private static string Quoted(string line)
    {
        int from = line.IndexOf('"'), to = line.LastIndexOf('"');
        if (from < 0 || to <= from) return "";
        var result = new StringBuilder(to - from);
        for (int i = from + 1; i < to; i++)
        {
            if (line[i] != '\\' || i + 1 >= to) { result.Append(line[i]); continue; }
            result.Append(line[++i] switch { 'n' => '\n', 't' => '\t', var other => other });
        }
        return result.ToString();
    }

    private static readonly Regex Place = new(@"\{\d+(:[^{}]*)?\}", RegexOptions.CultureInvariant);

    internal static bool SamePlaces(string english, string text) =>
        Place.Matches(english).Select(m => m.Value).ToHashSet().SetEquals(Place.Matches(text).Select(m => m.Value))
        && (Place.Matches(english).Count == 0 || Fits(text, Place.Matches(english).Count));

    private static bool Fits(string text, int places)
    {
        try { _ = string.Format(CultureInfo.InvariantCulture, text, new object[Math.Max(places, 10)]); return true; }
        catch (FormatException) { return false; }
    }
}
