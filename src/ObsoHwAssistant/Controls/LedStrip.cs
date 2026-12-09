using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Obso.HwAssistant.Sdk.Lighting;

namespace ObsoHwAssistant.Controls;

/// <summary>
/// A row of virtual LEDs that previews a theme. Uses the same SDK effects that will drive real
/// devices. Brushes and the colour buffer are created once and reused every frame.
/// </summary>
public sealed class LedStrip : UniformGrid
{
    readonly Rgb[] _leds;
    readonly SolidColorBrush[] _brushes;

    public LedStrip(int count, double ledSize, double gap)
    {
        Rows = 1;
        Columns = count;
        _leds = new Rgb[count];
        _brushes = new SolidColorBrush[count];
        for (int i = 0; i < count; i++)
        {
            _brushes[i] = new SolidColorBrush(Colors.Black);
            Children.Add(new Rectangle { Height = ledSize, RadiusX = ledSize / 3, RadiusY = ledSize / 3, Fill = _brushes[i], Margin = new Thickness(gap / 2, 0, gap / 2, 0) });
        }
    }

    public void Render(LightingTheme theme, double time, double? sensor)
    {
        var effect = Effects.Find(theme.Effect) ?? Effects.All[0];
        effect.Render(new EffectFrame(time, theme.Colors, theme.Speed, theme.Brightness, sensor, theme.Intensity), _leds);
        for (int i = 0; i < _leds.Length; i++)
        {
            var c = _leds[i];
            var target = Color.FromRgb(c.R, c.G, c.B);
            if (_brushes[i].Color != target) _brushes[i].Color = target;
        }
    }
}
