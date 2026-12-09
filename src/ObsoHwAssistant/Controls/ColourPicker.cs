using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Obso.HwAssistant.Sdk.Lighting;

namespace ObsoHwAssistant.Controls;

/// <summary>
/// A small colour picker in a popup: quick swatches, hue / saturation / brightness sliders over
/// their own gradients, and a #RRGGBB field. Every change is reported at once (so the stage and
/// the lights follow); Escape or a click outside closes it.
/// </summary>
public sealed class ColourPicker
{
    static readonly string[] Quick =
    [
        "#FFFFFF", "#FF2A2A", "#FF7A00", "#FFC400", "#B8FF2A", "#2AFF6A", "#00E5C8", "#2AC8FF",
        "#2A6BFF", "#5A2AFF", "#8B3DFF", "#C83DFF", "#FF3DC8", "#FF3D7A", "#FFB08A", "#000000",
    ];

    readonly Popup _popup = new() { StaysOpen = false, Placement = PlacementMode.Bottom, AllowsTransparency = true };
    readonly Slider _hue, _sat, _val;
    readonly Border _hueBar = new(), _satBar = new(), _valBar = new();
    readonly TextBox _hex = new() { Width = 96 };
    readonly Border _sample = new() { Width = 30, Height = 30, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1) };
    readonly Button _remove;
    bool _loading;

    public event Action<Rgb>? ColourChanged;
    public event Action? RemoveRequested;

    public ColourPicker()
    {
        var app = Application.Current;
        _hue = MakeSlider(0, 360, "Hue");
        _sat = MakeSlider(0, 100, "Saturation");
        _val = MakeSlider(0, 100, "Brightness");
        _sample.BorderBrush = (Brush)app.FindResource("ControlBorder");
        AutomationProperties.SetName(_hex, "Colour as #RRGGBB");
        _hue.ValueChanged += (_, _) => FromSliders();
        _sat.ValueChanged += (_, _) => FromSliders();
        _val.ValueChanged += (_, _) => FromSliders();
        _hex.KeyDown += (_, e) => { if (e.Key == Key.Enter) { FromHex(); e.Handled = true; } };
        _hex.LostKeyboardFocus += (_, _) => FromHex();
        var hueStops = new GradientStopCollection();
        for (int i = 0; i <= 6; i++) hueStops.Add(new GradientStop(PaletteEditor.ToColor(EffectKit.Hsv(i / 6.0, 1, 1)), i / 6.0));
        _hueBar.Background = new LinearGradientBrush(hueStops, 0);

        var quick = new WrapPanel { Width = 8 * 26, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var hex in Quick)
        {
            var c = Rgb.Parse(hex);
            var b = new Button
            {
                Width = 22, Height = 22, Margin = new Thickness(0, 0, 4, 4), Cursor = Cursors.Hand, Background = new SolidColorBrush(PaletteEditor.ToColor(c)),
                Template = SwatchTemplate(), FocusVisualStyle = (Style)app.FindResource("FocusRingTight"), ToolTip = hex,
            };
            AutomationProperties.SetName(b, hex);
            b.Click += (_, _) => Set(c, raise: true);
            quick.Children.Add(b);
        }

        _remove = new Button { Content = "Remove colour", Style = (Style)app.FindResource("DangerLink"), VerticalAlignment = VerticalAlignment.Center };
        _remove.Click += (_, _) => RemoveRequested?.Invoke();
        var done = new Button { Content = "Done", Style = (Style)app.FindResource("GhostButton"), Margin = new Thickness(12, 0, 0, 0) };
        done.Click += (_, _) => Close();
        DockPanel.SetDock(done, Dock.Right);

        var hexLabel = new TextBlock { Text = "Hex", Style = (Style)app.FindResource("Hint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0) };
        var panel = new StackPanel
        {
            Children =
            {
                quick,
                Row("Hue", _hueBar, _hue),
                Row("Saturation", _satBar, _sat),
                Row("Brightness", _valBar, _val),
                new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 10), Children = { _sample, hexLabel, _hex } },
                new DockPanel { Children = { done, _remove } },
            },
        };
        var root = new Border
        {
            Background = (Brush)app.FindResource("Card"), BorderBrush = (Brush)app.FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Child = panel,
        };
        root.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Close(); e.Handled = true; } };
        AutomationProperties.SetName(root, "Colour picker");
        _popup.Child = root;
    }

    FrameworkElement? _anchor;

    /// <summary>Opens under <paramref name="anchor"/> showing <paramref name="colour"/>.</summary>
    public void Open(FrameworkElement anchor, Rgb colour, bool canRemove)
    {
        _anchor = anchor;
        _remove.Visibility = canRemove ? Visibility.Visible : Visibility.Collapsed;
        Set(colour, raise: false);
        _popup.PlacementTarget = anchor;
        _popup.IsOpen = true;
        _hue.Focus();
    }

    public void Close()
    {
        _popup.IsOpen = false;
        _anchor?.Focus();
    }

    static Slider MakeSlider(double min, double max, string name)
    {
        var s = new Slider { Minimum = min, Maximum = max, Width = 200, SmallChange = 1, LargeChange = 10 };
        AutomationProperties.SetName(s, name);
        return s;
    }

    static StackPanel Row(string label, Border bar, Slider slider)
    {
        bar.Height = 6;
        bar.CornerRadius = new CornerRadius(3);
        bar.Width = 200;
        bar.HorizontalAlignment = HorizontalAlignment.Left;
        bar.Margin = new Thickness(0, 2, 0, 2);
        return new StackPanel
        {
            Margin = new Thickness(0, 0, 0, 6),
            Children = { new TextBlock { Text = label, Style = (Style)Application.Current.FindResource("Hint") }, bar, slider },
        };
    }

    void FromSliders()
    {
        if (_loading) return;
        var c = EffectKit.Hsv(_hue.Value / 360, _sat.Value / 100, _val.Value / 100);
        ShowBars(c);
        _hex.Text = c.ToString();
        ColourChanged?.Invoke(c);
    }

    void FromHex()
    {
        if (_loading) return;
        if (Rgb.TryParse(_hex.Text, out var c)) Set(c, raise: true);
    }

    void Set(Rgb c, bool raise)
    {
        _loading = true;
        var (h, s, v) = ToHsv(c);
        _hue.Value = h * 360;
        _sat.Value = s * 100;
        _val.Value = v * 100;
        _hex.Text = c.ToString();
        _loading = false;
        ShowBars(c);
        if (raise) ColourChanged?.Invoke(c);
    }

    void ShowBars(Rgb c)
    {
        _sample.Background = new SolidColorBrush(PaletteEditor.ToColor(c));
        double h = _hue.Value / 360, v = _val.Value / 100, s = _sat.Value / 100;
        _satBar.Background = new LinearGradientBrush(PaletteEditor.ToColor(EffectKit.Hsv(h, 0, v)), PaletteEditor.ToColor(EffectKit.Hsv(h, 1, v)), 0);
        _valBar.Background = new LinearGradientBrush(Colors.Black, PaletteEditor.ToColor(EffectKit.Hsv(h, s, 1)), 0);
    }

    /// <summary>Hue, saturation and value, each 0..1.</summary>
    public static (double H, double S, double V) ToHsv(Rgb c)
    {
        // Which channel is largest is decided on the bytes, so no floating-point equality is needed
        int top = Math.Max(c.R, Math.Max(c.G, c.B)), bottom = Math.Min(c.R, Math.Min(c.G, c.B));
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = top / 255.0, d = (top - bottom) / 255.0;
        double h = 0;
        if (top > bottom)
        {
            if (top == c.R) h = (g - b) / d % 6;
            else if (top == c.G) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h /= 6;
            if (h < 0) h += 1;
        }
        return (h, top == 0 ? 0 : d / max, max);
    }

    static ControlTemplate? _swatchTemplate;

    static ControlTemplate SwatchTemplate()
    {
        if (_swatchTemplate is not null) return _swatchTemplate;
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.BorderBrushProperty, Application.Current.FindResource("ControlBorder"));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        _swatchTemplate = new ControlTemplate(typeof(Button)) { VisualTree = border };
        _swatchTemplate.Seal();
        return _swatchTemplate;
    }
}
