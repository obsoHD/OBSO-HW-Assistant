using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ObsoHwAssistant.Controls;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Modules.Monitoring;

public partial class MonitorsPage : UserControl
{
    const int MaxPickerRows = 120;

    readonly AppController _app;
    readonly HistoryChart[] _charts;
    readonly List<(MonitorTile Tile, TextBlock Value)> _tileViews = [];
    int _rangeMin = 15;
    bool _editing;
    int _catalogCount = -1;
    Dictionary<string, SensorInfo> _byId = [];

    static Brush B(string hex) { var b = (Brush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
    static readonly Brush CpuBrush = B("#3987e5"), GpuBrush = B("#d95926");

    MonitoringModule Mon => _app.Monitoring;
    List<MonitorTile> TileSettings => _app.Settings.Monitoring.Tiles;

    public MonitorsPage(AppController app)
    {
        _app = app;
        InitializeComponent();
        _charts = [ChartTemp, ChartPower, ChartFan];
        ChartTemp.Title = "Temperature"; ChartTemp.Unit = "°C"; ChartTemp.MinSpan = 10; ChartTemp.HoverFormat = "0.0";
        ChartTemp.Series = [new("CPU", CpuBrush, s => s.CpuTemp), new("GPU", GpuBrush, s => s.GpuTemp)];
        ChartPower.Title = "CPU power"; ChartPower.Unit = "W"; ChartPower.MinSpan = 20;
        ChartPower.Series = [new("CPU", CpuBrush, s => s.CpuPower)];
        ChartFan.Title = "Fastest fan"; ChartFan.Unit = "RPM"; ChartFan.MinSpan = 300;
        ChartFan.Series = [new("Fan", CpuBrush, s => s.FanMax)];
        foreach (var c in _charts) c.HoverChanged += i => { foreach (var x in _charts) x.SetHover(i); };

        // Only refresh while visible: a hidden page costs nothing
        Loaded += (_, _) => { _app.Changed += Refresh; BuildTiles(); Refresh(); };
        Unloaded += (_, _) => _app.Changed -= Refresh;
    }

    void Refresh()
    {
        if (_catalogCount != Mon.Catalog.Count)
        {
            _catalogCount = Mon.Catalog.Count;
            _byId = Mon.Catalog.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
            if (Picker.IsVisible) BuildPicker();
        }
        var values = Mon.Last?.Values;
        foreach (var (tile, text) in _tileViews)
        {
            var unit = _byId.TryGetValue(tile.SensorId, out var info) ? info.Unit : "";
            text.Text = values != null && values.TryGetValue(tile.SensorId, out var v) ? SensorHub.Format(v, unit) : "–";
        }
        SensorWarning.Visibility = Mon.SensorError != null ? Visibility.Visible : Visibility.Collapsed;
        SensorWarning.Text = $"Sensors unavailable: {Mon.SensorError}. The app needs to run as administrator, with the PawnIO driver installed.";

        int points = _rangeMin * 60 / AppController.SampleSeconds;
        var h = Mon.History;
        var window = h.Count <= points ? h.ToList() : h.GetRange(h.Count - points, points);
        foreach (var chart in _charts) chart.SetData(window, points);
    }

    // ── Tiles ──
    void BuildTiles()
    {
        Tiles.Children.Clear();
        _tileViews.Clear();
        for (int i = 0; i < TileSettings.Count; i++)
        {
            var tile = TileSettings[i];
            int index = i;
            var value = new TextBlock { Text = "–", FontSize = 28, FontWeight = FontWeights.SemiBold, FontFamily = (FontFamily)FindResource("DisplayFont"), Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            var panel = new StackPanel();
            if (_editing)
            {
                var label = new TextBox { Text = tile.Label, Margin = new Thickness(0, 0, 0, 2) };
                label.TextChanged += (_, _) => { tile.Label = label.Text; _app.SettingsEdited(); };
                panel.Children.Add(label);
                panel.Children.Add(value);
                var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
                tools.Children.Add(ToolButton("←", "Move left", () => Move(index, -1), index > 0));
                tools.Children.Add(ToolButton("→", "Move right", () => Move(index, +1), index < TileSettings.Count - 1));
                var remove = new Button { Style = (Style)FindResource("DangerLink"), Content = "Remove", Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                remove.Click += (_, _) => { TileSettings.RemoveAt(index); _app.SettingsEdited(); BuildTiles(); Refresh(); };
                tools.Children.Add(remove);
                panel.Children.Add(tools);
            }
            else
            {
                panel.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(tile.Label) ? Describe(tile.SensorId) : tile.Label, Style = (Style)FindResource("Hint"), TextTrimming = TextTrimming.CharacterEllipsis });
                panel.Children.Add(value);
            }
            Tiles.Children.Add(new Border { Style = (Style)FindResource("CardBorder"), Width = 184, Margin = new Thickness(0, 0, 10, 10), Child = panel, ToolTip = Describe(tile.SensorId) });
            _tileViews.Add((tile, value));
        }
        if (TileSettings.Count == 0)
            Tiles.Children.Add(new TextBlock { Text = "No monitors yet. Use “+ Add monitor” to pin a sensor.", Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 0, 0, 10) });
        ResetButton.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
        EditButton.Content = _editing ? "Done editing" : "Edit tiles";
    }

    Button ToolButton(string text, string tip, Action click, bool enabled)
    {
        var b = new Button { Style = (Style)FindResource("GhostButton"), Content = text, ToolTip = tip, IsEnabled = enabled, Margin = new Thickness(0, 0, 4, 0), Opacity = enabled ? 1 : 0.35 };
        b.Click += (_, _) => click();
        return b;
    }

    void Move(int index, int delta)
    {
        var t = TileSettings[index];
        TileSettings.RemoveAt(index);
        TileSettings.Insert(index + delta, t);
        _app.SettingsEdited();
        BuildTiles();
        Refresh();
    }

    string Describe(string id) => _byId.TryGetValue(id, out var s) ? $"{s.Hardware} · {s.Name}" : id;

    void Edit_Click(object sender, RoutedEventArgs e) { _editing = !_editing; BuildTiles(); Refresh(); }

    void Reset_Click(object sender, RoutedEventArgs e)
    {
        _app.Settings.Monitoring.Tiles = MonitoringSettings.DefaultTiles();
        _app.SettingsEdited();
        BuildTiles();
        Refresh();
    }

    // ── Picker ──
    void Add_Click(object sender, RoutedEventArgs e)
    {
        Picker.Visibility = Visibility.Visible;
        BuildPicker();
        PickerSearch.Focus();
        Picker.BringIntoView();
    }

    void PickerDone_Click(object sender, RoutedEventArgs e) => Picker.Visibility = Visibility.Collapsed;
    void PickerSearch_Changed(object sender, TextChangedEventArgs e) => BuildPicker();

    void BuildPicker()
    {
        var words = PickerSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var values = Mon.Last?.Values;
        var matches = Mon.Catalog
            .GroupBy(s => s.Id).Select(g => g.First())
            .Where(s => words.All(w => $"{s.Hardware} {s.Name} {s.Kind}".Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        PickerList.Children.Clear();
        foreach (var s in matches.Take(MaxPickerRows))
        {
            var now = values != null && values.TryGetValue(s.Id, out var v) ? SensorHub.Format(v, s.Unit) : "–";
            var pinned = TileSettings.Any(t => t.SensorId == s.Id);
            var row = new DockPanel();
            row.Children.Add(new TextBlock { Text = pinned ? "Pinned" : now, Foreground = (Brush)FindResource(pinned ? "Muted" : "Text2"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });
            DockPanel.SetDock(row.Children[0], Dock.Right);
            row.Children.Add(new TextBlock { Inlines = { new System.Windows.Documents.Run(s.Name) { FontWeight = FontWeights.SemiBold }, new System.Windows.Documents.Run($"   {s.Hardware} · {s.Kind}") { Foreground = (Brush)FindResource("Muted") } }, TextTrimming = TextTrimming.CharacterEllipsis });
            var b = new Button { Style = (Style)FindResource("PickRow"), Content = row, IsEnabled = !pinned };
            var info = s;
            b.Click += (_, _) =>
            {
                TileSettings.Add(new MonitorTile { SensorId = info.Id, Label = info.Name });
                _app.SettingsEdited();
                BuildTiles();
                BuildPicker();
                Refresh();
            };
            PickerList.Children.Add(b);
        }
        PickerCount.Text = matches.Count > MaxPickerRows ? $"Showing {MaxPickerRows} of {matches.Count}. Type to narrow down." : $"{matches.Count} sensors";
    }

    void Range_Checked(object sender, RoutedEventArgs e)
    {
        _rangeMin = int.Parse((string)((RadioButton)sender).Tag, System.Globalization.CultureInfo.InvariantCulture);
        if (IsLoaded) Refresh();
    }
}
