using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ObsoHwAssistant.Controls;
using ObsoHwAssistant.Services;
using ObsoHwAssistant.Tray;

namespace ObsoHwAssistant;

public partial class MainWindow : Window
{
    readonly AppController _app;
    readonly HistoryChart[] _charts;
    readonly DispatcherTimer _previewClock;
    int _rangeMin = 15;
    bool _loading;
    DateTime? _previewSince;

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    string? _appNameFor;
    string? _largeUrlShown, _smallUrlShown;

    static Brush B(string hex) { var b = (Brush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
    static readonly Brush CpuBrush = B("#3987e5"), GpuBrush = B("#d95926");
    static readonly Brush[] ModeBrushes = [B("#5CA8FF"), B("#40D68C"), B("#FF9640")];

    public MainWindow(AppController app)
    {
        _app = app;
        InitializeComponent();
        _charts = [ChartTemp, ChartPower, ChartFan];

        var appIcon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico"));
        Icon = appIcon;
        LogoImage.Source = new IconBitmapDecoder(new Uri("pack://application:,,,/Assets/app.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad)
            .Frames.OrderByDescending(f => f.PixelWidth).First();

        ChartTemp.Title = "Temperature"; ChartTemp.Unit = "°C"; ChartTemp.MinSpan = 10; ChartTemp.HoverFormat = "0.0";
        ChartTemp.Series = [new("CPU", CpuBrush, s => s.CpuTemp), new("GPU", GpuBrush, s => s.GpuTemp)];
        ChartPower.Title = "CPU power"; ChartPower.Unit = "W"; ChartPower.MinSpan = 20;
        ChartPower.Series = [new("CPU", CpuBrush, s => s.CpuPower)];
        ChartFan.Title = "Fastest fan"; ChartFan.Unit = "RPM"; ChartFan.MinSpan = 300;
        ChartFan.Series = [new("Fan", CpuBrush, s => s.FanMax)];
        foreach (var c in _charts) c.HoverChanged += i => { foreach (var x in _charts) x.SetHover(i); };

        LoadSettingsIntoControls();
        BuildStatusList();
        LoadEditor();
        _previewClock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdatePreviewTime(), Dispatcher);
        _previewClock.Start();
        _app.Changed += Refresh;
        _app.Discord.StatusChanged += OnDiscordStatus;
        Closed += (_, _) => { _app.Changed -= Refresh; _app.Discord.StatusChanged -= OnDiscordStatus; _previewClock.Stop(); };
        Refresh();
        _ = Task.Run(() => StartupTask.IsEnabled()).ContinueWith(t => { _loading = true; SetStartup.IsChecked = t.Result; _loading = false; }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // ── Window chrome: dark title bar matching the sidebar ──
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1, caption = 0x00191A1A, text = 0x00FFFFFF;
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);     // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(hwnd, 35, ref caption, 4);  // DWMWA_CAPTION_COLOR
        DwmSetWindowAttribute(hwnd, 36, ref text, 4);     // DWMWA_TEXT_COLOR
    }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    public void ShowPage(string page)
    {
        (page.ToLowerInvariant() switch { "discord" => NavDiscord, "settings" => NavSettings, _ => NavOverview }).IsChecked = true;
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageOverview == null) return;
        PageOverview.Visibility = NavOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageDiscord.Visibility = NavDiscord.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Live refresh ──
    void Refresh()
    {
        var mode = _app.Mode;
        ModeSilent.IsChecked = mode == CpuModeKind.Silent;
        ModeQuiet.IsChecked = mode == CpuModeKind.Quiet;
        ModePower.IsChecked = mode == CpuModeKind.Power;
        SideModeDot.Fill = ModeBrushes[(int)mode];
        SideModeText.Text = PowerModes.NameOf(mode);
        SideGameText.Text = _app.Game != null ? $"Playing {_app.Game.Name}" : "";
        SideGameText.Visibility = _app.Game != null ? Visibility.Visible : Visibility.Collapsed;

        var s = _app.Last;
        TileCpuT.Text = s?.CpuTemp is { } a ? $"{a:0}°" : "–";
        TileCpuW.Text = s?.CpuPower is { } b ? $"{b:0} W" : "–";
        TileCpuL.Text = s?.CpuLoad is { } c ? $"{c:0}%" : "–";
        TileGpuT.Text = s?.GpuTemp is { } d ? $"{d:0}°" : "–";
        TileFan.Text = s?.FanMax is { } f ? $"{f:N0}" : "–";
        SensorWarning.Visibility = _app.SensorError != null ? Visibility.Visible : Visibility.Collapsed;
        SensorWarning.Text = $"Sensors unavailable: {_app.SensorError}";

        AutoStatus.Text = !_app.Settings.AutoGamePower ? "Auto Power for games: off"
            : _app.Game != null ? $"{_app.Game.Name} running — Power mode{(_app.ManualDuringGame ? " (manual override)" : "")}"
            : "Auto Power for games: on · no game running";

        int points = _rangeMin * 60 / AppController.SampleSeconds;
        var h = _app.History;
        var window = h.Count <= points ? h.ToList() : h.GetRange(h.Count - points, points);
        foreach (var chart in _charts) chart.SetData(window, points);

        _loading = true;
        SetAutoGame.IsChecked = _app.Settings.AutoGamePower;
        _loading = false;
        SetRoots.Text = $"Watching {_app.Games.Roots.Count} game folders:\n" + string.Join("\n", _app.Games.Roots);
        SetAbout.Text = $"OBSO HW Assistant {typeof(App).Assembly.GetName().Version?.ToString(3)}\n" +
                        $"Sensors: {(_app.SensorError == null ? "LibreHardwareMonitor (built in)" : _app.SensorError)}\n" +
                        $"Settings: {AppSettings.Folder}";
        UpdatePreview();
    }

    // Keep the page from jumping when a focused control asks to be brought into view
    protected override void OnPreviewGotKeyboardFocus(System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        base.OnPreviewGotKeyboardFocus(e);
        if (e.NewFocus is RadioButton or CheckBox) e.Handled = true;
    }

    void Mode_Click(object sender, RoutedEventArgs e)
    {
        var kind = sender == ModeSilent ? CpuModeKind.Silent : sender == ModeQuiet ? CpuModeKind.Quiet : CpuModeKind.Power;
        _app.SetMode(kind);
    }

    void Range_Checked(object sender, RoutedEventArgs e)
    {
        _rangeMin = int.Parse((string)((RadioButton)sender).Tag);
        if (ChartTemp != null) Refresh();
    }

    // ── Settings page ──
    void Startup_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool want = SetStartup.IsChecked == true;
        if (!StartupTask.SetEnabled(want))
            MessageBox.Show(this, "Couldn't change the Windows startup task.", "OBSO HW Assistant", MessageBoxButton.OK, MessageBoxImage.Warning);
        SetStartup.IsChecked = StartupTask.IsEnabled();
    }

    void Games_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _app.Settings.AutoGamePower = SetAutoGame.IsChecked == true;
        _app.Settings.ExtraGames = SplitList(SetExtra.Text);
        _app.Settings.IgnoreGames = SplitList(SetIgnore.Text);
        _app.SettingsEdited(affectsGames: true);
    }

    static List<string> SplitList(string text) =>
        text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // ── Discord page ──
    void LoadSettingsIntoControls()
    {
        _loading = true;
        var d = _app.Settings.Discord;
        DcEnabled.IsChecked = d.Enabled;
        DcAppId.Text = d.ApplicationId;
        GmShow.IsChecked = d.ShowGames;
        GmArt.IsChecked = d.GameArtwork;
        GmMessage.Text = d.GameMessage;
        SetAutoGame.IsChecked = _app.Settings.AutoGamePower;
        SetExtra.Text = string.Join(", ", _app.Settings.ExtraGames);
        SetIgnore.Text = string.Join(", ", _app.Settings.IgnoreGames);
        DcStatus.Text = _app.Discord.Status;
        _loading = false;
    }

    void DcConnection_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _app.Settings.Discord.Enabled = DcEnabled.IsChecked == true;
        _app.Settings.Discord.ApplicationId = DcAppId.Text.Trim();
        _app.SettingsEdited();
        UpdatePreview();
    }

    void Games_DcChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var d = _app.Settings.Discord;
        d.ShowGames = GmShow.IsChecked == true;
        d.GameArtwork = GmArt.IsChecked == true;
        d.GameMessage = GmMessage.Text;
        _app.SettingsEdited();
        UpdatePreview();
    }

    /// <summary>"My statuses": one row per saved status plus "Show nothing"; the checked row is live.</summary>
    void BuildStatusList()
    {
        var d = _app.Settings.Discord;
        StatusList.Children.Clear();
        foreach (var st in d.Statuses)
        {
            var title = new TextBlock { Text = st.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            var panel = new StackPanel { Children = { title } };
            if (!string.IsNullOrWhiteSpace(st.Message))
                panel.Children.Add(new TextBlock { Text = st.Message, Style = (Style)FindResource("Hint"), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 2, 0, 0) });
            var row = new RadioButton { Style = (Style)FindResource("StatusRow"), GroupName = "status", Content = panel, Tag = st.Id, IsChecked = d.ActiveId == st.Id };
            row.Click += StatusRow_Click;
            StatusList.Children.Add(row);
        }
        var none = new RadioButton
        {
            Style = (Style)FindResource("StatusRow"), GroupName = "status", Tag = null, IsChecked = d.ActiveId == null,
            Content = new TextBlock { Text = "Show nothing (except games)", Foreground = (Brush)FindResource("Text2"), FontSize = 13.5 },
        };
        none.Click += StatusRow_Click;
        StatusList.Children.Add(none);
    }

    void StatusRow_Click(object sender, RoutedEventArgs e)
    {
        _app.SetDiscordStatus((string?)((RadioButton)sender).Tag);
        LoadEditor();
        UpdatePreview();
    }

    void LoadEditor()
    {
        var st = _app.Settings.Discord.Active;
        EditorCard.Visibility = st != null ? Visibility.Visible : Visibility.Collapsed;
        if (st == null) return;
        _loading = true;
        foreach (RadioButton r in EdKind.Children) r.IsChecked = (string)r.Tag == st.Kind.ToString();
        EdVerb.Text = DiscordStatus.Verb(st.Kind);
        EdHeadline.Text = st.Headline;
        EdMessage.Text = st.Message;
        EdElapsed.IsChecked = st.ShowElapsed;
        EdLargeUrl.Text = st.LargeImageUrl; EdLargeText.Text = st.LargeImageText;
        EdSmallUrl.Text = st.SmallImageUrl; EdSmallText.Text = st.SmallImageText;
        EdB1Label.Text = st.Button1Label; EdB1Url.Text = st.Button1Url;
        EdB2Label.Text = st.Button2Label; EdB2Url.Text = st.Button2Url;
        _loading = false;
    }

    void Editor_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _app.Settings.Discord.Active is not { } st) return;
        foreach (RadioButton r in EdKind.Children) if (r.IsChecked == true) st.Kind = Enum.Parse<DiscordActivityKind>((string)r.Tag);
        EdVerb.Text = DiscordStatus.Verb(st.Kind);
        st.Headline = EdHeadline.Text;
        st.Message = EdMessage.Text;
        st.ShowElapsed = EdElapsed.IsChecked == true;
        st.LargeImageUrl = EdLargeUrl.Text.Trim(); st.LargeImageText = EdLargeText.Text;
        st.SmallImageUrl = EdSmallUrl.Text.Trim(); st.SmallImageText = EdSmallText.Text;
        st.Button1Label = EdB1Label.Text; st.Button1Url = EdB1Url.Text.Trim();
        st.Button2Label = EdB2Label.Text; st.Button2Url = EdB2Url.Text.Trim();
        _app.SettingsEdited();
        // Update the row text in place (rebuilding would steal clicks mid-typing)
        foreach (RadioButton row in StatusList.Children)
            if ((string?)row.Tag == st.Id && row.Content is StackPanel { Children: [TextBlock title, ..] } panel)
            {
                title.Text = st.Title;
                if (panel.Children.Count > 1) ((TextBlock)panel.Children[1]).Text = st.Message;
            }
        UpdatePreview();
    }

    void NewStatus_Click(object sender, RoutedEventArgs e)
    {
        var st = new DiscordStatus { Kind = DiscordActivityKind.Playing, Headline = "something new" };
        _app.Settings.Discord.Statuses.Add(st);
        _app.SetDiscordStatus(st.Id);
        BuildStatusList();
        LoadEditor();
        UpdatePreview();
        EdHeadline.Focus();
        EdHeadline.SelectAll();
    }

    void DeleteStatus_Click(object sender, RoutedEventArgs e)
    {
        var d = _app.Settings.Discord;
        if (d.Active is not { } st) return;
        if (MessageBox.Show(this, $"Delete \"{st.Title}\"?", "OBSO HW Assistant", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        d.Statuses.Remove(st);
        _app.SetDiscordStatus(null);
        BuildStatusList();
        LoadEditor();
        UpdatePreview();
    }

    void OpenPortal_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://discord.com/developers/applications") { UseShellExecute = true });

    void OnDiscordStatus() => Dispatcher.BeginInvoke(() => { DcStatus.Text = _app.Discord.Status; UpdatePreview(); });

    /// <summary>Mirrors exactly what DiscordPresence would send right now.</summary>
    void UpdatePreview()
    {
        var d = _app.Settings.Discord;
        var shown = _app.Discord.Describe(d, _app.Game, _app.GameStartedUtc);
        _ = UpdateAppNameAsync(d.ApplicationId.Trim());

        var user = _app.Discord.UserName ?? "You";
        PvUser.Text = user;
        PvInitial.Text = user[..1].ToUpperInvariant();
        PvLine.Text = shown == null ? "" : $"{DiscordStatus.Verb(shown.Kind)} {shown.Headline ?? PvName.Text}";
        PvLine.Visibility = shown == null ? Visibility.Collapsed : Visibility.Visible;

        PvBody.Visibility = shown == null ? Visibility.Collapsed : Visibility.Visible;
        PvEmpty.Visibility = shown == null ? Visibility.Visible : Visibility.Collapsed;
        PvHeader.Text = shown?.Kind switch
        {
            DiscordActivityKind.Listening => "LISTENING TO",
            DiscordActivityKind.Watching => "WATCHING",
            DiscordActivityKind.Competing => "COMPETING IN",
            _ => "PLAYING",
        };
        PvDetails.Text = shown?.Headline ?? "";
        PvState.Text = shown?.Message ?? "";
        PvDetails.Visibility = string.IsNullOrWhiteSpace(PvDetails.Text) ? Visibility.Collapsed : Visibility.Visible;
        PvState.Visibility = string.IsNullOrWhiteSpace(PvState.Text) ? Visibility.Collapsed : Visibility.Visible;
        _previewSince = shown?.Since;
        PvTime.Visibility = _previewSince != null ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreviewTime();

        var large = shown?.LargeImage ?? "";
        if (large != _largeUrlShown)
        {
            _largeUrlShown = large;
            PvLarge.Source = LoadImage(large);
        }
        PvImageWrap.Visibility = string.IsNullOrWhiteSpace(large) ? Visibility.Collapsed : Visibility.Visible;
        var small = shown?.SmallImage ?? "";
        if (small != _smallUrlShown)
        {
            _smallUrlShown = small;
            var img = LoadImage(small);
            PvSmall.ImageSource = img;
            PvSmallWrap.Visibility = img != null ? Visibility.Visible : Visibility.Collapsed;
        }

        PvButtons.Children.Clear();
        if (shown?.Status is { } st)
            foreach (var (label, url) in new[] { (st.Button1Label, st.Button1Url), (st.Button2Label, st.Button2Url) })
                if (!string.IsNullOrWhiteSpace(label) && Uri.TryCreate(url, UriKind.Absolute, out _))
                    PvButtons.Children.Add(new Border
                    {
                        Background = B("#4e5058"), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 6),
                        Child = new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Center, FontSize = 13, FontWeight = FontWeights.SemiBold },
                    });

        PvNote.Text = !d.Enabled ? "Discord status is off — this is what it would show."
            : shown?.IsGame == true ? $"Showing your game because {_app.Game?.Name} is running. Your status comes back when you quit."
            : "";
        PvNote.Visibility = string.IsNullOrEmpty(PvNote.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void UpdatePreviewTime()
    {
        if (_previewSince is not { } since) return;
        var t = DateTime.UtcNow - since;
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        PvTime.Text = (t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss")) + " elapsed";
    }

    async Task UpdateAppNameAsync(string id)
    {
        if (id == _appNameFor) return;
        _appNameFor = id;
        PvName.Text = "Your Discord app";
        if (!ulong.TryParse(id, out _)) return;
        try
        {
            // Public endpoint: returns the application's name without auth
            var json = await Http.GetStringAsync($"https://discord.com/api/v10/applications/{id}/rpc");
            using var doc = JsonDocument.Parse(json);
            if (id == _appNameFor && doc.RootElement.TryGetProperty("name", out var n)) { PvName.Text = n.GetString(); UpdatePreview(); }
        }
        catch { if (id == _appNameFor) PvName.Text = "Unknown app ID"; }
    }
    static BitmapImage? LoadImage(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https") return null;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.UriSource = uri;
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 160;
            img.EndInit();
            return img;
        }
        catch { return null; }
    }

    static BitmapSource ToBitmapSource(System.Drawing.Bitmap bmp)
    {
        using (bmp)
        {
            var h = bmp.GetHbitmap();
            try { return Imaging.CreateBitmapSourceFromHBitmap(h, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); }
            finally { DeleteObject(h); }
        }
    }
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
}
