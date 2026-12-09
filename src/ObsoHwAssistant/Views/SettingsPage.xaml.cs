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
        _loading = false;
        BuildFeatures();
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

    void RefreshInfo()
    {
        // Only the extras use game detection
        GamesCard.Visibility = _app.Cpu.IsRunning || _app.Discord.IsRunning ? Visibility.Visible : Visibility.Collapsed;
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
