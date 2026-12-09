using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Modules.Discord;

public partial class DiscordPage : UserControl
{
    readonly AppController _app;
    readonly DispatcherTimer _previewClock;
    bool _loading;
    DateTime? _previewSince;

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    string? _appNameFor;
    string? _largeUrlShown, _smallUrlShown;

    static Brush B(string hex) { var b = (Brush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }

    DiscordModule Module => _app.Discord;
    DiscordSettings D => _app.Settings.Discord;

    public DiscordPage(AppController app)
    {
        _app = app;
        InitializeComponent();
        _previewClock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdatePreviewTime(), Dispatcher);
        _previewClock.Stop();
        Loaded += (_, _) =>
        {
            LoadSettingsIntoControls();
            BuildStatusList();
            LoadEditor();
            _app.Changed += UpdatePreview;
            Module.Presence.StatusChanged += OnDiscordStatus;
            _previewClock.Start();
            UpdatePreview();
        };
        Unloaded += (_, _) =>
        {
            _app.Changed -= UpdatePreview;
            Module.Presence.StatusChanged -= OnDiscordStatus;
            _previewClock.Stop();
        };
    }

    /// <summary>Below this width the preview moves under the editor, so the editor never gets squeezed.</summary>
    const double TwoColumnWidth = 860;
    bool? _twoColumns;

    void Layout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool two = e.NewSize.Width >= TwoColumnWidth;
        if (_twoColumns == two) return;
        _twoColumns = two;
        GapColumn.Width = new GridLength(two ? 24 : 0);
        PreviewColumn.Width = new GridLength(two ? 330 : 0);
        Grid.SetColumn(Preview, two ? 2 : 0);
        Grid.SetRow(Preview, two ? 0 : 1);
        Preview.Margin = two ? new Thickness(0, 60, 0, 0) : new Thickness(0, 24, 0, 0);
        Preview.MaxWidth = two ? double.PositiveInfinity : 420;
        Preview.HorizontalAlignment = two ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
    }

    void LoadSettingsIntoControls()
    {
        _loading = true;
        DcEnabled.IsChecked = D.Enabled;
        DcAppId.Text = D.ApplicationId;
        GmShow.IsChecked = D.ShowGames;
        GmArt.IsChecked = D.GameArtwork;
        GmMessage.Text = D.GameMessage;
        DcStatus.Text = Module.Presence.Status;
        _loading = false;
    }

    void DcConnection_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        D.Enabled = DcEnabled.IsChecked == true;
        D.ApplicationId = DcAppId.Text.Trim();
        _app.SettingsEdited();
        UpdatePreview();
    }

    void Games_DcChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        D.ShowGames = GmShow.IsChecked == true;
        D.GameArtwork = GmArt.IsChecked == true;
        D.GameMessage = GmMessage.Text;
        _app.SettingsEdited();
        UpdatePreview();
    }

    /// <summary>"My statuses": one row per saved status plus "Show nothing"; the checked row is live.</summary>
    void BuildStatusList()
    {
        StatusList.Children.Clear();
        foreach (var st in D.Statuses)
        {
            var title = new TextBlock { Text = st.Title, Style = (Style)FindResource("ItemTitle") };
            var panel = new StackPanel { Children = { title } };
            if (!string.IsNullOrWhiteSpace(st.Message))
                panel.Children.Add(new TextBlock { Text = st.Message, Style = (Style)FindResource("Hint"), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 2, 0, 0) });
            var row = new RadioButton { Style = (Style)FindResource("StatusRow"), GroupName = "status", Content = panel, Tag = st.Id, IsChecked = D.ActiveId == st.Id };
            System.Windows.Automation.AutomationProperties.SetName(row, st.Title);
            row.Click += StatusRow_Click;
            StatusList.Children.Add(row);
        }
        var none = new RadioButton
        {
            Style = (Style)FindResource("StatusRow"), GroupName = "status", Tag = null, IsChecked = D.ActiveId == null,
            Content = new TextBlock { Text = "Show nothing (except games)", Foreground = (Brush)FindResource("Text2"), FontSize = (double)FindResource("FontBody") },
        };
        System.Windows.Automation.AutomationProperties.SetName(none, "Show nothing (except games)");
        none.Click += StatusRow_Click;
        StatusList.Children.Add(none);
    }

    void StatusRow_Click(object sender, RoutedEventArgs e)
    {
        Module.SetStatus((string?)((RadioButton)sender).Tag);
        LoadEditor();
        UpdatePreview();
    }

    void LoadEditor()
    {
        var st = D.Active;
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
        if (_loading || D.Active is not { } st) return;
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
        D.Statuses.Add(st);
        Module.SetStatus(st.Id);
        BuildStatusList();
        LoadEditor();
        UpdatePreview();
        EdHeadline.Focus();
        EdHeadline.SelectAll();
    }

    void DeleteStatus_Click(object sender, RoutedEventArgs e)
    {
        if (D.Active is not { } st) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Delete \"{st.Title}\"?", "OBSO HW Assistant", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        D.Statuses.Remove(st);
        Module.SetStatus(null);
        BuildStatusList();
        LoadEditor();
        UpdatePreview();
    }

    void OpenPortal_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://discord.com/developers/applications") { UseShellExecute = true });

    void OnDiscordStatus() => Dispatcher.BeginInvoke(() => { DcStatus.Text = Module.Presence.Status; UpdatePreview(); });

    /// <summary>Mirrors exactly what DiscordPresence would send right now.</summary>
    void UpdatePreview()
    {
        var shown = Module.Presence.Describe(D, _app.Game, _app.GameStartedUtc);
        _ = UpdateAppNameAsync(D.ApplicationId.Trim());

        var user = Module.Presence.UserName ?? "You";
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

        PvNote.Text = !D.Enabled ? "Discord status is off — this is what it would show."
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
}
