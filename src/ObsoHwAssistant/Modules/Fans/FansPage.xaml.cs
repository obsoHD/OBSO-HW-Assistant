using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Obso.HwAssistant.Sdk.Fans;

namespace ObsoHwAssistant.Modules.Fans;

/// <summary>
/// One card per fan: live speed and duty, the "OBSO controls" switch and, while on, the source
/// sensor, the curve preset, a small chart and (for Custom) a point editor. Refreshes only while
/// shown, from the module's 1 Hz update.
/// </summary>
public partial class FansPage : UserControl
{
    const double ChartW = 380, ChartH = 150, ChartMinC = 20, ChartMaxC = 100;

    sealed class Row
    {
        public required string Id { get; init; }
        public required System.Windows.Documents.Run Speed { get; init; }
        public required Border Chip { get; init; }
        public required TextBlock ChipText { get; init; }
        public required TextBlock Note { get; init; }
        public Polyline? Line { get; set; }
        public Ellipse? Dot { get; set; }
        public List<FanCurvePoint>? Points { get; set; }
        public double Floor { get; set; } = FanCurve.MinimumDuty;
    }

    readonly AppController _app;
    readonly DispatcherTimer _watchdog;
    readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    string _layoutKey = "";

    FansModule Module => _app.Fans;

    // Status colours come from Theme.xaml, so chips here match the ones in Lighting
    static readonly Brush Green = Res("OkText"), Amber = Res("WarnText"), Red = Res("ErrorText"), Grey = Res("NeutralText");
    static readonly Brush GreenBg = Res("OkBg"), AmberBg = Res("WarnChipBg"), RedBg = Res("ErrorBg"), GreyBg = Res("NeutralBg");
    static readonly Brush ChartBg = Res("Field"), Grid = Res("NeutralBg"), Accent = Res("Accent"), Critical = Res("DangerText");

    static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }

    public FansPage(AppController app)
    {
        _app = app;
        InitializeComponent();
        // Checks the banners even when no tick arrives (a stalled control thread sends none)
        _watchdog = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateBanners(), Dispatcher);
        _watchdog.Stop();
        Loaded += (_, _) =>
        {
            Module.Updated += Refresh;
            Module.SetPageVisible(true); // sampling runs while the page is open
            _layoutKey = "";
            Refresh();
            _watchdog.Start();
        };
        Unloaded += (_, _) =>
        {
            Module.Updated -= Refresh;
            Module.SetPageVisible(false);
            _watchdog.Stop();
        };
    }

    void UpdateBanners()
    {
        UncleanBanner.Visibility = Module.UncleanExit ? Visibility.Visible : Visibility.Collapsed;
        StalledBanner.Visibility = Module.Stalled ? Visibility.Visible : Visibility.Collapsed;
        SessionEndBanner.Visibility = Module.StoppedForSessionEnd ? Visibility.Visible : Visibility.Collapsed;
        MarkerProblem.Text = Module.MarkerError ?? "";
        MarkerProblem.Visibility = Module.MarkerError is null ? Visibility.Collapsed : Visibility.Visible;
    }

    void DismissUnclean_Click(object sender, RoutedEventArgs e)
    {
        Module.DismissUncleanExit();
        _layoutKey = "";
        Refresh();
    }

    /// <summary>Rebuilds the cards when the set of fans or sources changed; otherwise only updates live values.</summary>
    void Refresh()
    {
        var key = string.Join("|", Module.Fans.Select(f => f.Id)) + "#" + string.Join("|", Module.Sources.Select(s => s.Id));
        key += Module.UncleanExit ? "#unclean" : "";
        key += Module.HasReading ? "#read" : "";
        if (key != _layoutKey) { _layoutKey = key; Build(); }
        else UpdateLive();
        UpdateBanners();
    }

    void Build()
    {
        FanList.Children.Clear();
        _rows.Clear();
        var fans = Module.Fans;
        if (Module.SensorError is { } err)
            ShowStatus("Sensors aren't available", $"{err}. Fan control needs the app to run as administrator, with the PawnIO driver installed.");
        else if (fans.Count == 0 && !Module.HasReading)
            ShowStatus("Looking for fans…", "Reading the motherboard sensors takes a few seconds.");
        else if (fans.Count == 0)
            ShowStatus("No fans found", !Environment.IsPrivilegedProcess
                ? "Motherboard fan headers can only be read while OBSO HW Assistant runs as administrator. Restart it and accept the Windows prompt."
                : "Neither the motherboard nor a fan hub reported a fan. Corsair iCUE LINK hub fans appear once the hub is switched on in Lighting.");
        else Status.Visibility = Visibility.Collapsed;
        foreach (var f in fans) FanList.Children.Add(BuildCard(f));
        UpdateLive();
    }

    void ShowStatus(string title, string text)
    {
        StatusTitle.Text = title;
        StatusText.Text = text;
        Status.Visibility = Visibility.Visible;
    }

    Border BuildCard(FanInfo fan)
    {
        var settings = Module.SettingsFor(fan.Id);
        var controlled = settings.Controlled;
        var card = new StackPanel();

        // Header row: name, live values, state chip, switch
        var toggle = new CheckBox
        {
            Style = (Style)FindResource("Toggle"), IsChecked = controlled && !Module.UncleanExit, Content = "OBSO controls",
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0),
            ToolTip = Module.UncleanExit ? "Confirm the warning above first." : "On: this fan follows the curve below. Off: the BIOS or hub runs it on its own curve.",
            IsEnabled = !Module.UncleanExit,
        };
        System.Windows.Automation.AutomationProperties.SetName(toggle, $"OBSO controls {fan.Name}");
        toggle.Click += (_, _) => { Module.SetControlled(fan.Id, toggle.IsChecked == true); _layoutKey = ""; Refresh(); };
        DockPanel.SetDock(toggle, Dock.Right);
        var chipText = new TextBlock { Style = (Style)FindResource("ChipText") };
        var chip = new Border { Style = (Style)FindResource("StatusChip"), Child = chipText };
        DockPanel.SetDock(chip, Dock.Right);
        // Live speed sits under the name, so a long fan name and the controls never fight for the row
        var speed = new System.Windows.Documents.Run();
        var head = new DockPanel();
        head.Children.Add(toggle);
        head.Children.Add(chip);
        head.Children.Add(new StackPanel
        {
            Margin = new Thickness(0, 0, 12, 0),
            Children =
            {
                new TextBlock { Text = fan.Name, Style = (Style)FindResource("ItemTitle"), ToolTip = fan.Name },
                new TextBlock
                {
                    Style = (Style)FindResource("Hint"),
                    Inlines = { new System.Windows.Documents.Run(fan.Where + " · "), speed },
                    ToolTip = fan.Kind == FanKind.Header
                        ? "LibreHardwareMonitor pairs this header with the fan speed sensor of the same number. That match is by position, not confirmed: check that the speed moves when this header's duty changes."
                        : null,
                },
            },
        });
        card.Children.Add(head);

        bool pump = Module.IsPump(fan.Id, fan.Name);
        var pumpBox = new CheckBox
        {
            Content = "This is a pump", IsChecked = pump, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = "Pumps never run below 70 %. Guessed from the header name; correct it if it's wrong.",
        };
        System.Windows.Automation.AutomationProperties.SetName(pumpBox, $"{fan.Name} is a pump");
        pumpBox.Click += (_, _) => { Module.SetPump(fan.Id, pumpBox.IsChecked == true); _layoutKey = ""; Refresh(); };
        card.Children.Add(pumpBox);
        if (controlled && pump)
            card.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Hint"), Foreground = Amber, Margin = new Thickness(0, 6, 0, 0),
                Text = "This is a pump: it never runs below 70 % here. A pump that slows or stops can overheat the CPU within seconds; after switching OBSO on, check that its speed stays where it should.",
            });

        var note = new TextBlock { Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        var row = new Row { Id = fan.Id, Speed = speed, Chip = chip, ChipText = chipText, Note = note };
        _rows[fan.Id] = row;

        if (controlled)
        {
            // Source
            card.Children.Add(new TextBlock { Text = "Follows", Style = (Style)FindResource("Label") });
            var sources = new WrapPanel();
            var known = Module.Sources.ToList();
            if (!known.Any(s => s.Id == settings.Source)) known.Add(new FanSource(settings.Source, $"{settings.Source} (no reading)", null));
            foreach (var s in known)
            {
                var b = new RadioButton
                {
                    Style = (Style)FindResource("SegButton"), GroupName = "src-" + fan.Id, IsChecked = s.Id == settings.Source,
                    Content = s.Celsius is { } c ? $"{s.Name}  {c:0}°" : s.Name,
                };
                var id = s.Id;
                b.Checked += (_, _) => { if (Module.SettingsFor(fan.Id).Source != id) Module.SetSource(fan.Id, id); };
                sources.Children.Add(b);
            }
            var sourceGroup = new Border { Style = (Style)FindResource("SegGroup"), Background = (Brush)FindResource("Field"), Child = sources };
            System.Windows.Automation.AutomationProperties.SetName(sourceGroup, $"Temperature {fan.Name} follows");
            card.Children.Add(sourceGroup);

            // Preset
            card.Children.Add(new TextBlock { Text = "Curve", Style = (Style)FindResource("Label") });
            var presets = new WrapPanel();
            foreach (var p in new[] { FanPreset.Silent, FanPreset.Balanced, FanPreset.Performance, FanPreset.Custom })
            {
                var b = new RadioButton { Style = (Style)FindResource("SegButton"), GroupName = "preset-" + fan.Id, IsChecked = p == settings.Preset, Content = p.ToString() };
                var preset = p;
                b.Checked += (_, _) =>
                {
                    if (Module.SettingsFor(fan.Id).Preset == preset) return;
                    Module.SetPreset(fan.Id, preset);
                    _layoutKey = "";
                    Dispatcher.BeginInvoke(Refresh); // rebuild after this click finishes
                };
                presets.Children.Add(b);
            }
            var presetGroup = new Border { Style = (Style)FindResource("SegGroup"), Background = (Brush)FindResource("Field"), Child = presets, Margin = new Thickness(0, 0, 0, 12) };
            System.Windows.Automation.AutomationProperties.SetName(presetGroup, $"Curve for {fan.Name}");
            card.Children.Add(presetGroup);

            // Chart and editor
            var body = new WrapPanel();
            body.Children.Add(BuildChart(row, Module.CurveFor(fan.Id).Points));
            if (settings.Preset == FanPreset.Custom)
            {
                row.Points = Module.CurveFor(fan.Id).Points.ToList();
                row.Floor = pump ? FanCurve.PumpMinimumDuty : FanCurve.MinimumDuty;
                var editor = new StackPanel { Margin = new Thickness(16, 0, 0, 0), Width = 330 };
                BuildEditor(row, editor);
                body.Children.Add(editor);
            }
            card.Children.Add(body);
        }
        card.Children.Add(note);
        return new Border { Style = (Style)FindResource("CardBorder"), Margin = new Thickness(0, 0, 0, 10), Child = card };
    }

    static double X(double c) => (Math.Clamp(c, ChartMinC, ChartMaxC) - ChartMinC) / (ChartMaxC - ChartMinC) * ChartW;
    static double Y(double duty) => ChartH - Math.Clamp(duty, 0, 100) / 100 * ChartH;

    StackPanel BuildChart(Row row, IReadOnlyList<FanCurvePoint> points)
    {
        var canvas = new Canvas { Width = ChartW, Height = ChartH, ClipToBounds = true };
        System.Windows.Automation.AutomationProperties.SetName(canvas, "Fan curve chart: duty against temperature");
        foreach (var c in new[] { 40.0, 60, 80 })
            canvas.Children.Add(new Line { X1 = X(c), X2 = X(c), Y1 = 0, Y2 = ChartH, Stroke = Grid, StrokeThickness = 1 });
        foreach (var d in new[] { 25.0, 50, 75 })
            canvas.Children.Add(new Line { X1 = 0, X2 = ChartW, Y1 = Y(d), Y2 = Y(d), Stroke = Grid, StrokeThickness = 1 });
        var crit = FanTuning.Default.CriticalCelsius;
        canvas.Children.Add(new Line { X1 = X(crit), X2 = X(crit), Y1 = 0, Y2 = ChartH, Stroke = Critical, StrokeThickness = 1, StrokeDashArray = [4, 3], ToolTip = $"{crit:0} °C: 100 % whatever the curve" });
        row.Line = new Polyline { Stroke = Accent, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
        canvas.Children.Add(row.Line);
        row.Dot = new Ellipse { Width = 9, Height = 9, Fill = Brushes.White, Visibility = Visibility.Collapsed };
        canvas.Children.Add(row.Dot);
        SetLine(row, points);

        var axes = new Grid();
        axes.Children.Add(new Border { Background = ChartBg, CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Child = canvas });
        var labels = new DockPanel { Margin = new Thickness(10, 2, 10, 0) };
        var right = new TextBlock { Text = $"{ChartMaxC:0} °C", Style = (Style)FindResource("Hint") };
        DockPanel.SetDock(right, Dock.Right);
        labels.Children.Add(right);
        labels.Children.Add(new TextBlock { Text = $"{ChartMinC:0} °C · duty 0–100 %", Style = (Style)FindResource("Hint") });
        return new StackPanel { Children = { axes, labels } };
    }

    static void SetLine(Row row, IReadOnlyList<FanCurvePoint> points)
    {
        if (row.Line is null) return;
        var pts = new PointCollection { new(X(ChartMinC), Y(points[0].Duty)) };
        foreach (var p in points) pts.Add(new Point(X(p.Celsius), Y(p.Duty)));
        pts.Add(new Point(X(ChartMaxC), Y(points[^1].Duty)));
        pts.Freeze();
        row.Line.Points = pts;
    }

    void BuildEditor(Row row, StackPanel editor)
    {
        editor.Children.Clear();
        var points = row.Points!;
        editor.Children.Add(new TextBlock { Text = "Points (temperature → duty)", Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 0, 0, 6) });
        for (int i = 0; i < points.Count; i++)
        {
            int index = i;
            var tLabel = new TextBlock { Width = 44, Style = (Style)FindResource("Hint"), VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
            var dLabel = new TextBlock { Width = 40, Style = (Style)FindResource("Hint"), VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
            var temp = new Slider { Minimum = ChartMinC, Maximum = ChartMaxC, Value = points[i].Celsius, Width = 110, IsSnapToTickEnabled = true, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
            var duty = new Slider { Minimum = row.Floor, Maximum = 100, Value = points[i].Duty, Width = 90, IsSnapToTickEnabled = true, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(temp, $"Point {i + 1} temperature");
            System.Windows.Automation.AutomationProperties.SetName(duty, $"Point {i + 1} duty");
            void Labels() { tLabel.Text = $"{temp.Value:0} °C"; dLabel.Text = $"{duty.Value:0} %"; }
            Labels();
            temp.ValueChanged += (_, _) => { Labels(); points[index] = points[index] with { Celsius = temp.Value }; Apply(row); };
            duty.ValueChanged += (_, _) => { Labels(); points[index] = points[index] with { Duty = duty.Value }; Apply(row); };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            line.Children.Add(temp);
            line.Children.Add(tLabel);
            line.Children.Add(new TextBlock { Text = "→", Style = (Style)FindResource("Hint"), Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(duty);
            line.Children.Add(dLabel);
            if (points.Count > FanCurve.MinPoints)
            {
                var remove = new Button { Style = (Style)FindResource("Chip"), Content = "×", Margin = new Thickness(8, 0, 0, 0), ToolTip = "Remove this point", VerticalAlignment = VerticalAlignment.Center };
                System.Windows.Automation.AutomationProperties.SetName(remove, $"Remove point {i + 1}");
                remove.Click += (_, _) => { points.RemoveAt(index); Apply(row); BuildEditor(row, editor); };
                line.Children.Add(remove);
            }
            editor.Children.Add(line);
        }
        if (points.Count < FanCurve.MaxPoints)
        {
            var add = new Button { Style = (Style)FindResource("GhostButton"), Content = "Add point", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
            add.Click += (_, _) =>
            {
                // Halfway into the widest gap, so it doesn't land on an existing point
                var sorted = points.OrderBy(p => p.Celsius).ToList();
                int gap = Enumerable.Range(1, sorted.Count - 1).MaxBy(i => sorted[i].Celsius - sorted[i - 1].Celsius);
                var a = sorted[gap - 1];
                var b = sorted[gap];
                points.Add(new FanCurvePoint(Math.Round((a.Celsius + b.Celsius) / 2), Math.Round((a.Duty + b.Duty) / 2)));
                Apply(row);
                BuildEditor(row, editor);
            };
            editor.Children.Add(add);
        }
    }

    /// <summary>Applies edited custom points, or explains why they can't be used.</summary>
    void Apply(Row row)
    {
        var problem = Module.SetCustom(row.Id, row.Points!);
        if (problem is null)
        {
            SetLine(row, Module.CurveFor(row.Id).Points);
            row.Note.Visibility = Visibility.Collapsed;
        }
        else
        {
            row.Note.Text = $"Not applied: {problem}";
            row.Note.Foreground = Amber;
            row.Note.Visibility = Visibility.Visible;
        }
    }

    void UpdateLive()
    {
        var fans = Module.Fans.ToDictionary(f => f.Id, StringComparer.Ordinal);
        bool paused = Module.Paused;
        foreach (var (id, row) in _rows)
        {
            fans.TryGetValue(id, out var fan);
            var settings = Module.SettingsFor(id);
            var status = Module.StatusOf(id);
            double? duty = status?.Duty ?? fan?.Duty;
            var byPosition = fan?.Kind == FanKind.Header ? " (matched by position)" : "";
            var rpm = fan?.Rpm is { } r ? $"{r.ToString("N0", CultureInfo.CurrentCulture)} RPM{byPosition}" : "no speed";
            row.Speed.Text = duty is { } d ? $"{rpm} · {d:0} %" : rpm;

            string chip;
            Brush fg, bg;
            string? note = null;
            Brush noteBrush = Amber;
            if (!settings.Controlled) (chip, fg, bg) = ("AUTO", Grey, GreyBg);
            else if (paused) (chip, fg, bg) = ("PAUSED", Grey, GreyBg);
            else if (status is null) (chip, fg, bg) = ("STARTING", Grey, GreyBg);
            else if (status.Unsupported)
            {
                (chip, fg, bg) = ("NOT SUPPORTED", Amber, AmberBg);
                note = "Not supported yet (#23): this device can't set fan speeds yet, so the fan stays on its own curve.";
            }
            else if (status.Safety == FanSafety.WaitingForSensor)
            {
                (chip, fg, bg) = ("WAITING FOR SENSOR", Amber, AmberBg);
                note = "No reading from the chosen sensor yet; the fan stays on BIOS/hub control until there is one.";
            }
            else if (status.Safety is FanSafety.NoReading or FanSafety.Stale or FanSafety.Critical)
            {
                (chip, fg, bg) = ("SAFETY 100 %", Red, RedBg);
                note = status.Safety switch
                {
                    FanSafety.Critical => $"{status.Celsius:0} °C reached the {FanTuning.Default.CriticalCelsius:0} °C limit: full speed until it cools down.",
                    FanSafety.Stale => "The sensor stopped updating: full speed until it reports again.",
                    _ => "The sensor isn't reporting: full speed until it does.",
                };
                noteBrush = Red;
            }
            else if (status.Error is { } err)
            {
                (chip, fg, bg) = ("ERROR", Red, RedBg);
                note = $"Couldn't set the speed: {err}. Retrying.";
                noteBrush = Red;
            }
            else (chip, fg, bg) = ("OBSO", Green, GreenBg);

            row.ChipText.Text = chip;
            row.ChipText.Foreground = fg;
            row.Chip.Background = bg;
            if (note is not null) { row.Note.Text = note; row.Note.Foreground = noteBrush; row.Note.Visibility = Visibility.Visible; }
            else if (row.Note.Foreground != Amber || !row.Note.Text.StartsWith("Not applied", StringComparison.Ordinal)) row.Note.Visibility = Visibility.Collapsed;

            if (row.Dot is { } dot)
            {
                if (status?.Celsius is { } c && status.Duty is { } dd)
                {
                    Canvas.SetLeft(dot, X(c) - dot.Width / 2);
                    Canvas.SetTop(dot, Y(dd) - dot.Height / 2);
                    dot.ToolTip = $"{c:0} °C → {dd} %";
                    dot.Visibility = Visibility.Visible;
                }
                else dot.Visibility = Visibility.Collapsed;
            }
        }
    }
}
