using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ObsoHwAssistant.Core;
using ObsoHwAssistant.Services;
using ObsoHwAssistant.Views;

namespace ObsoHwAssistant;

/// <summary>
/// Shell: sidebar navigation built from the modules that are on, plus Settings. Pages are created
/// once per module and swapped into <c>PageHost</c>; a page only refreshes while it is shown.
/// </summary>
public partial class MainWindow : Window
{
    readonly AppController _app;
    readonly SettingsPage _settings;
    string _currentId = "";

    static Brush B(string hex) { var b = (Brush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
    static readonly Brush[] ModeBrushes = [B("#5CA8FF"), B("#40D68C"), B("#FF9640")];

    public MainWindow(AppController app)
    {
        _app = app;
        InitializeComponent();
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico"));
        LogoImage.Source = new BitmapImage(new Uri("pack://application:,,,/Assets/obso-logo.png"));
        _settings = new SettingsPage(app);
        RestorePlacement();
        _currentId = _app.Settings.Window.LastPage; // BuildNav falls back to the first page if it's gone

        BuildNav();
        _app.Changed += RefreshSidebar;
        _app.ModulesChanged += BuildNav;
        LocationChanged += (_, _) => RememberPlacement();
        SizeChanged += (_, _) => RememberPlacement();
        StateChanged += (_, _) => RememberPlacement();
        Closed += (_, _) => { _app.Changed -= RefreshSidebar; _app.ModulesChanged -= BuildNav; PageHost.Content = null; };
        RefreshSidebar();
    }

    // ── Size, position and page, remembered across runs ──

    bool _placementReady;

    void RestorePlacement()
    {
        var w = _app.Settings.Window;
        // Between the minimum size and the screens there are now (a saved size can come from a bigger monitor)
        double maxW = Math.Max(MinWidth, SystemParameters.VirtualScreenWidth), maxH = Math.Max(MinHeight, SystemParameters.VirtualScreenHeight);
        Width = Math.Clamp(double.IsFinite(w.Width) ? w.Width : Width, MinWidth, maxW);
        Height = Math.Clamp(double.IsFinite(w.Height) ? w.Height : Height, MinHeight, maxH);
        if (w.Left is { } left && w.Top is { } top && OnSomeScreen(left, top, Width))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        if (w.Maximized) WindowState = WindowState.Maximized;
        _placementReady = true;
    }

    /// <summary>
    /// True if the title bar at (left, top) would be on a screen that exists now, so a window saved on
    /// a monitor that has since been unplugged doesn't open out of reach. Screens are in pixels; WPF
    /// units are converted with the primary screen's scale, which is close enough for this check.
    /// </summary>
    static bool OnSomeScreen(double left, double top, double width)
    {
        if (!double.IsFinite(left) || !double.IsFinite(top)) return false;
        var primary = System.Windows.Forms.Screen.PrimaryScreen;
        double scale = primary is { Bounds.Width: > 0 } p ? SystemParameters.PrimaryScreenWidth / p.Bounds.Width : 1;
        var titleBar = new Rect(left + 20, top, Math.Max(100, Math.Min(width - 40, 300)), 30);
        foreach (var s in System.Windows.Forms.Screen.AllScreens)
        {
            var a = s.WorkingArea;
            var area = new Rect(a.X * scale, a.Y * scale, a.Width * scale, a.Height * scale);
            var overlap = Rect.Intersect(area, titleBar);
            if (!overlap.IsEmpty && overlap.Width >= 80 && overlap.Height >= 20) return true;
        }
        return false;
    }

    void RememberPlacement()
    {
        if (!_placementReady || !IsLoaded) return;
        var w = _app.Settings.Window;
        if (WindowState == WindowState.Minimized) return; // keep the last real placement
        w.Maximized = WindowState == WindowState.Maximized;
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (r.IsEmpty || !double.IsFinite(r.Left) || !double.IsFinite(r.Top)) return;
        w.Left = Math.Round(r.Left); w.Top = Math.Round(r.Top);
        w.Width = Math.Round(r.Width); w.Height = Math.Round(r.Height);
        _app.SaveSoon(); // debounced: moving the window fires this many times
    }

    void RememberPage()
    {
        if (_app.Settings.Window.LastPage == _currentId) return;
        _app.Settings.Window.LastPage = _currentId;
        _app.SaveSoon();
    }

    // ── Window chrome: dark title bar matching the sidebar ──
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1, caption = 0x00191A1A, text = 0x00FFFFFF;
        _ = DwmSetWindowAttribute(hwnd, 20, ref dark, 4);     // DWMWA_USE_IMMERSIVE_DARK_MODE
        _ = DwmSetWindowAttribute(hwnd, 35, ref caption, 4);  // DWMWA_CAPTION_COLOR
        _ = DwmSetWindowAttribute(hwnd, 36, ref text, 4);     // DWMWA_TEXT_COLOR
    }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    void BuildNav()
    {
        NavList.Children.Clear();
        foreach (var m in _app.Modules.Where(m => m.IsRunning && m.CreatePage() != null))
        {
            var nav = new RadioButton { Style = (Style)FindResource("NavButton"), GroupName = "nav", Content = m.Name, Tag = m };
            nav.Checked += Nav_Checked;
            NavList.Children.Add(nav);
        }
        // Stay on the current page if it still exists, else the first one
        var target = NavList.Children.OfType<RadioButton>().FirstOrDefault(r => ((AppModule)r.Tag).Id == _currentId)
                     ?? (_currentId == "settings" ? NavSettings : NavList.Children.OfType<RadioButton>().FirstOrDefault() ?? NavSettings);
        if (target.IsChecked == true) Nav_Checked(target, new RoutedEventArgs());
        else target.IsChecked = true;
        RefreshSidebar();
    }

    /// <summary>Opens a page by module id ("monitoring", "cpu", "lighting", "discord") or "settings".</summary>
    public void ShowPage(string id)
    {
        var nav = id.Equals("settings", StringComparison.OrdinalIgnoreCase) ? NavSettings
            : NavList.Children.OfType<RadioButton>().FirstOrDefault(r => ((AppModule)r.Tag).Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (nav == NavSettings) _currentId = "settings"; // keep it when modules start a moment later
        if (nav != null) nav.IsChecked = true;
        else _currentId = id.ToLowerInvariant(); // module not started yet: BuildNav opens it once it is
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender == NavSettings)
        {
            // Only remember Settings as a choice when there was something else to pick
            if (NavList.Children.Count > 0) { _currentId = "settings"; RememberPage(); }
            PageHost.Content = _settings;
            return;
        }
        if (sender is RadioButton { Tag: AppModule m })
        {
            _currentId = m.Id;
            RememberPage();
            PageHost.Content = m.CreatePage();
        }
    }

    void RefreshSidebar()
    {
        var cpu = _app.Cpu;
        ModeCardSide.Visibility = cpu.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        if (!cpu.IsRunning) return;
        SideModeDot.Fill = ModeBrushes[(int)cpu.Mode];
        SideModeText.Text = PowerModes.NameOf(cpu.Mode);
        SideGameText.Text = _app.Game != null ? $"Playing {_app.Game.Name}" : "";
        SideGameText.Visibility = _app.Game != null ? Visibility.Visible : Visibility.Collapsed;
    }

    // Keep the page from jumping when a click focuses a toggle or option that is partly scrolled out
    // of view. Keyboard focus still scrolls the control into view, and it can still take focus (Tab,
    // Space, arrow keys): cancelling the focus itself would make these controls unreachable.
    static MainWindow()
    {
        var handler = new System.Windows.RequestBringIntoViewEventHandler(OnToggleWantsIntoView);
        EventManager.RegisterClassHandler(typeof(RadioButton), RequestBringIntoViewEvent, handler);
        EventManager.RegisterClassHandler(typeof(CheckBox), RequestBringIntoViewEvent, handler);
    }

    static void OnToggleWantsIntoView(object sender, System.Windows.RequestBringIntoViewEventArgs e)
    {
        if (e.TargetObject == sender && System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
            e.Handled = true;
    }
}
