using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using ObsoHwAssistant.Controls;

namespace ObsoHwAssistant.Modules.Lighting;

public partial class LightingPage : UserControl
{
    readonly AppController _app;
    readonly DispatcherTimer _frame;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly LedStrip _activeStrip = new(48, 16, 3);
    readonly List<(LightingTheme Theme, LedStrip Strip)> _previews = [];

    LightingModule Module => _app.Lighting;

    /// <summary>Gallery filter: null = all, "mine" = imported/downloaded, otherwise a theme category.</summary>
    string? _category;

    static readonly Dictionary<string, string> CategoryNames = new()
    {
        ["signature"] = "OBSO", ["nature"] = "Nature", ["ambient"] = "Ambient", ["party"] = "Party",
        ["neon"] = "Neon", ["seasonal"] = "Seasonal", ["sensor"] = "Sensor",
    };

    public LightingPage(AppController app)
    {
        _app = app;
        InitializeComponent();
        ActiveStripHost.Child = _activeStrip;
        // ~30 fps, and only while the page is on screen
        _frame = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => RenderFrame(), Dispatcher);
        _frame.Stop();
        Loaded += (_, _) =>
        {
            Module.DevicesChanged += OnDevicesChanged;
            _app.Changed += OnAppChanged;
            Module.WatchGames = true; // so the running game can be shown and given a theme
            BuildGames();
            BuildGallery();
            BuildDevices();
            LoadAuto();
            _frame.Start();
        };
        Unloaded += (_, _) =>
        {
            Module.DevicesChanged -= OnDevicesChanged;
            _app.Changed -= OnAppChanged;
            Module.WatchGames = false;
            _frame.Stop();
        };
    }

    void RenderFrame()
    {
        double t = _clock.Elapsed.TotalSeconds;
        if (Module.ActiveTheme is { } active) _activeStrip.Render(active, t, Module.SensorFor(active));
        foreach (var (theme, strip) in _previews) strip.Render(theme, t, Module.SensorFor(theme));
    }

    void BuildGallery()
    {
        Gallery.Children.Clear();
        _previews.Clear();
        BuildCategories();
        var activeId = Module.ActiveTheme?.Id;
        foreach (var entry in Module.Library.Themes)
        {
            if (!InFilter(entry)) continue; // hidden previews aren't rendered either
            var t = entry.Theme;
            var strip = new LedStrip(16, 10, 2) { Margin = new Thickness(0, 0, 0, 10) };
            _previews.Add((t, strip));
            var meta = new DockPanel();
            if (!entry.BuiltIn)
            {
                var del = new Button { Style = (Style)FindResource("DangerLink"), Content = "Delete", VerticalAlignment = VerticalAlignment.Center };
                del.Click += (_, e) => { e.Handled = true; DeleteTheme(t); };
                DockPanel.SetDock(del, Dock.Right);
                meta.Children.Add(del);
            }
            meta.Children.Add(new TextBlock { Text = entry.BuiltIn ? $"{Effects.Find(t.Effect)?.Name} · built-in" : $"{Effects.Find(t.Effect)?.Name} · by {(t.Author.Length > 0 ? t.Author : "unknown")}", Style = (Style)FindResource("Hint"), TextTrimming = TextTrimming.CharacterEllipsis });
            var card = new RadioButton
            {
                Style = (Style)FindResource("ThemeCard"), GroupName = "theme", Width = 214, Margin = new Thickness(0, 0, 10, 10),
                IsChecked = t.Id == activeId, ToolTip = t.Description.Length > 0 ? t.Description : null,
                Content = new StackPanel { Children = { strip, new TextBlock { Text = t.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, meta } },
            };
            card.Checked += (_, _) => { _shownActive = t.Id; Module.SetActive(t.Id); UpdateActive(); };
            Gallery.Children.Add(card);
        }
        foreach (var p in Module.Library.Problems)
            Gallery.Children.Add(new TextBlock { Text = $"Skipped {p}", Style = (Style)FindResource("Hint"), Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 80)), TextWrapping = TextWrapping.Wrap, Width = 660 });
        UpdateActive();
    }

    bool InFilter(ThemeEntry entry) => _category switch
    {
        null => true,
        "mine" => !entry.BuiltIn,
        var c => entry.Theme.Category == c,
    };

    void BuildCategories()
    {
        Categories.Children.Clear();
        var themes = Module.Library.Themes;
        void Add(string label, string? key, int count)
        {
            if (count == 0 && key != null) return;
            var b = new RadioButton
            {
                Style = (Style)FindResource("SegButton"), GroupName = "category",
                Content = key == null ? $"All {count}" : $"{label} {count}", IsChecked = _category == key,
            };
            b.Checked += (_, _) => { if (_category == key) return; _category = key; BuildGallery(); };
            Categories.Children.Add(b);
        }
        Add("All", null, themes.Count);
        foreach (var c in Obso.HwAssistant.Sdk.Lighting.ThemeFile.Categories)
            Add(CategoryNames.GetValueOrDefault(c, c), c, themes.Count(e => e.Theme.Category == c));
        Add("My themes", "mine", themes.Count(e => !e.BuiltIn));
    }

    /// <summary>The theme the gallery shows as active, to notice a switch from the tray or a hotkey.</summary>
    string? _shownActive;

    void UpdateActive()
    {
        var t = Module.ActiveTheme;
        _shownActive = t?.Id;
        ActiveName.Text = t?.Name ?? "No theme";
        ActiveDescription.Text = t?.Description ?? "";
        ActiveEffect.Text = t == null ? "" : $"{Effects.Find(t.Effect)?.Name} · speed {t.Speed:0.##} · intensity {t.Intensity:0.##} · brightness {t.Brightness:P0}";
        var needsSensor = t?.Sensor != null;
        SensorNote.Visibility = needsSensor ? Visibility.Visible : Visibility.Collapsed;
        SensorNote.Text = !needsSensor ? "" : _app.Monitoring.IsRunning
            ? $"Follows {t!.Sensor}: {t.SensorMin:0} → {t.SensorMax:0}."
            : $"Follows {t!.Sensor}, but Monitors is off in Settings → Features, so there's no reading.";
    }

    void DeleteTheme(LightingTheme t)
    {
        if (MessageBox.Show(Window.GetWindow(this), $"Delete the theme \"{t.Name}\"?", "OBSO HW Assistant", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Module.Library.Delete(t.Id);
        BuildGallery();
    }

    void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Theme files (*.json)|*.json", Title = "Import a lighting theme" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        Try(() => Module.Library.ImportFile(dlg.FileName));
    }

    void Catalog_Click(object sender, RoutedEventArgs e)
    {
        var window = new ThemeCatalogWindow(Module.Library, BuildGallery) { Owner = Window.GetWindow(this) };
        window.ShowDialog();
    }

    async void Download_Click(object sender, RoutedEventArgs e)
    {
        DownloadButton.IsEnabled = false;
        ShowStatus("Downloading…", error: false);
        try { Installed(await Module.Library.DownloadAsync(DownloadUrl.Text)); DownloadUrl.Clear(); }
        catch (Exception ex) { ShowStatus(Reason(ex), error: true); }
        finally { DownloadButton.IsEnabled = true; }
    }

    void Try(Func<LightingTheme> install)
    {
        try { Installed(install()); }
        catch (Exception ex) { ShowStatus(Reason(ex), error: true); }
    }

    void Installed(LightingTheme t)
    {
        ShowStatus($"Installed “{t.Name}”.", error: false);
        BuildGallery();
    }

    static string Reason(Exception e) => e switch
    {
        ThemeException => e.Message,
        IOException or UnauthorizedAccessException => $"Couldn't read or save the file: {e.Message}",
        System.Net.Http.HttpRequestException or TaskCanceledException => "Couldn't download the file. Check the link and your connection.",
        _ => $"Something went wrong: {e.Message}",
    };

    void ShowStatus(string text, bool error)
    {
        ThemeStatus.Text = text;
        ThemeStatus.Foreground = error ? new SolidColorBrush(Color.FromRgb(240, 128, 128)) : (Brush)FindResource("Text2");
        ThemeStatus.Visibility = Visibility.Visible;
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ThemeLibrary.Folder);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { ThemeLibrary.Folder }, UseShellExecute = false });
    }

    async void Rescan_Click(object sender, RoutedEventArgs e) => await Module.RescanAsync();

    static string Where(FoundDevice d) => d.Device.Id.Bus switch
    {
        Obso.HwAssistant.Sdk.Devices.Bus.Smbus => "on the motherboard's SMBus",
        Obso.HwAssistant.Sdk.Devices.Bus.Pci => $"PCI {d.Device.Id.VendorId:X4}:{d.Device.Id.ProductId:X4} ({d.Device.Subsystem})",
        _ => $"USB {d.Device.Id.VendorId:X4}:{d.Device.Id.ProductId:X4}",
    };

    void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Module.HardwareReportText());
            ShowStatus("Hardware report copied. It lists device ids and names only: no serial numbers, user or PC names.", error: false);
        }
        catch (Exception ex) { ShowStatus($"Couldn't copy: {ex.Message}", error: true); }
    }

    void RequestDevice_Click(object sender, RoutedEventArgs e)
    {
        CopyReport_Click(sender, e);
        // The report is pasted by the user; nothing is sent in the link itself.
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/obsoHD/OBSO-HW-Assistant/issues/new?template=hardware_support.yml") { UseShellExecute = true }); }
        catch (Exception ex) { ShowStatus($"Couldn't open the browser: {ex.Message}", error: true); }
    }

    string? _shownGame, _shownGameTheme;

    void BuildGames()
    {
        _shownGame = _app.Game?.Exe;
        _shownGameTheme = Module.GameTheme?.Id;
        var map = _app.Settings.Lighting.GameThemes;
        var running = LightingModule.GameKey(_app.Game?.Exe);
        GameNow.Text = _app.Game is not { } g ? "No game running right now. Start one to add it here, or type its exe name."
            : running is null ? $"Playing {g.Name}."
            : map.ContainsKey(running) ? (Module.GameTheme is { } gt
                ? $"Playing {g.Name} ({running}.exe): {gt.Name} is on."
                : $"Playing {g.Name} ({running}.exe): you picked another theme, so its game theme is back next time it starts.")
            : $"Playing {g.Name} ({running}.exe). Add it to give it a theme.";
        if (running is not null && !map.ContainsKey(running) && AddGameExe.Text.Length == 0) AddGameExe.Text = running + ".exe";

        GameList.Children.Clear();
        var themes = Module.Library.Themes.Select(t => t.Theme).ToList();
        foreach (var (exe, themeId) in map.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var key = exe;
            var remove = new Button { Style = (Style)FindResource("DangerLink"), Content = "Remove", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            remove.Click += (_, _) => { Module.SetGameTheme(key, null); BuildGames(); };
            var pick = new ComboBox { Width = 220, ItemsSource = themes, DisplayMemberPath = nameof(LightingTheme.Name), SelectedItem = themes.FirstOrDefault(t => t.Id == themeId), VerticalAlignment = VerticalAlignment.Center };
            pick.SelectionChanged += (_, _) => { if (pick.SelectedItem is LightingTheme t) { Module.SetGameTheme(key, t.Id); BuildGamesSoon(); } };
            DockPanel.SetDock(remove, Dock.Right);
            DockPanel.SetDock(pick, Dock.Right);
            var name = new TextBlock { Text = key + ".exe", FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            if (key == running) name.FontWeight = FontWeights.SemiBold;
            GameList.Children.Add(new DockPanel { Margin = new Thickness(0, 6, 0, 0), Children = { remove, pick, name } });
        }
    }

    /// <summary>Rebuilds after the current event (a ComboBox mustn't be removed from inside its own SelectionChanged).</summary>
    void BuildGamesSoon() => Dispatcher.BeginInvoke(BuildGames, DispatcherPriority.Background);

    void AddGame_Click(object sender, RoutedEventArgs e)
    {
        if (LightingModule.GameKey(AddGameExe.Text) is not { } key)
        {
            GameNow.Text = "Type the game's exe name, e.g. eldenring.exe.";
            return;
        }
        if (!_app.Settings.Lighting.GameThemes.ContainsKey(key) && Module.ActiveTheme is { } t) Module.SetGameTheme(key, t.Id);
        AddGameExe.Clear();
        BuildGames();
    }

    bool _loadingAuto;

    void LoadAuto()
    {
        _loadingAuto = true;
        var s = _app.Settings.Lighting;
        LightsOnToggle.IsChecked = !s.LightsOff;
        OffScreen.IsChecked = s.OffWhenScreenOff;
        OffLocked.IsChecked = s.OffWhenLocked;
        DimOn.IsChecked = s.DimEnabled;
        DimFrom.Text = s.DimFrom;
        DimUntil.Text = s.DimUntil;
        DimPercent.Value = Math.Clamp(s.DimPercent, 0, 100);
        _loadingAuto = false;
        UpdateDimStatus();
    }

    void Dim_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingAuto || DimPercentText is null) return; // the slider fires while the page is still loading
        var s = _app.Settings.Lighting;
        s.DimEnabled = DimOn.IsChecked == true;
        // Keep the last valid times: a half-typed "2" must not switch the schedule off
        if (Obso.HwAssistant.Sdk.Lighting.DimSchedule.TryParseTime(DimFrom.Text, out var from)) s.DimFrom = from.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        if (Obso.HwAssistant.Sdk.Lighting.DimSchedule.TryParseTime(DimUntil.Text, out var until)) s.DimUntil = until.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        s.DimPercent = (int)Math.Round(DimPercent.Value);
        Module.ScheduleChanged();
        UpdateDimStatus();
    }

    void UpdateDimStatus()
    {
        var s = _app.Settings.Lighting;
        DimRow.IsEnabled = s.DimEnabled;
        DimPercentText.Text = $"{(int)Math.Round(DimPercent.Value)} %";
        bool badFrom = !Obso.HwAssistant.Sdk.Lighting.DimSchedule.TryParseTime(DimFrom.Text, out _);
        bool badUntil = !Obso.HwAssistant.Sdk.Lighting.DimSchedule.TryParseTime(DimUntil.Text, out _);
        DimStatus.Text = !s.DimEnabled ? "For example: from 23:00 until 07:00 at 30 %."
            : badFrom || badUntil ? "Use 24-hour times like 23:00 and 07:00."
            : s.DimFrom == s.DimUntil ? "Start and end are the same time, so nothing is dimmed."
            : Module.IsDimmed ? $"Dimmed now, until {s.DimUntil}."
            : $"Dims daily from {s.DimFrom} until {s.DimUntil}.";
    }

    void Auto_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingAuto) return;
        var s = _app.Settings.Lighting;
        s.OffWhenScreenOff = OffScreen.IsChecked == true;
        s.OffWhenLocked = OffLocked.IsChecked == true;
        if (sender == LightsOnToggle) Module.SetLightsOn(LightsOnToggle.IsChecked == true);
        else Module.DarkSettingsChanged();
    }

    /// <summary>Every tick and settings change: the tray or a hotkey may have changed the theme or switched the lights.</summary>
    void OnAppChanged()
    {
        if (LightsOnToggle.IsChecked != Module.LightsOn) LightsOnToggle.IsChecked = Module.LightsOn;
        if (_shownActive != Module.ActiveTheme?.Id) BuildGallery();
        if (_shownGame != _app.Game?.Exe || _shownGameTheme != Module.GameTheme?.Id) BuildGames();
        UpdateDimStatus();
    }

    /// <summary>A small per-device brightness slider with its percentage, for a device row (docked right).</summary>
    StackPanel BrightnessSlider(FoundDevice d)
    {
        int now = Module.BrightnessOf(d);
        var text = new TextBlock { Text = $"{now} %", Style = (Style)FindResource("Hint"), Width = 38, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        var slider = new Slider
        {
            Minimum = 0, Maximum = 100, Value = now, Width = 110, VerticalAlignment = VerticalAlignment.Center,
            SmallChange = 5, LargeChange = 10, TickFrequency = 5, IsSnapToTickEnabled = true,
            ToolTip = $"Brightness of {d.Entry.Vendor} {d.Entry.Product}",
        };
        slider.ValueChanged += (_, e) =>
        {
            int p = (int)Math.Round(e.NewValue);
            text.Text = $"{p} %";
            Module.SetBrightness(d, p);
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center, Children = { slider, text } };
        DockPanel.SetDock(panel, Dock.Right);
        return panel;
    }

    void OnDevicesChanged() => Dispatcher.BeginInvoke(BuildDevices);

    void BuildDevices()
    {
        DeviceList.Children.Clear();
        if (Module.ScanError is { } err)
            DeviceList.Children.Add(new TextBlock { Text = $"Couldn't list devices: {err}", Style = (Style)FindResource("Hint") });
        else if (Module.Devices.Count == 0)
            DeviceList.Children.Add(new TextBlock { Text = "No supported lighting devices found. Supported hardware is listed in the README.", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap });
        if (Module.Conflicts.Count > 0)
        {
            var banner = new StackPanel();
            var conflicts = Module.Conflicts;
            var title = conflicts.Count == 1 ? $"{conflicts[0].Name} is running and controls RGB devices" : $"{conflicts.Count} other RGB programs are running";
            banner.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 80)), TextWrapping = TextWrapping.Wrap });
            banner.Children.Add(new TextBlock { Text = "Two programs writing to the same device make it flicker, so OBSO HW Assistant leaves a device alone while another program controls it. To light it here instead:", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });
            foreach (var c in conflicts)
            {
                var held = Module.DevicesHeldBy(c);
                var which = held.Count == 0 ? "none of the devices OBSO can light here"
                    : string.Join(", ", held.Select(d => $"{d.Entry.Vendor} {d.Entry.Product}").Distinct());
                banner.Children.Add(new TextBlock { Text = $"{c.Name} (controls {which})", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
                banner.Children.Add(new TextBlock { Text = c.Advice, Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap });
            }
            banner.Children.Add(new TextBlock { Text = "Once it's closed, its devices are picked up within about 15 seconds, or click Rescan.", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
            DeviceList.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0x33, 0x2b, 0x17)), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 14), Child = banner });
        }
        foreach (var d in Module.Devices)
        {
            var state = Module.StateOf(d, out var detail);
            var (label, bg, fg) = state switch
            {
                DeviceState.Lit => ("LIT", Color.FromRgb(0x1d, 0x3b, 0x2c), Color.FromRgb(64, 214, 140)),
                DeviceState.Blocked => ("IN USE ELSEWHERE", Color.FromRgb(0x40, 0x33, 0x14), Color.FromRgb(255, 200, 80)),
                DeviceState.Failed => ("ERROR", Color.FromRgb(0x45, 0x1d, 0x1d), Color.FromRgb(255, 110, 110)),
                DeviceState.Off => ("OFF", Color.FromRgb(0x2c, 0x2c, 0x2a), Color.FromRgb(0xc3, 0xc2, 0xb7)),
                _ => ("DRIVER PLANNED", Color.FromRgb(0x2d, 0x24, 0x45), Color.FromRgb(0xb5, 0x8c, 0xff)),
            };
            var chip = new Border
            {
                CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(bg),
                Child = new TextBlock { FontSize = 11, FontWeight = FontWeights.Bold, Text = label, Foreground = new SolidColorBrush(fg) },
            };
            DockPanel.SetDock(chip, Dock.Right);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            row.Children.Add(chip);
            if (Module.HasDriver(d))
            {
                var device = d;
                var toggle = new CheckBox
                {
                    Style = (Style)FindResource("Toggle"), IsChecked = Module.IsEnabled(d), VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0), ToolTip = "Let OBSO HW Assistant control this device",
                };
                toggle.Click += (_, _) => Module.SetEnabled(device, toggle.IsChecked == true);
                DockPanel.SetDock(toggle, Dock.Right);
                row.Children.Add(toggle);
                if (Module.IsEnabled(d)) row.Children.Add(BrightnessSlider(d));
            }
            row.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = $"{d.Entry.Vendor} {d.Entry.Product}", FontSize = 14, FontWeight = FontWeights.SemiBold },
                    new TextBlock { Text = $"{d.Entry.Kind} · {Where(d)} · {detail}", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap },
                },
            });
            DeviceList.Children.Add(row);
        }
    }
}
