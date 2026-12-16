using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using Pulse.Models;
using Binding = System.Windows.Data.Binding;

namespace Pulse.Views;

/// <summary>
/// One text in the language in use, which follows when the language changes.
/// </summary>
/// One object per text for the whole program, so windows opened and closed all day add none.
internal sealed class Translated : INotifyPropertyChanged
{
    private static readonly Dictionary<(string?, string), Translated> All = new();
    private readonly string? _context;
    private readonly string _english;

    private Translated(string? context, string english) => (_context, _english) = (context, english);

    public string Text => _context is null ? Lang.T(_english) : Lang.C(_context, _english);
    public event PropertyChangedEventHandler? PropertyChanged;

    static Translated() => Lang.Changed += () =>
    {
        foreach (var text in All.Values.ToList()) text.PropertyChanged?.Invoke(text, new PropertyChangedEventArgs(nameof(Text)));
    };

    /// Windows are only made on the one interface thread, so nothing here is shared between two.
    public static Binding Bound(string? context, string english)
    {
        if (!All.TryGetValue((context, english), out var text)) All[(context, english)] = text = new Translated(context, english);
        return new Binding(nameof(Text)) { Source = text, Mode = BindingMode.OneWay };
    }

    /// A binding as a markup extension may give it: itself to a style's setter, the extension to a
    /// template being read (it is asked again for each copy), otherwise the bound value.
    public static object Give(BindingBase binding, MarkupExtension extension, IServiceProvider services)
    {
        var target = (services.GetService(typeof(IProvideValueTarget)) as IProvideValueTarget)?.TargetObject;
        if (target is Setter) return binding;
        if (target is not DependencyObject) return extension;
        return binding.ProvideValue(services);
    }
}

/// <summary>
/// A text in a window: <c>Text="{v:T 'Reset order'}"</c>. An apostrophe inside is written \'.
/// </summary>
/// Found in the windows by tests\checks\languages.py, which reads exactly this form.
[MarkupExtensionReturnType(typeof(object))]
public sealed class T : MarkupExtension
{
    private readonly string _english;
    public T(string english) => _english = english;

    /// Which meaning of the English is meant, where it has more than one.
    public string? Context { get; set; }

    public override object ProvideValue(IServiceProvider services) =>
        Translated.Give(Translated.Bound(Context, _english), this, services);
}

/// <summary>
/// A text with one value in it: <c>{v:TF 'Open {0}', Path=Title}</c>.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TF : MarkupExtension
{
    private readonly string _english;
    /// A text that starts with {0} is written '{}{0} ...', so XAML does not take it for markup.
    public TF(string english) => _english = english.StartsWith("{}", StringComparison.Ordinal) ? english[2..] : english;
    public string Path { get; set; } = "";
    public string? Context { get; set; }

    public override object ProvideValue(IServiceProvider services)
    {
        var both = new MultiBinding { Converter = Join.One, ConverterParameter = _english, Mode = BindingMode.OneWay };
        both.Bindings.Add(Translated.Bound(Context, _english));
        both.Bindings.Add(new Binding(Path) { Mode = BindingMode.OneWay });
        return Translated.Give(both, this, services);
    }

    private sealed class Join : IMultiValueConverter
    {
        public static readonly Join One = new();
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            var value = values[1] == DependencyProperty.UnsetValue ? "" : values[1];
            return string.Format(culture, values[0] as string ?? (string)parameter, value);
        }
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

/// <summary>
/// Tells a window which language its text is in, now and whenever that changes.
/// </summary>
/// <remarks>
/// Pulse's own font has the Latin letters. Windows picks the font for the others by this, and
/// without it drew Simplified Chinese partly with a Japanese font, whose characters differ.
/// </remarks>
internal static class TextLanguage
{
    public static void Follow(Window window)
    {
        void Tell() => window.Language = XmlLanguage.GetLanguage(Lang.Current == Lang.English ? "en-US" : Lang.Current);
        Tell();
        Lang.Changed += Tell;
        window.Closed += (_, _) => Lang.Changed -= Tell;
    }
}
