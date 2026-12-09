using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ObsoHwAssistant.Controls;

/// <summary>
/// A round dial for a direction in degrees (0 = right, 90 = up, counter-clockwise), for canvas
/// effects. Drag the needle, or use the arrow keys (Left/Up turn counter-clockwise, Right/Down
/// clockwise, 15° a step; Page Up/Down 45°; Home = right). Screen readers see a slider.
/// </summary>
public sealed class DirectionDial : RangeBase
{
    static readonly string[] Names = ["right", "up-right", "up", "up-left", "left", "down-left", "down", "down-right"];

    public DirectionDial()
    {
        Minimum = 0;
        Maximum = 360;
        SmallChange = 15;
        LargeChange = 45;
        Focusable = true;
        FocusVisualStyle = (Style)Application.Current.FindResource("FocusRing");
        Cursor = Cursors.Hand;
        Width = Height = 76;
    }

    /// <summary>"90° · up" for a value.</summary>
    public static string Describe(double degrees)
    {
        degrees = Wrap(degrees);
        int octant = (int)Math.Round(degrees / 45) % 8;
        return $"{Math.Round(degrees):0}° · {Names[octant]}";
    }

    static double Wrap(double d)
    {
        d %= 360;
        return d < 0 ? d + 360 : d;
    }

    void Turn(double by) => Value = Wrap(Math.Round((Value + by) / 5) * 5);

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        if (newValue >= 360) Value = Wrap(newValue);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.Left or Key.Up: Turn(SmallChange); break;
            case Key.Right or Key.Down: Turn(-SmallChange); break;
            case Key.PageUp: Turn(LargeChange); break;
            case Key.PageDown: Turn(-LargeChange); break;
            case Key.Home: Value = 0; break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        CaptureMouse();
        SetFrom(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured) SetFrom(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    void SetFrom(Point p)
    {
        double dx = p.X - ActualWidth / 2, dy = p.Y - ActualHeight / 2;
        if (dx * dx + dy * dy < 9) return;
        double deg = Math.Atan2(-dy, dx) * 180 / Math.PI;
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 1 : 15;
        Value = Wrap(Math.Round(deg / step) * step);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double r = Math.Min(ActualWidth, ActualHeight) / 2 - 3;
        if (r <= 4) return;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        var field = (Brush)FindResource("Field");
        var border = (Brush)FindResource(IsKeyboardFocused ? "Focus" : "ControlBorder");
        var muted = (Brush)FindResource("Muted");
        var accent = (Brush)FindResource("Accent");
        dc.DrawEllipse(field, new Pen(border, IsKeyboardFocused ? 2 : 1), c, r, r);
        var tick = new Pen(muted, 1);
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4;
            double inner = i % 2 == 0 ? r - 7 : r - 4;
            dc.DrawLine(tick, new Point(c.X + Math.Cos(a) * inner, c.Y - Math.Sin(a) * inner), new Point(c.X + Math.Cos(a) * (r - 1), c.Y - Math.Sin(a) * (r - 1)));
        }
        double rad = Value * Math.PI / 180;
        var tip = new Point(c.X + Math.Cos(rad) * (r - 10), c.Y - Math.Sin(rad) * (r - 10));
        dc.DrawLine(new Pen(accent, 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, c, tip);
        dc.DrawEllipse(accent, null, tip, 5, 5);
        dc.DrawEllipse((Brush)FindResource("Text2"), null, c, 2.5, 2.5);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    protected override AutomationPeer OnCreateAutomationPeer() => new DialPeer(this);

    sealed class DialPeer(DirectionDial owner) : RangeBaseAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(DirectionDial);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
    }
}
