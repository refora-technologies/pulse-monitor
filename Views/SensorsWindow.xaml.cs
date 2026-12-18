using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Pulse.Models;
using Pulse.ViewModels;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Pulse.Views;

/// <summary>
/// Everything this PC reports, like HWMonitor, in a window of its own, opened from the control
/// panel's Sensors button. One at a time: the button brings an open one forward.
/// </summary>
/// <remarks>
/// Its own window rather than a page of the panel, so it can stay open on a second screen while
/// the panel is closed. It asks the sensor host for every sensor only while it is on screen:
/// closing it stops that, and so does minimizing it.
/// </remarks>
public partial class SensorsWindow : Window
{
    private static SensorsWindow? _open;
    private readonly SensorsViewModel _vm;

    public static void ShowFor(SensorsViewModel vm)
    {
        if (_open is { } window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            return;
        }
        _open = new SensorsWindow(vm);
        _open.Show();
    }

    private SensorsWindow(SensorsViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        TextLanguage.Follow(this);
        DataContext = vm;
        App.ApplyIcon(this);
        vm.Open();

        // Off the screen, the host stops sending every sensor; back on it, it starts again.
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) _vm.Pause(); else _vm.Resume(); };
        Closed += (_, _) => { _vm.Close(); _open = null; };

        // The clip that rounds the corners follows the window's size.
        WindowBorder.SizeChanged += (_, _) =>
            ShellGrid.Clip = new RectangleGeometry(new Rect(0, 0, WindowBorder.ActualWidth - 2, WindowBorder.ActualHeight - 2), 9, 9);
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Overview_Click(object sender, RoutedEventArgs e)
    {
        _vm.Select(null);
        OverviewScroll.ScrollToTop();
    }

    /// A part in the sidebar or its card on the overview.
    private void Part_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SensorPart part) return;
        _vm.Select(part);
        PartScroll.ScrollToTop();
    }

    // ── What used the connection (the Network page) ────────────────────────

    private void NetworkPeriod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { CommandParameter: string period })
            _vm.NetworkUse.Period = Enum.Parse<NetworkPeriod>(period);
    }

    private void NetworkRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is NetworkRow row) _vm.NetworkUse.Choose(row);
    }

    private void NetworkMore_Click(object sender, RoutedEventArgs e) =>
        _vm.NetworkUse.ShowMore(apps: sender is System.Windows.Controls.Button { CommandParameter: "Apps" });

    private void NetworkCountries_Click(object sender, RoutedEventArgs e) =>
        _vm.NetworkUse.ShowCountries(sender is System.Windows.Controls.Button { CommandParameter: "Countries" });

    private void NetworkAll_Click(object sender, RoutedEventArgs e) => _vm.NetworkUse.ChooseAll();

    private void NetworkClear_Click(object sender, RoutedEventArgs e) => _vm.NetworkUse.Clear();

    private void NetworkKeep_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { CommandParameter: string days })
            _vm.NetworkUse.KeepFor(int.Parse(days, System.Globalization.CultureInfo.InvariantCulture));
    }

    private async void NetworkSave_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"Pulse network use {DateTime.Now:yyyy-MM-dd}.csv",
            DefaultExt = ".csv",
            Filter = "CSV|*.csv",
        };
        if (dialog.ShowDialog(this) == true) await _vm.NetworkUse.Save(dialog.FileName);
    }

    private void NetworkView_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { CommandParameter: string view })
            _vm.NetworkUse.Draw(Enum.Parse<NetworkView>(view));
    }

    /// Escape empties the box first; with nothing in it, it does what it does in the rest of the window.
    private void NetworkSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _vm.NetworkUse.Search.Length == 0) return;
        _vm.NetworkUse.Search = "";
        e.Handled = true;
    }

    private void NetworkSearchClear_Click(object sender, RoutedEventArgs e) => _vm.NetworkUse.Search = "";

    // ── Data limits ────────────────────────────────────────────────────────

    private NetworkLimitsViewModel Limits => _vm.NetworkUse.Limits;
    private static LimitRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as LimitRow;
    private static string? Asked(object sender) => (sender as System.Windows.Controls.Button)?.CommandParameter as string;

    private System.Windows.Controls.Panel? _limitForm;
    private void LimitForm_Loaded(object sender, RoutedEventArgs e) => _limitForm = sender as System.Windows.Controls.Panel;

    /// Into view, with the caret where typing starts, once the form has taken its shape.
    private void ShowLimitForm() => Dispatcher.BeginInvoke(() =>
    {
        if (_limitForm is not { IsVisible: true } form) return;
        form.BringIntoView();
        var boxes = TextBoxesIn(form).Where(b => b.IsVisible).ToList();
        if ((boxes.FirstOrDefault(b => Equals(b.Tag, "find")) ?? boxes.FirstOrDefault(b => Equals(b.Tag, "amount"))) is not { } box) return;
        box.Focus();
        box.SelectAll();
    }, System.Windows.Threading.DispatcherPriority.Input);

    private static IEnumerable<System.Windows.Controls.TextBox> TextBoxesIn(DependencyObject parent)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is System.Windows.Controls.TextBox box) yield return box;
            else foreach (var inner in TextBoxesIn(child)) yield return inner;
        }
    }

    private void LimitForm_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Limits.Cancel(); e.Handled = true; }
        // Enter on a button or a switch is that button's.
        else if (e.Key == Key.Enter && e.OriginalSource is System.Windows.Controls.TextBox)
        {
            if (Limits.ShowsForm) Limits.Done();
            else if (Limits.Choices.FirstOrDefault() is { } first) { Limits.Choose(first); ShowLimitForm(); }
            e.Handled = true;
        }
    }

    private void LimitNew_Click(object sender, RoutedEventArgs e) { Limits.New(forApp: Asked(sender) == "App"); ShowLimitForm(); }
    private void LimitThisApp_Click(object sender, RoutedEventArgs e) { _vm.NetworkUse.LimitApp(); ShowLimitForm(); }
    private void LimitAnother_Click(object sender, RoutedEventArgs e) { Limits.ChooseAnother(); ShowLimitForm(); }

    private void LimitApp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AppChoice app) return;
        Limits.Choose(app);
        ShowLimitForm();
    }

    private void LimitFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Lang.T("Choose a program file"), Filter = Lang.T("Programs") + "|*.exe;*.lnk", CheckFileExists = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        };
        if (dialog.ShowDialog(this) != true || !dialog.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
        Limits.ChooseFile(dialog.FileName);
        ShowLimitForm();
    }

    private void LimitEdit_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } row) { Limits.Edit(row); ShowLimitForm(); } }
    private void LimitLet_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } row) Limits.Let(row); }
    private void LimitLine_Click(object sender, RoutedEventArgs e) => Limits.ToggleLine();
    private void LimitDone_Click(object sender, RoutedEventArgs e) => Limits.Done();
    private void LimitCancel_Click(object sender, RoutedEventArgs e) => Limits.Cancel();
    private void LimitRemove_Click(object sender, RoutedEventArgs e) => Limits.RemoveEdited();
    private void LimitFor_Click(object sender, RoutedEventArgs e) { Limits.ChooseFor(Asked(sender) == "All"); ShowLimitForm(); }
    private void LimitUnit_Click(object sender, RoutedEventArgs e) => Limits.ChooseUnit(Asked(sender) == "GB");
    private void CoreBars_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is ViewModels.PulseReading r) r.ChooseBars(Asked(sender) == "Cores"); }
    private void LimitEvery_Click(object sender, RoutedEventArgs e) { if (Asked(sender) is { } every) Limits.ChooseEvery(Enum.Parse<Models.Network.LimitEvery>(every)); }

    private void NetworkZoomOut_Click(object sender, RoutedEventArgs e) => _vm.NetworkUse.ZoomOut();

    private void NetworkGraph_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not NetworkGraph { Tag: null } graph) return;
        graph.Tag = "wired";        // loaded again each time the page is shown
        graph.Pointed += (bar, x) => { _vm.NetworkUse.PointAt(bar); PlaceTip(graph, x); };
        graph.Ranged += _vm.NetworkUse.Zoom;
    }

    private void HourMap_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not HourMap { Tag: null } map) return;
        map.Tag = "wired";
        map.Pointed += (row, hour, at) => { _vm.NetworkUse.PointAtHour(row, hour); PlaceTip(map, at.X); };
        map.Pressed += _vm.NetworkUse.ZoomHour;
    }

    /// Beside what the mouse is on, on the side with room, so it never covers it.
    private static void PlaceTip(FrameworkElement graph, double x)
    {
        if (graph.Parent is not System.Windows.Controls.Panel area) return;
        if (area.Children.OfType<FrameworkElement>().FirstOrDefault(c => Equals(c.Tag, "tip")) is not { } tip) return;
        tip.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = tip.DesiredSize.Width - tip.Margin.Left;
        double left = x + 16 + width <= graph.ActualWidth ? x + 16 : Math.Max(0, x - 16 - width);
        tip.Margin = new Thickness(left, 0, 0, 0);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Ctrl+F searches, as everywhere; Escape clears the search, then goes back to the overview.
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_vm.Searching) _vm.Search = "";
            else _vm.Select(null);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
