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
    readonly Stopwatch _clock = Stopwatch.StartNew();
    /// <summary>Theme cards show a still frame; only the one under the pointer (or focused) animates.</summary>
    (LightingTheme Theme, LedStrip Strip)? _hoverStrip;
    /// <summary>When theme card previews are drawn: a moment where most effects show colour.</summary>
    const double StillTime = 3.2;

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
        InitEffects();
        Loaded += (_, _) =>
        {
            Module.DevicesChanged += OnDevicesChanged;
            _app.Changed += OnAppChanged;
            Module.WatchGames = true; // so the running game can be shown and given a theme
            BuildGames();
            BuildGallery();
            BuildDevices();
            LoadAuto();
            EffectsLoaded();
        };
        Unloaded += (_, _) =>
        {
            Module.DevicesChanged -= OnDevicesChanged;
            _app.Changed -= OnAppChanged;
            Module.WatchGames = false;
            EffectsUnloaded();
        };
    }

    // ── Page: sections, the lights switch and the picture ──

    /// <summary>The picture takes about two fifths of the page, so the section below keeps room to browse.</summary>
    void Page_SizeChanged(object sender, SizeChangedEventArgs e) =>
        StageFrame.Height = Math.Clamp(e.NewSize.Height * 0.4, 190, 440);

    void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (AutomationPanel is null) return; // still loading
        ThemesPanel.Visibility = ThemesTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        EffectsPanel.Visibility = EffectsTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DevicesPanel.Visibility = DevicesTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AutomationPanel.Visibility = AutomationTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ThemeStatus.Visibility = Visibility.Collapsed; // it was about the section just left
    }

    void Power_Click(object sender, RoutedEventArgs e) => Module.SetLightsOn(PowerButton.IsChecked == true);

    void AddThemes_Click(object sender, RoutedEventArgs e) =>
        AddThemesPanel.Visibility = AddThemes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    string? DeviceAt(Point p) => Stage.ItemAt(p) is >= 0 and var i ? _stageIndex.FirstOrDefault(x => x.Value == i).Key : null;

    void Stage_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var id = DeviceAt(e.GetPosition(Stage));
        Stage.Highlight = id is null ? -1 : _stageIndex[id];
        Stage.Cursor = id is null ? null : System.Windows.Input.Cursors.Hand;
    }

    void Stage_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => Stage.Highlight = -1;

    /// <summary>Clicking a part opens its device under Devices.</summary>
    void Stage_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DeviceAt(e.GetPosition(Stage)) is not { } id || !_deviceCards.TryGetValue(id, out var card)) return;
        DevicesTab.IsChecked = true;
        foreach (var other in _deviceCards.Values) other.BorderBrush = (Brush)FindResource(other == card ? "Accent" : "Line");
        Dispatcher.BeginInvoke(card.BringIntoView, DispatcherPriority.Loaded);
    }

    // ── Themes ──

    void BuildGallery()
    {
        Gallery.Children.Clear();
        _hoverStrip = null;
        BuildCategories();
        var activeId = Module.ActiveTheme?.Id;
        foreach (var entry in Module.Library.Themes)
        {
            if (!InFilter(entry)) continue; // hidden previews aren't rendered either
            var t = entry.Theme;
            var strip = new LedStrip(16, 10, 2) { Margin = new Thickness(0, 0, 0, 10) };
            strip.Render(t, StillTime, Module.SensorFor(t));
            var meta = new DockPanel();
            if (!entry.BuiltIn)
            {
                var del = new Button { Style = (Style)FindResource("DangerLink"), Content = "Delete", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                System.Windows.Automation.AutomationProperties.SetName(del, $"Delete theme {t.Name}");
                del.Click += (_, e) => { e.Handled = true; DeleteTheme(t); };
                DockPanel.SetDock(del, Dock.Right);
                meta.Children.Add(del);
            }
            if (t.Id == activeId)
            {
                var on = Badge("ACTIVE", "OkBg", "OkText", "The theme your devices use now.");
                on.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(on, Dock.Right);
                meta.Children.Add(on);
            }
            meta.Children.Add(new TextBlock { Text = entry.BuiltIn ? $"{Effects.Find(t.Effect)?.Name} · built-in" : $"{Effects.Find(t.Effect)?.Name} · by {(t.Author.Length > 0 ? t.Author : "unknown")}", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis });
            var card = new RadioButton
            {
                Style = (Style)FindResource("ThemeCard"), GroupName = "theme", Width = 214, Margin = new Thickness(0, 0, 10, 10),
                IsChecked = t.Id == ((_pick as LightingTheme)?.Id ?? activeId), ToolTip = t.Description.Length > 0 ? t.Description : null,
                Content = new StackPanel { Children = { strip, new TextBlock { Text = t.Name, Style = (Style)FindResource("ItemTitle") }, meta } },
            };
            System.Windows.Automation.AutomationProperties.SetName(card, t.Name);
            System.Windows.Automation.AutomationProperties.SetHelpText(card, $"{t.Description} {(t.Id == activeId ? "Active now." : "Click to preview it on the picture, then apply it.")}");
            card.Checked += (_, _) => Preview(t.Id == Module.EffectiveTheme?.Id ? null : t);
            void Hover(bool on)
            {
                if (on) _hoverStrip = (t, strip);
                else if (_hoverStrip?.Strip == strip) { _hoverStrip = null; strip.Render(t, StillTime, Module.SensorFor(t)); }
            }
            card.MouseEnter += (_, _) => Hover(true);
            card.MouseLeave += (_, _) => Hover(card.IsKeyboardFocusWithin);
            card.IsKeyboardFocusWithinChanged += (_, e) => Hover((bool)e.NewValue || card.IsMouseOver);
            Gallery.Children.Add(card);
        }
        foreach (var p in Module.Library.Problems)
            Gallery.Children.Add(new TextBlock { Text = $"Skipped {p}", Style = (Style)FindResource("WarnHint"), Width = 600, Margin = new Thickness(0, 0, 0, 6) });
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
        _shownActive = Module.ActiveTheme?.Id;
        var t = PickedTheme ?? Module.EffectiveTheme;
        bool preview = _pick is not null;
        PreviewButtons.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        ActiveName.Text = _pick is EffectInfo e ? e.Name : t?.Name ?? "No theme";
        ActiveDescription.Text = preview
            ? Module.LightsOn ? "Only on this picture so far. Apply it to light your devices with it." : "Only on this picture so far. Your lights are off, so once applied it shows when you turn them on."
            : t is null ? "Pick a theme below." : t.Description;
        ActiveDescription.ToolTip = ActiveDescription.Text;
        ActiveName.ToolTip = t == null ? null : t.ResolvedLayers.Count > 0
            ? $"{t.ResolvedLayers.Count} layers · brightness {t.Brightness:P0}"
            : $"{Effects.Find(t.Effect)?.Name} · speed {t.Speed:P0} · {(Effects.Find(t.Effect)?.IntensityMeaning ?? "intensity").ToLowerInvariant()} {t.Intensity:P0} · brightness {t.Brightness:P0}";
        var needsSensor = t?.Sensor != null;
        SensorNote.Visibility = needsSensor ? Visibility.Visible : Visibility.Collapsed;
        SensorNote.Text = !needsSensor ? "" : _app.Monitoring.IsRunning
            ? $"Follows {t!.Sensor}: {t.SensorMin:0} → {t.SensorMax:0}."
            : $"Follows {t!.Sensor}, but Monitors is off in Settings → Features, so there's no reading.";
    }

    void DeleteTheme(LightingTheme t)
    {
        if (MessageBox.Show(Window.GetWindow(this), $"Delete the theme \"{t.Name}\"?", "OBSO HW Assistant", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if ((_pick as LightingTheme)?.Id == t.Id) Preview(null);
        try { Module.Library.Delete(t.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowStatus(Reason(ex), error: true); }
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
        var window = new ThemeCatalogWindow(Module.Library, () => { BuildGallery(); BuildPresets(); }) { Owner = Window.GetWindow(this) };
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
        BuildPresets();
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
        ThemeStatus.Foreground = (Brush)FindResource(error ? "DangerText" : "Text2");
        ThemeStatus.Visibility = Visibility.Visible;
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        // Created like any other elevated write: never through a link in the folder path
        try { Obso.HwAssistant.Sdk.IO.SafeFile.CreateDirectory(Services.AppSettings.Root, ThemeLibrary.Folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowStatus(Reason(ex), error: true); return; }
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { ThemeLibrary.Folder }, UseShellExecute = false });
    }

    async void Rescan_Click(object sender, RoutedEventArgs e) => await Module.RescanAsync();

    static string Where(FoundDevice d) => d.Device.Id.Bus switch
    {
        Obso.HwAssistant.Sdk.Devices.Bus.Smbus => "on the motherboard's SMBus",
        Obso.HwAssistant.Sdk.Devices.Bus.Pci => $"PCI {d.Device.Id.VendorId:X4}:{d.Device.Id.ProductId:X4} ({d.Device.Subsystem})",
        _ => $"USB {d.Device.Id.VendorId:X4}:{d.Device.Id.ProductId:X4}",
    };

    async void CopyReport_Click(object sender, RoutedEventArgs e) => await CopyReportAsync(sender as UIElement);

    /// <summary>Builds the report off the UI thread (HID enumeration and NVAPI can take a moment), then copies it here.</summary>
    async Task CopyReportAsync(UIElement? button)
    {
        if (button is not null) button.IsEnabled = false;
        try
        {
            var text = await Module.HardwareReportTextAsync();
            Clipboard.SetText(text); // back on the UI thread: the clipboard needs it
            ShowStatus("Hardware report copied. It lists device ids, names and report sizes only: no serial numbers, user or PC names.", error: false);
        }
        catch (Exception ex) { ShowStatus($"Couldn't copy: {ex.Message}", error: true); }
        finally
        {
            if (button is not null) button.IsEnabled = true;
        }
    }

    async void RequestDevice_Click(object sender, RoutedEventArgs e)
    {
        await CopyReportAsync(sender as UIElement);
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
            System.Windows.Automation.AutomationProperties.SetName(remove, $"Remove {key}.exe");
            remove.Click += (_, _) => { Module.SetGameTheme(key, null); BuildGames(); };
            var pick = new ComboBox { Width = 220, ItemsSource = themes, DisplayMemberPath = nameof(LightingTheme.Name), SelectedItem = themes.FirstOrDefault(t => t.Id == themeId), VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(pick, $"Theme for {key}.exe");
            pick.SelectionChanged += (_, _) => { if (pick.SelectedItem is LightingTheme t) { Module.SetGameTheme(key, t.Id); BuildGamesSoon(); } };
            DockPanel.SetDock(remove, Dock.Right);
            DockPanel.SetDock(pick, Dock.Right);
            var name = new TextBlock { Text = key + ".exe", FontSize = (double)FindResource("FontItem"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = key + ".exe" };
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
            GameNow.Text = "Type the game's exe name first, e.g. eldenring.exe.";
            AddGameExe.Focus();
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
        PowerButton.IsChecked = !s.LightsOff;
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
        DimPercentText.Text = $"{(int)Math.Round(DimPercent.Value)} % brightness";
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
        Module.DarkSettingsChanged();
    }

    bool? _shownLightsOn;

    /// <summary>Every tick and settings change: the tray or a hotkey may have changed the theme or switched the lights.</summary>
    void OnAppChanged()
    {
        if (PowerButton.IsChecked != Module.LightsOn) PowerButton.IsChecked = Module.LightsOn;
        if (_shownLightsOn != Module.LightsOn) { _shownLightsOn = Module.LightsOn; UpdateActive(); }
        if (_shownActive != Module.ActiveTheme?.Id) BuildGallery();
        if (_shownGame != _app.Game?.Exe || _shownGameTheme != Module.GameTheme?.Id) BuildGames();
        UpdateDimStatus();
        EffectsAppChanged();
    }

    /// <summary>A small per-device brightness slider with its percentage, for a device card.</summary>
    StackPanel BrightnessSlider(FoundDevice d)
    {
        int now = Module.BrightnessOf(d);
        var text = new TextBlock { Text = $"{now} %", Style = (Style)FindResource("Hint"), Width = 38, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        var slider = new Slider
        {
            Minimum = 0, Maximum = 100, Value = now, Width = 200, VerticalAlignment = VerticalAlignment.Center,
            SmallChange = 5, LargeChange = 10, TickFrequency = 5, IsSnapToTickEnabled = true,
            ToolTip = "Brightness of this device, on top of the theme's own",
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, $"Brightness of {d.Entry.Vendor} {d.Entry.Product}");
        slider.ValueChanged += (_, e) =>
        {
            int p = (int)Math.Round(e.NewValue);
            text.Text = $"{p} %";
            Module.SetBrightness(d, p);
        };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0),
            Children = { new TextBlock { Text = "Brightness", Style = (Style)FindResource("Hint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, slider, text },
        };
    }

    /// <summary>
    /// For zones that light whatever is plugged into them (ARGB headers, strip adapters): what that is,
    /// which the hardware can't tell, so the picture shows the right part. Null for other devices.
    /// </summary>
    Grid? ConnectedRows(FoundDevice d)
    {
        var zones = Module.OpenDevice(d)?.Zones.Where(z => PcScene.CanChoose(d.Entry.Kind, z.Name)).ToList();
        if (zones is not { Count: > 0 }) return null;
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var choices = new List<(string Text, ConnectedPart? Part)> { ("Not sure (best guess)", null), ("CPU cooler", new(ConnectedKind.Cooler)) };
        for (int n = 1; n <= ConnectedPart.MaxFans; n++) choices.Add((n == 1 ? "1 fan" : $"{n} fans", new(ConnectedKind.Fans, n)));
        choices.Add(("Light strip", new(ConnectedKind.Strip)));
        choices.Add(("Nothing", new(ConnectedKind.Nothing)));
        foreach (var zone in zones)
        {
            var now = Module.ConnectedTo(d.Entry, zone.Name);
            var pick = new ComboBox
            {
                Width = 190, Margin = new Thickness(0, 0, 0, 4), ItemsSource = choices.Select(c => c.Text).ToList(),
                SelectedIndex = Math.Max(0, choices.FindIndex(c => c.Part == now)),
                ToolTip = "What is plugged in here, so the picture shows the right part. It doesn't change the lights.",
            };
            System.Windows.Automation.AutomationProperties.SetName(pick, $"Connected to {zone.Name}");
            pick.SelectionChanged += (_, _) =>
            {
                if (pick.SelectedIndex < 0) return;
                Module.SetConnected(d.Entry, zone.Name, choices[pick.SelectedIndex].Part);
                BuildStage();
            };
            var label = new TextBlock { Text = $"Connected to {zone.Name}", Style = (Style)FindResource("Hint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 4) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(label, grid.RowDefinitions.Count - 1);
            Grid.SetRow(pick, grid.RowDefinitions.Count - 1);
            Grid.SetColumn(pick, 1);
            grid.Children.Add(label);
            grid.Children.Add(pick);
        }
        return grid;
    }

    void OnDevicesChanged() => Dispatcher.BeginInvoke(() => { BuildDevices(); BuildStage(); });

    Border EmptyState(string title, string text) => new()
    {
        Style = (Style)FindResource("EmptyState"), Margin = new Thickness(0, 0, 0, 10),
        Child = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = title, Style = (Style)FindResource("ItemTitle") },
                new TextBlock { Text = text, Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 2, 0, 0) },
            },
        },
    };

    /// <summary>
    /// For a keyboard with a key layout: which layout it uses ("Calibrated on this PC" with "Reset to
    /// built-in") and "Calibrate keys…" (#60), which needs the keyboard lit by OBSO. Null for other devices.
    /// </summary>
    WrapPanel? KeyLayoutRow(FoundDevice d)
    {
        if (d.Entry.Kind != DeviceKind.Keyboard || DeviceScanner.BuiltInLayoutFor(d.Entry) is not { } shipped) return null;
        var chosen = LightingModule.LayoutOf(d);
        var panel = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var device = d;
        var label = chosen.IsOverride ? "Key layout: calibrated on this PC"
            : shipped.Verified ? "Key layout: built-in" : "Key layout: built-in, not yet checked on this keyboard";
        var state = new TextBlock { Text = label, Style = (Style)FindResource("Hint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        if (chosen.Problem is { } problem) state.ToolTip = problem;
        panel.Children.Add(state);
        var lit = Module.CalibratableDevice(d) is not null;
        var calibrate = new Button
        {
            Content = "Calibrate keys…", Style = (Style)FindResource("LinkButton"), FontSize = (double)FindResource("FontCaption"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), IsEnabled = lit,
            ToolTip = lit ? "Light one LED at a time and press the key that lights up, to check which key each LED belongs to."
                          : "Switch the keyboard on (lit by OBSO) to calibrate its keys.",
        };
        ToolTipService.SetShowOnDisabled(calibrate, true);
        System.Windows.Automation.AutomationProperties.SetName(calibrate, $"Calibrate the keys of {d.Entry.Vendor} {d.Entry.Product}");
        calibrate.Click += (_, _) => KeyCalibrationWindow.Show(Module, device, this);
        panel.Children.Add(calibrate);
        if (chosen.IsOverride)
        {
            var reset = new Button
            {
                Content = "Reset to built-in", Style = (Style)FindResource("DangerLink"), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Delete the layout calibrated on this PC and use the one that ships with OBSO.",
            };
            reset.Click += (_, _) =>
            {
                if (MessageBox.Show(Window.GetWindow(this), "Use the built-in key layout again? The layout calibrated on this PC is deleted.", "OBSO HW Assistant",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                try { Module.ResetLayout(device); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    MessageBox.Show(Window.GetWindow(this), $"Couldn't remove the calibrated layout: {e.Message}", "OBSO HW Assistant", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            panel.Children.Add(reset);
        }
        return panel;
    }

    readonly Dictionary<string, Border> _deviceCards = new(StringComparer.Ordinal);

    /// <summary>What a device is, in plain words, and an icon for it (Segoe Fluent Icons / MDL2 Assets).</summary>
    static (string Name, string Glyph) KindOf(DeviceKind kind) => kind switch
    {
        DeviceKind.Keyboard => ("Keyboard", "\uE765"),
        DeviceKind.Mouse => ("Mouse", "\uE962"),
        DeviceKind.Headset => ("Headset", "\uE7F6"),
        DeviceKind.Gpu => ("Graphics card", "\uE950"),
        DeviceKind.Motherboard => ("Motherboard lights and headers", "\uE950"),
        DeviceKind.Memory => ("Memory", "\uE964"),
        DeviceKind.FanHub => ("Fans", "\uE9CA"),
        DeviceKind.LedStrip => ("Light strip", "\uE781"),
        DeviceKind.Cooler => ("CPU cooler", "\uE9CA"),
        DeviceKind.Mousepad => ("Mousepad", "\uE962"),
        DeviceKind.Monitor => ("Monitor", "\uE7F4"),
        DeviceKind.Speaker => ("Speakers", "\uE7F5"),
        _ => ("Other", "\uE772"),
    };

    void BuildDevices()
    {
        DeviceList.Children.Clear();
        _deviceCards.Clear();
        int litCount = Module.Devices.Count(d => Module.StateOf(d, out _) == DeviceState.Lit);
        bool attention = Module.ScanError is not null || Module.Devices.Any(d => Module.StateOf(d, out _) is DeviceState.Blocked or DeviceState.Failed);
        DevicesTab.Content = Module.Devices.Count == 0 ? "Devices" : $"Devices  {litCount}/{Module.Devices.Count}{(attention ? "  ⚠" : "")}";
        DevicesTab.ToolTip = Module.Devices.Count == 0 ? null : $"{litCount} of {Module.Devices.Count} lit by OBSO{(attention ? "; one needs attention" : "")}";
        if (Module.ScanError is { } err)
            DeviceList.Children.Add(EmptyState("Couldn't list devices", $"{err}. Click Rescan to try again."));
        else if (Module.Devices.Count == 0)
            DeviceList.Children.Add(EmptyState("No lighting devices found", !Environment.IsPrivilegedProcess
                ? "Motherboard, memory and graphics card lighting can only be found while OBSO HW Assistant runs as administrator. Restart it and accept the Windows prompt."
                : "Only devices OBSO HW Assistant knows are listed (see the README). Copy a hardware report and request yours below; it lists device ids only."));
        if (Module.Conflicts.Count > 0)
        {
            var banner = new StackPanel();
            var conflicts = Module.Conflicts;
            var title = conflicts.Count == 1 ? $"{conflicts[0].Name} is running and controls RGB devices" : $"{conflicts.Count} other RGB programs are running";
            banner.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("BannerTitle"), Foreground = (Brush)FindResource("WarnText") });
            banner.Children.Add(new TextBlock { Text = "Two programs writing to the same device make it flicker, so OBSO HW Assistant leaves a device alone while another program controls it. To light it here instead:", Style = (Style)FindResource("Hint"), Foreground = (Brush)FindResource("Text2"), Margin = new Thickness(0, 2, 0, 6) });
            foreach (var c in conflicts)
            {
                var held = Module.DevicesHeldBy(c);
                var which = held.Count == 0 ? "none of the devices OBSO can light here"
                    : string.Join(", ", held.Select(d => $"{d.Entry.Vendor} {d.Entry.Product}").Distinct());
                var head = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                if (c.CanTakeOver)
                {
                    var app = c;
                    var take = new Button
                    {
                        Content = "Take over…", Style = (Style)FindResource("GhostButton"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0),
                        ToolTip = $"Stop {c.Name}'s lighting parts so OBSO can light these devices. Shows exactly what happens first; you can hand back any time.",
                    };
                    System.Windows.Automation.AutomationProperties.SetName(take, $"Take over from {c.Name}");
                    take.Click += async (_, _) => { take.IsEnabled = false; try { await TakeoverDialog.TakeOverAsync(_app, app, this); } finally { take.IsEnabled = true; } };
                    DockPanel.SetDock(take, Dock.Right);
                    head.Children.Add(take);
                }
                head.Children.Add(new TextBlock { Text = $"{c.Name} (controls {which})", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                banner.Children.Add(head);
                banner.Children.Add(new TextBlock { Text = c.Advice, Style = (Style)FindResource("Hint"), Foreground = (Brush)FindResource("Text2") });
            }
            banner.Children.Add(new TextBlock { Text = "Once it's closed, its devices are picked up within about 15 seconds, or click Rescan.", Style = (Style)FindResource("Hint"), Foreground = (Brush)FindResource("Text2"), Margin = new Thickness(0, 8, 0, 0) });
            DeviceList.Children.Add(new Border { Style = (Style)FindResource("WarnBanner"), Margin = new Thickness(0, 0, 0, 14), Child = banner });
        }
        if (Module.DevicesHeldByDynamicLighting() is { Count: > 0 } lamp)
        {
            var off = new Button { Content = "Turn off for OBSO…", Style = (Style)FindResource("GhostButton"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            off.Click += async (_, _) => { off.IsEnabled = false; try { await TakeoverDialog.TurnOffDynamicLightingAsync(_app, this); } finally { off.IsEnabled = true; } };
            DockPanel.SetDock(off, Dock.Right);
            var names = string.Join(", ", lamp.Select(d => $"{d.Entry.Vendor} {d.Entry.Product}").Distinct());
            DeviceList.Children.Add(new Border
            {
                Style = (Style)FindResource("WarnBanner"), Margin = new Thickness(0, 0, 0, 14),
                Child = new DockPanel
                {
                    Children =
                    {
                        off,
                        new StackPanel
                        {
                            Children =
                            {
                                new TextBlock { Text = "Windows Dynamic Lighting is on", Style = (Style)FindResource("BannerTitle"), Foreground = (Brush)FindResource("WarnText") },
                                new TextBlock { Text = $"Windows itself lights {names}, so OBSO HW Assistant leaves {(lamp.Count == 1 ? "it" : "them")} alone. Turn off \"Use Dynamic Lighting on my devices\" (Settings → Personalisation → Dynamic Lighting), or let OBSO do it.", Style = (Style)FindResource("Hint"), Foreground = (Brush)FindResource("Text2") },
                            },
                        },
                    },
                },
            });
        }
        foreach (var r in _app.Takeover.Active)
        {
            var name = r.App;
            var shown = r.DisplayName;
            var back = new Button { Content = "Hand back", Style = (Style)FindResource("LinkButton"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(back, $"Hand back to {shown}");
            back.Click += async (_, _) => { back.IsEnabled = false; try { await TakeoverDialog.HandBackAsync(_app, name, this); } finally { back.IsEnabled = true; } };
            DeviceList.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10),
                Children =
                {
                    new TextBlock { Text = r.IsDynamicLighting ? "OBSO has turned off Windows Dynamic Lighting ·" : $"OBSO has taken over from {shown} ·", Style = (Style)FindResource("Hint"), VerticalAlignment = VerticalAlignment.Center },
                    back,
                },
            });
        }
        foreach (var d in Module.Devices)
        {
            var state = Module.StateOf(d, out var detail);
            if (state == DeviceState.Blocked && Module.Conflicts.Count > 0)
            {
                // The banner above already has the steps: one short line per row instead of repeating them
                var holders = Module.Conflicts.Where(c => Module.DevicesHeldBy(c).Contains(d)).Select(c => c.Name).ToList();
                if (Module.DynamicLightingControls(d.Entry)) holders.Add("Windows Dynamic Lighting");
                if (holders.Count > 0) detail = $"{string.Join(" and ", holders)} {(holders.Count == 1 ? "controls" : "control")} this device. How to free it is in the note above.";
            }
            var (label, bg, fg, tip) = state switch
            {
                DeviceState.Lit => ("LIT", "OkBg", "OkText", "Lit by OBSO HW Assistant with the active theme."),
                DeviceState.Blocked => ("IN USE ELSEWHERE", "WarnChipBg", "WarnText", "Another RGB program controls this device. See above for how to free it."),
                DeviceState.Failed => ("ERROR", "ErrorBg", "ErrorText", "OBSO HW Assistant couldn't light this device. Details are next to its name."),
                DeviceState.Off => ("OFF", "NeutralBg", "NeutralText", "Not lit by OBSO HW Assistant. Switch it on to light it here."),
                _ => ("DRIVER PLANNED", "InfoBg", "InfoText", "Recognised, but OBSO HW Assistant can't light it yet: its driver is planned."),
            };
            var chip = new Border
            {
                Style = (Style)FindResource("StatusChip"), Background = (Brush)FindResource(bg), ToolTip = tip,
                Child = new TextBlock { Style = (Style)FindResource("ChipText"), Text = label, Foreground = (Brush)FindResource(fg) },
            };
            var kind = KindOf(d.Entry.Kind);
            var fullName = $"{d.Entry.Vendor} {d.Entry.Product}";
            chip.Margin = new Thickness(10, 0, 0, 0);
            chip.VerticalAlignment = VerticalAlignment.Center;
            var heading = new DockPanel { LastChildFill = false, Children = { new TextBlock { Text = fullName, Style = (Style)FindResource("ItemTitle"), VerticalAlignment = VerticalAlignment.Center }, chip } };
            var text = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    heading,
                    new TextBlock { Text = state == DeviceState.Lit ? kind.Name : $"{kind.Name} · {detail}", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), ToolTip = Where(d) },
                },
            };
            var row = new DockPanel();
            if (Module.HasDriver(d))
            {
                var device = d;
                var toggle = new CheckBox
                {
                    Style = (Style)FindResource("Toggle"), IsChecked = Module.IsEnabled(d), VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(16, 0, 0, 0), ToolTip = "On: OBSO HW Assistant lights this device. Off: it's left alone.",
                };
                System.Windows.Automation.AutomationProperties.SetName(toggle, $"Light {fullName} with OBSO HW Assistant");
                toggle.Click += (_, _) => Module.SetEnabled(device, toggle.IsChecked == true);
                DockPanel.SetDock(toggle, Dock.Right);
                row.Children.Add(toggle);
                if (Module.IsEnabled(d)) text.Children.Add(BrightnessSlider(d));
            }
            if (KeyLayoutRow(d) is { } keys) text.Children.Add(keys);
            if (ConnectedRows(d) is { } connected) text.Children.Add(connected);
            var icon = new TextBlock
            {
                Text = kind.Glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 22, Width = 30,
                Foreground = (Brush)FindResource(state == DeviceState.Lit ? "Text" : "Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 14, 0),
            };
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(text);
            var card = new Border
            {
                Background = (Brush)FindResource("Card"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 16, 12), Margin = new Thickness(0, 0, 0, 8), Child = row,
            };
            var id = d.Entry.Id;
            card.MouseEnter += (_, _) => Stage.Highlight = _stageIndex.GetValueOrDefault(id, -1);
            card.MouseLeave += (_, _) => Stage.Highlight = -1;
            _deviceCards[id] = card;
            DeviceList.Children.Add(card);
        }
    }
}
