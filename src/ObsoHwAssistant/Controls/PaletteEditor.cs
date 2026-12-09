using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Obso.HwAssistant.Sdk.Lighting;

namespace ObsoHwAssistant.Controls;

/// <summary>
/// A palette as a row of colour swatches with the gradient effects draw from underneath. Click a
/// swatch to edit it (<see cref="ColourPicker"/>), + to add one; Presets borrows a theme's colours,
/// Shuffle makes a fresh harmonious palette. Raises <see cref="Changed"/> on every edit.
/// </summary>
public sealed class PaletteEditor : StackPanel
{
    readonly WrapPanel _swatches = new();
    readonly Border _gradient = new() { Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 8, 0, 0) };
    readonly Button _presets;
    readonly Popup _presetPopup = new() { StaysOpen = false, Placement = PlacementMode.Bottom, AllowsTransparency = true };
    readonly StackPanel _presetList = new();
    readonly ColourPicker _picker = new();
    List<Rgb> _colors = [new Rgb(0x8B, 0x3D, 0xFF)];
    int _editing = -1;

    public PaletteEditor()
    {
        Children.Add(_swatches);
        Children.Add(_gradient);
        _presets = new Button { Content = "Presets ▾", Style = (Style)Application.Current.FindResource("GhostButton"), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Use the colours of one of your themes" };
        var shuffle = new Button { Content = "Shuffle", Style = (Style)Application.Current.FindResource("GhostButton"), ToolTip = "A new random palette with the same number of colours" };
        AutomationProperties.SetName(shuffle, "Shuffle palette");
        _presets.Click += (_, _) => { _presetPopup.PlacementTarget = _presets; _presetPopup.IsOpen = true; (_presetList.Children.OfType<UIElement>().FirstOrDefault())?.Focus(); };
        shuffle.Click += (_, _) => Shuffle();
        Children.Add(new WrapPanel { Margin = new Thickness(0, 10, 0, 0), Children = { _presets, shuffle } });
        _presetPopup.Child = new Border
        {
            Background = (Brush)Application.Current.FindResource("Card"), BorderBrush = (Brush)Application.Current.FindResource("Line"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(6), MaxHeight = 360,
            Child = new ScrollViewer { Content = _presetList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        _picker.ColourChanged += c =>
        {
            if (_editing < 0 || _editing >= _colors.Count) return;
            _colors[_editing] = c;
            Refresh(); Changed?.Invoke();
        };
        _picker.RemoveRequested += () =>
        {
            if (_editing < 0 || _editing >= _colors.Count || _colors.Count <= MinColors) return;
            _colors.RemoveAt(_editing);
            _editing = -1;
            _picker.Close();
            Refresh(); Changed?.Invoke();
        };
        Refresh();
    }

    /// <summary>Raised after any edit.</summary>
    public event Action? Changed;

    public int MinColors { get; set; } = 1;
    public int MaxColors { get; set; } = ThemeFile.MaxColors;

    /// <summary>The colours, first to last. Setting it doesn't raise <see cref="Changed"/>.</summary>
    public IReadOnlyList<Rgb> Colors
    {
        get => _colors;
        set { _colors = value is { Count: > 0 } ? [.. value.Take(ThemeFile.MaxColors)] : [new Rgb(0x8B, 0x3D, 0xFF)]; Refresh(); }
    }

    /// <summary>Palettes offered under Presets (e.g. the built-in themes').</summary>
    public void SetPresets(IReadOnlyList<(string Name, IReadOnlyList<Rgb> Colors)> presets)
    {
        _presetList.Children.Clear();
        foreach (var (name, colors) in presets)
        {
            var row = new Button { Style = (Style)Application.Current.FindResource("PickRow"), Width = 230 };
            row.Content = new DockPanel
            {
                Children =
                {
                    new Border { Width = 70, Height = 10, CornerRadius = new CornerRadius(5), Background = GradientOf(colors), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = name, FontSize = (double)Application.Current.FindResource("FontSmall"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                },
            };
            DockPanel.SetDock(((DockPanel)row.Content).Children[0], Dock.Left);
            AutomationProperties.SetName(row, $"Colours of {name}");
            var pick = colors;
            row.Click += (_, _) => { _presetPopup.IsOpen = false; _colors = [.. pick.Take(MaxColors)]; Refresh(); Changed?.Invoke(); _presets.Focus(); };
            _presetList.Children.Add(row);
        }
        _presets.IsEnabled = presets.Count > 0;
    }

    void Shuffle()
    {
        int n = Math.Clamp(_colors.Count, Math.Max(2, MinColors), MaxColors);
        double hue = Random.Shared.NextDouble();
        double spread = 0.08 + Random.Shared.NextDouble() * 0.25; // analogous to wide
        var list = new List<Rgb>(n);
        for (int i = 0; i < n; i++)
            list.Add(EffectKit.Hsv(hue + spread * i, 0.65 + 0.35 * Random.Shared.NextDouble(), 0.75 + 0.25 * Random.Shared.NextDouble()));
        _colors = list;
        Refresh();
        Changed?.Invoke();
    }

    /// <summary>A left-to-right gradient of a palette, for strips and previews.</summary>
    public static Brush GradientOf(IReadOnlyList<Rgb> colors)
    {
        if (colors.Count == 1) { var solid = new SolidColorBrush(ToColor(colors[0])); solid.Freeze(); return solid; }
        var stops = new GradientStopCollection();
        for (int i = 0; i < colors.Count; i++) stops.Add(new GradientStop(ToColor(colors[i]), (double)i / (colors.Count - 1)));
        var brush = new LinearGradientBrush(stops, 0);
        brush.Freeze();
        return brush;
    }

    public static Color ToColor(Rgb c) => Color.FromRgb(c.R, c.G, c.B);

    void Refresh()
    {
        _swatches.Children.Clear();
        for (int i = 0; i < _colors.Count; i++)
        {
            int index = i;
            var c = _colors[i];
            var sw = new Button
            {
                Width = 30, Height = 30, Margin = new Thickness(0, 0, 6, 6), Cursor = Cursors.Hand,
                FocusVisualStyle = (Style)Application.Current.FindResource("FocusRing"),
                ToolTip = $"Colour {i + 1}: {c}. Click to change.",
                Template = SwatchTemplate(),
                Background = new SolidColorBrush(ToColor(c)),
            };
            AutomationProperties.SetName(sw, $"Colour {i + 1} of {_colors.Count}, {c}");
            sw.Click += (_, _) => Edit(index, sw);
            _swatches.Children.Add(sw);
        }
        if (_colors.Count < MaxColors)
        {
            var add = new Button
            {
                Width = 30, Height = 30, Margin = new Thickness(0, 0, 6, 6), Content = "+", Cursor = Cursors.Hand,
                Style = (Style)Application.Current.FindResource("GhostButton"), Padding = new Thickness(0), ToolTip = "Add a colour",
            };
            AutomationProperties.SetName(add, "Add a colour");
            add.Click += (_, _) =>
            {
                var last = _colors[^1];
                var (h, s, v) = ColourPicker.ToHsv(last);
                _colors.Add(EffectKit.Hsv(h + 0.12, Math.Max(0.5, s), Math.Max(0.6, v)));
                Refresh(); Changed?.Invoke();
                if (_swatches.Children[_colors.Count - 1] is Button b) Edit(_colors.Count - 1, b);
            };
            _swatches.Children.Add(add);
        }
        _gradient.Background = GradientOf(_colors);
        AutomationProperties.SetName(_gradient, "Palette gradient");
    }

    void Edit(int index, FrameworkElement anchor)
    {
        _editing = index;
        _picker.Open(anchor, _colors[index], canRemove: _colors.Count > MinColors);
    }

    static ControlTemplate? _swatchTemplate;

    static ControlTemplate SwatchTemplate()
    {
        if (_swatchTemplate is not null) return _swatchTemplate;
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.BorderBrushProperty, Application.Current.FindResource("ControlBorder"));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        _swatchTemplate = new ControlTemplate(typeof(Button)) { VisualTree = border };
        _swatchTemplate.Seal();
        return _swatchTemplate;
    }
}
