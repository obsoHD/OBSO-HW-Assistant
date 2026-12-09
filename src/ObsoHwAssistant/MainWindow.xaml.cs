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

        BuildNav();
        _app.Changed += RefreshSidebar;
        _app.ModulesChanged += BuildNav;
        Closed += (_, _) => { _app.Changed -= RefreshSidebar; _app.ModulesChanged -= BuildNav; PageHost.Content = null; };
        RefreshSidebar();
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
            if (NavList.Children.Count > 0) _currentId = "settings";
            PageHost.Content = _settings;
            return;
        }
        if (sender is RadioButton { Tag: AppModule m })
        {
            _currentId = m.Id;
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

    // Keep the page from jumping when a focused control asks to be brought into view
    protected override void OnPreviewGotKeyboardFocus(System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        base.OnPreviewGotKeyboardFocus(e);
        if (e.NewFocus is RadioButton or CheckBox) e.Handled = true;
    }
}
