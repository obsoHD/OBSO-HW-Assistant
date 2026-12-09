using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ObsoHwAssistant.Modules.Monitoring;

namespace ObsoHwAssistant.Controls;

public sealed record ChartSeries(string Name, Brush Brush, Func<Sample, double?> Value);

/// <summary>
/// One measure on one y-axis (never dual-axis). Thin 2 px lines, recessive grid, direct end labels
/// in ink colour, legend for 2+ series, crosshair + tooltip on hover shared across charts.
/// </summary>
public sealed class HistoryChart : FrameworkElement
{
    public string Title { get; set; } = "";
    public string Unit { get; set; } = "";
    public double MinSpan { get; set; } = 10;
    public string HoverFormat { get; set; } = "0";
    public IReadOnlyList<ChartSeries> Series { get; set; } = [];

    IReadOnlyList<Sample?> _data = [];
    int _windowPoints = 300;
    int _hover = -1;

    /// <summary>Raised when the pointer moves to another sample; the window syncs all charts.</summary>
    public event Action<int>? HoverChanged;

    static readonly Typeface Ui = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface UiBold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    static readonly Brush Text = Frozen("#ffffff"), Text2 = Frozen("#c3c2b7"), Muted = Frozen("#9a9990"),
        Grid = Frozen("#383835"), Surface = Frozen("#1a1a19"), TipBg = Frozen("#2c2c2a");

    const double PadLeft = 40, PadRight = 70, PadTop = 30, PadBottom = 20;

    static Brush Frozen(string hex) { var b = (Brush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }

    public void SetData(IReadOnlyList<Sample?> data, int windowPoints)
    {
        _data = data;
        _windowPoints = windowPoints;
        InvalidateVisual();
    }

    public void SetHover(int index)
    {
        if (_hover == index) return;
        _hover = index;
        InvalidateVisual();
    }

    Rect Plot => new(PadLeft, PadTop, Math.Max(10, ActualWidth - PadLeft - PadRight), Math.Max(10, ActualHeight - PadTop - PadBottom));

    double XOf(int i, Rect plot) => plot.Right - (_data.Count - 1 - i) / (double)Math.Max(1, _windowPoints - 1) * plot.Width;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        var plot = Plot;
        int i = (int)Math.Round(_data.Count - 1 - (plot.Right - p.X) / plot.Width * Math.Max(1, _windowPoints - 1));
        if (p.X < plot.Left || p.X > plot.Right || i < 0 || i >= _data.Count) i = -1;
        HoverChanged?.Invoke(i);
    }

    protected override void OnMouseLeave(MouseEventArgs e) => HoverChanged?.Invoke(-1);

    FormattedText Txt(string s, double size, Brush b, bool bold = false) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? UiBold : Ui, size, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        // Background so the whole area is hit-testable for hover
        dc.DrawRoundedRectangle(Surface, null, new Rect(0, 0, ActualWidth, ActualHeight), 10, 10);
        dc.DrawText(Txt(Title, 13, Text, bold: true), new Point(14, 9));

        // Legend for 2+ series: swatch carries identity, text stays in ink
        if (Series.Count >= 2)
        {
            double x = ActualWidth - 14;
            for (int s = Series.Count - 1; s >= 0; s--)
            {
                var t = Txt(Series[s].Name, 12, Text2);
                x -= t.Width;
                dc.DrawText(t, new Point(x, 10));
                x -= 13;
                dc.DrawEllipse(Series[s].Brush, null, new Point(x + 4, 18), 4, 4);
                x -= 14;
            }
        }

        var plot = Plot;
        var values = _data.Where(d => d != null).SelectMany(d => Series.Select(s => s.Value(d!))).Where(v => v != null).Select(v => v!.Value).ToList();
        if (values.Count == 0)
        {
            dc.DrawText(Txt("Waiting for sensor data…", 12, Muted), new Point(plot.Left, plot.Top + plot.Height / 2 - 8));
            return;
        }
        var (lo, hi, step) = NiceRange(values.Min(), values.Max(), MinSpan);
        double Y(double v) => plot.Bottom - (v - lo) / (hi - lo) * plot.Height;

        var gridPen = new Pen(Grid, 1); gridPen.Freeze();
        for (double v = lo; v <= hi + 1e-9; v += step)
        {
            double y = Math.Round(Y(v)) + 0.5;
            dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var t = Txt(v.ToString("N0"), 11, Muted);
            dc.DrawText(t, new Point(plot.Left - 8 - t.Width, y - t.Height / 2));
        }
        int minutes = _windowPoints * AppController.SampleSeconds / 60;
        dc.DrawText(Txt($"−{minutes} min", 11, Muted), new Point(plot.Left, plot.Bottom + 3));
        var now = Txt("now", 11, Muted);
        dc.DrawText(now, new Point(plot.Right - now.Width, plot.Bottom + 3));

        // Lines (gaps where a sample is missing), then direct end labels
        var labels = new List<(double Y, string Text, double X)>();
        foreach (var s in Series)
        {
            var pen = new Pen(s.Brush, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                bool open = false;
                for (int i = 0; i < _data.Count; i++)
                {
                    var v = _data[i] is { } d ? s.Value(d) : null;
                    if (v == null) { open = false; continue; }
                    var pt = new Point(XOf(i, plot), Y(v.Value));
                    if (!open) { ctx.BeginFigure(pt, false, false); open = true; }
                    else ctx.LineTo(pt, true, true);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, pen, geo);

            if (_data.Count > 0 && _data[^1] is { } last && s.Value(last) is { } lv)
            {
                var pt = new Point(XOf(_data.Count - 1, plot), Y(lv));
                dc.DrawEllipse(Surface, null, pt, 6, 6);
                dc.DrawEllipse(s.Brush, null, pt, 4, 4);
                labels.Add((pt.Y - 9, $"{lv:N0} {Unit}", pt.X + 9));
            }
        }
        labels.Sort((a, b) => a.Y.CompareTo(b.Y));
        for (int k = 1; k < labels.Count; k++)
            if (labels[k].Y - labels[k - 1].Y < 15) labels[k] = labels[k] with { Y = labels[k - 1].Y + 15 };
        foreach (var l in labels) dc.DrawText(Txt(l.Text, 12, Text, bold: true), new Point(l.X, l.Y));

        // Crosshair + tooltip
        if (_hover >= 0 && _hover < _data.Count && _data[_hover] is { } h)
        {
            double hx = XOf(_hover, plot);
            var dash = new Pen(Text2, 1) { DashStyle = new DashStyle([3, 3], 0) }; dash.Freeze();
            dc.DrawLine(dash, new Point(hx, plot.Top), new Point(hx, plot.Bottom));
            var lines = new List<string> { h.Time.ToString("HH:mm:ss") };
            foreach (var s in Series)
                if (s.Value(h) is { } v)
                {
                    var pt = new Point(hx, Y(v));
                    dc.DrawEllipse(Surface, null, pt, 6, 6);
                    dc.DrawEllipse(s.Brush, null, pt, 4, 4);
                    lines.Add($"{s.Name}  {v.ToString(HoverFormat)} {Unit}");
                }
            var tip = Txt(string.Join("\n", lines), 12, Text);
            double w = tip.Width + 16, ht = tip.Height + 10;
            double tx = hx + 12 + w > plot.Right ? hx - 12 - w : hx + 12;
            dc.DrawRoundedRectangle(TipBg, null, new Rect(tx, plot.Top + 2, w, ht), 6, 6);
            dc.DrawText(tip, new Point(tx + 8, plot.Top + 7));
        }
    }

    static (double Lo, double Hi, double Step) NiceRange(double lo, double hi, double minSpan)
    {
        if (hi - lo < minSpan) { var mid = (hi + lo) / 2; lo = mid - minSpan / 2; hi = mid + minSpan / 2; }
        double raw = (hi - lo) / 3, mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double step = new[] { 1, 2, 2.5, 5, 10 }.Select(m => m * mag).First(s => s >= raw);
        lo = Math.Max(0, Math.Floor(lo / step) * step);
        hi = Math.Ceiling(hi / step) * step;
        return (lo, hi, step);
    }
}
