using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Views;

public partial class SettingsPage : UserControl
{
    public const string RepoUrl = "https://github.com/obsoHD/OBSO-HW-Assistant";

    readonly AppController _app;
    bool _loading;

    public SettingsPage(AppController app)
    {
        _app = app;
        InitializeComponent();
        AboutLogo.Source = new BitmapImage(new Uri("pack://application:,,,/Assets/obso-logo.png"));
        AboutTitle.Text = $"OBSO HW Assistant {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        Loaded += (_, _) => { Load(); _app.Changed += RefreshInfo; RefreshInfo(); };
        Unloaded += (_, _) => _app.Changed -= RefreshInfo;
    }

    void Load()
    {
        _loading = true;
        SetExtra.Text = string.Join(", ", _app.Settings.ExtraGames);
        SetIgnore.Text = string.Join(", ", _app.Settings.IgnoreGames);
        SetDrives.IsChecked = _app.Settings.Monitoring.IncludeDrives;
        SetUpdates.IsChecked = _app.Settings.Updates.CheckForUpdates;
        _loading = false;
        BuildFeatures();
        BuildHotkeys();
        _ = Task.Run(StartupTask.IsEnabled).ContinueWith(t => { _loading = true; SetStartup.IsChecked = t.Result; _loading = false; }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void BuildFeatures()
    {
        FeatureList.Children.Clear();
        bool extrasHeader = false;
        foreach (var m in _app.Modules.OrderBy(x => x.IsExtra))
        {
            if (m.IsExtra && !extrasHeader)
            {
                extrasHeader = true;
                FeatureList.Children.Add(new TextBlock { Text = "EXTRAS", Style = (Style)FindResource("Hint"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 20, 0, 0) });
                FeatureList.Children.Add(new TextBlock { Text = "Handy for some setups, off unless you turn them on.", Style = (Style)FindResource("Hint") });
            }
            var module = m;
            var toggle = new CheckBox { Style = (Style)FindResource("Toggle"), Content = m.Name, IsChecked = _app.IsEnabled(m), Margin = new Thickness(0, 10, 0, 0) };
            toggle.Click += (_, _) => _app.SetEnabled(module, toggle.IsChecked == true);
            FeatureList.Children.Add(toggle);
            FeatureList.Children.Add(new TextBlock { Text = m.Description, Style = (Style)FindResource("Hint"), Margin = new Thickness(52, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        }
    }

    readonly Dictionary<HotkeyAction, TextBlock> _hotkeyStatus = [];

    void BuildHotkeys()
    {
        HotkeyList.Children.Clear();
        _hotkeyStatus.Clear();
        foreach (var action in HotkeyManager.All)
        {
            var a = action;
            var binding = _app.Settings.Hotkeys.For(a);
            var toggle = new CheckBox { Style = (Style)FindResource("Toggle"), Content = HotkeyManager.NameOf(a), IsChecked = binding.Enabled, VerticalAlignment = VerticalAlignment.Center };
            var box = new TextBox { Text = binding.Keys, Width = 170, IsReadOnly = true, IsReadOnlyCaretVisible = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Click, then press the shortcut" };
            var status = new TextBlock { Style = (Style)FindResource("Hint"), Margin = new Thickness(52, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
            _hotkeyStatus[a] = status;
            toggle.Click += (_, _) => { binding.Enabled = toggle.IsChecked == true; HotkeysEdited(); };
            box.PreviewKeyDown += (_, e) =>
            {
                e.Handled = true; // the box only records shortcuts
                var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
                if (key is System.Windows.Input.Key.Tab) { e.Handled = false; return; }
                if (HotkeyManager.Format(System.Windows.Input.Keyboard.Modifiers, key) is not { } text) return;
                box.Text = text;
                binding.Keys = text;
                binding.Enabled = true;
                toggle.IsChecked = true;
                HotkeysEdited();
            };
            box.GotKeyboardFocus += (_, _) => _app.Hotkeys.Suspend();
            box.LostKeyboardFocus += (_, _) => { _app.Hotkeys.Apply(); RefreshHotkeys(); };
            DockPanel.SetDock(box, Dock.Right);
            HotkeyList.Children.Add(new DockPanel { Margin = new Thickness(0, 10, 0, 0), Children = { box, toggle } });
            HotkeyList.Children.Add(status);
        }
        RefreshHotkeys();
    }

    void HotkeysEdited()
    {
        _app.Hotkeys.Apply(); // registers now, so a taken shortcut is reported straight away
        _app.SettingsEdited();
        RefreshHotkeys();
        // Still recording in a box: let go again, or the next shortcut typed would never reach it
        if (HotkeyList.IsKeyboardFocusWithin) _app.Hotkeys.Suspend();
    }

    void RefreshHotkeys()
    {
        foreach (var (a, status) in _hotkeyStatus)
        {
            bool problem = _app.Hotkeys.Problems.TryGetValue(a, out var why);
            status.Text = problem ? why : _app.Hotkeys.IsActive(a) ? "Active." : _app.Settings.Hotkeys.For(a).Enabled ? "Needs Lighting on in Features." : "Off.";
            status.Foreground = problem ? ErrorBrush : (System.Windows.Media.Brush)FindResource("Text2");
        }
    }

    static readonly System.Windows.Media.Brush ErrorBrush = Frozen(System.Windows.Media.Color.FromRgb(240, 128, 128));

    static System.Windows.Media.SolidColorBrush Frozen(System.Windows.Media.Color c)
    {
        var b = new System.Windows.Media.SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    void RefreshUpdates()
    {
        var u = _app.Settings.Updates;
        CheckNowButton.Visibility = u.CheckForUpdates && !_app.CheckingForUpdates ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatus.Text = !u.CheckForUpdates ? $"You have version {UpdateCheck.Current.ToString(3)}."
            : _app.CheckingForUpdates ? "Checking…"
            : _app.UpdateCheckError is { } err ? err
            : _app.UpdateAvailable is not null ? ""
            : u.LastCheckUtc is { } last ? $"Version {UpdateCheck.Current.ToString(3)} is the latest (checked {last.ToLocalTime():g})."
            : "Not checked yet.";
        UpdateBanner.Visibility = _app.UpdateAvailable is not null ? Visibility.Visible : Visibility.Collapsed;
        if (_app.UpdateAvailable is { } v) UpdateBannerText.Text = $"Version {v.ToString(3)} is available (you have {UpdateCheck.Current.ToString(3)}).";
    }

    void Updates_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _app.Settings.Updates.CheckForUpdates = SetUpdates.IsChecked == true;
        _app.SettingsEdited();
        if (_app.Settings.Updates.CheckForUpdates) _ = _app.CheckForUpdatesAsync();
        RefreshUpdates();
    }

    void CheckNow_Click(object sender, RoutedEventArgs e) => _ = _app.CheckForUpdatesAsync(now: true);

    void ReleasePage_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(UpdateCheck.ReleasePageUrl) { UseShellExecute = true }); }
        catch (Exception ex) { UpdateStatus.Text = $"Couldn't open the browser ({ex.Message}). The page is {UpdateCheck.ReleasePageUrl}"; }
    }

    void RefreshInfo()
    {
        RefreshHotkeys();
        RefreshUpdates();
        // Used by the extras and by game themes in Lighting
        GamesCard.Visibility = _app.Cpu.IsRunning || _app.Discord.IsRunning || _app.Lighting.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        SetRoots.Text = $"Watching {_app.Games.Roots.Count} game folders:\n" + string.Join("\n", _app.Games.Roots);
        var sensors = !_app.Monitoring.IsRunning ? "off (Monitors feature is off)"
            : _app.Monitoring.SensorError ?? $"LibreHardwareMonitor, {_app.Monitoring.Catalog.Count} sensors";
        SetAbout.Text = $"Sensors: {sensors}\nSettings: {AppSettings.Folder}";
    }

    void Startup_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool want = SetStartup.IsChecked == true;
        if (!StartupTask.SetEnabled(want))
            MessageBox.Show(Window.GetWindow(this), "Couldn't change the Windows startup task.", "OBSO HW Assistant", MessageBoxButton.OK, MessageBoxImage.Warning);
        SetStartup.IsChecked = StartupTask.IsEnabled();
    }

    void Drives_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _app.Settings.Monitoring.IncludeDrives = SetDrives.IsChecked == true;
        _app.Monitoring.Reopen();
        _app.SettingsEdited();
    }

    void Games_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _app.Settings.ExtraGames = SplitList(SetExtra.Text);
        _app.Settings.IgnoreGames = SplitList(SetIgnore.Text);
        _app.SettingsEdited(affectsGames: true);
    }

    static List<string> SplitList(string text) =>
        text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    void Repo_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(RepoUrl) { UseShellExecute = true });
}
