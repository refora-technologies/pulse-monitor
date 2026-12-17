using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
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

    private void NetworkBars_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not NetworkBars bars) return;
        bars.Pointed -= _vm.NetworkUse.PointAt;     // loaded again each time the page is shown
        bars.Pointed += _vm.NetworkUse.PointAt;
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
