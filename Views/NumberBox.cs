using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using FlowDirection = System.Windows.FlowDirection;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;

namespace Pulse.Views;

/// <summary>
/// A box that takes a number and nothing else, with an example in it while it is empty.
/// </summary>
/// <remarks>
/// Letters are refused as they are typed, and what is pasted is taken only if there is a number in
/// it: "20 GB" gives 20. A program that sets the text itself, as a screen reader may, is not
/// stopped here, so whoever reads the number still checks it.
/// </remarks>
public sealed class NumberBox : System.Windows.Controls.TextBox
{
    /// Whole numbers from 1 up to <see cref="Most"/> only, such as a day of the month.
    public bool Whole { get; set; }
    public int Most { get; set; } = 9_999_999;

    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(
        nameof(Hint), typeof(string), typeof(NumberBox), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    /// An example of what goes here.
    public string Hint
    {
        get => (string)GetValue(HintProperty);
        set => SetValue(HintProperty, value);
    }

    private static readonly Brush HintBrush = NetworkGraph.Solid(0xFF, 0x5C, 0x5C, 0x68);
    private static readonly Regex Amount = new(@"^\d{0,7}(?:[.,]\d{0,2})?$", RegexOptions.CultureInvariant);
    private static readonly Regex AmountInside = new(@"\d{1,7}(?:[.,]\d{1,2})?", RegexOptions.CultureInvariant);

    public NumberBox()
    {
        InputMethod.SetIsInputMethodEnabled(this, false);       // digits are the same in every language
        System.Windows.DataObject.AddPastingHandler(this, OnPaste);
        TextChanged += (_, _) => InvalidateVisual();
        Loaded += (_, _) => AutomationProperties.SetHelpText(this, Hint);
    }

    /// Whether the box may hold this, finished or on the way there.
    internal static bool Fits(string text, bool whole, int most) =>
        whole ? text.Length == 0 || text.All(char.IsAsciiDigit) && text[0] != '0' && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= most
              : Amount.IsMatch(text);

    /// The number in a pasted text, or null.
    internal static string? Inside(string pasted, bool whole, int most)
    {
        var found = AmountInside.Match(pasted).Value;
        return found.Length > 0 && Fits(found, whole, most) ? found : null;
    }

    private string With(string typed) => Text.Remove(SelectionStart, SelectionLength).Insert(SelectionStart, typed);

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        // Enter and Escape come through here as control characters and are not for the box.
        if (e.Text.Length > 0 && !char.IsControl(e.Text[0]) && !Fits(With(e.Text), Whole, Most)) e.Handled = true;
        base.OnPreviewTextInput(e);
    }

    /// A space does not come as typed text in a text box.
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space) e.Handled = true;
        base.OnPreviewKeyDown(e);
    }

    private void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        var pasted = e.SourceDataObject.GetData(System.Windows.DataFormats.UnicodeText) as string ?? "";
        e.CancelCommand();
        if (Inside(pasted, Whole, Most) is not { } number || !Fits(With(number), Whole, Most)) return;
        int at = SelectionStart;
        Text = With(number);
        CaretIndex = at + number.Length;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (Text.Length > 0 || Hint.Length == 0) return;
        var hint = new FormattedText(Hint, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily, FontStyle, FontWeight, FontStretch),
            FontSize, HintBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(hint, new Point(Padding.Left + 2, (ActualHeight - hint.Height) / 2));
    }
}
