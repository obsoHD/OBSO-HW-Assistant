using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace ObsoHwAssistant.Controls;

/// <summary>
/// One device on a <see cref="LightingStage"/>: its LEDs where the engine puts them on the canvas.
/// </summary>
/// <param name="Name">Shown under the device.</param>
/// <param name="Kind">Picks the silhouette (key caps, fan ring, strip, mouse body).</param>
/// <param name="Lit">False: drawn as a dim outline (not opened by OBSO).</param>
/// <param name="Geometry">The device's zone layouts, in millimetres.</param>
/// <param name="Keys">Key geometry, to draw real key caps and legends; null for anything else.</param>
/// <param name="Points">Canvas positions per zone, as effects see them.</param>
/// <param name="Placement">Where the device sits on the canvas.</param>
/// <param name="Note">Short state shown after the name ("off", "in use elsewhere"), or null.</param>
/// <param name="ZoneNames">The zones' names, to tell a board's ARGB headers from its own LEDs in the PC scene.</param>
/// <param name="Connected">What the user says is plugged into each zone, for the PC scene; null = work it out.</param>
public sealed record StageItem(string Name, DeviceKind Kind, bool Lit, DeviceGeometry Geometry, KeyLayout? Keys,
    LedPoint[][] Points, Placement Placement, string? Note = null, IReadOnlyList<string>? ZoneNames = null,
    IReadOnlyList<ConnectedPart?>? Connected = null);

/// <summary>
/// A live picture of lighting devices: silhouettes drawn once as vectors (chassis, key caps, fan
/// frames, names), with the LED light on top from one <see cref="WriteableBitmap"/>. A frame is: fill
/// <see cref="Zone"/> for each device and zone, then <see cref="Present"/>, which skips all work when
/// the colours didn't change. No WPF element per LED, nothing allocated per frame. The owner decides
/// when to draw (and stops when the page is hidden).
/// </summary>
public sealed partial class LightingStage : FrameworkElement
{
    static readonly Brush ChassisFill = Frozen(Color.FromRgb(0x19, 0x19, 0x18));
    static readonly Brush CapFill = Frozen(Color.FromRgb(0x25, 0x25, 0x23));
    static readonly Brush DotFill = Frozen(Color.FromRgb(0x2b, 0x2b, 0x28));
    static readonly Brush HubFill = Frozen(Color.FromRgb(0x22, 0x22, 0x20));
    static readonly Pen ChassisPen = FrozenPen(Color.FromRgb(0x34, 0x34, 0x31), 1);
    static readonly Pen OffPen = FrozenPen(Color.FromArgb(0x90, 0x80, 0x80, 0x79), 1, dashed: true);
    static readonly Pen CapEdge = FrozenPen(Color.FromArgb(0x55, 0, 0, 0), 1);
    static readonly Brush Legend = Frozen(Color.FromArgb(0x70, 0xff, 0xff, 0xff));
    static readonly Brush NameLit = Frozen(Color.FromRgb(0xc3, 0xc2, 0xb7));
    static readonly Brush NameOff = Frozen(Color.FromRgb(0x9a, 0x99, 0x90));
    static readonly Typeface Face = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface FaceBold = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    IReadOnlyList<StageItem> _items = [];
    int[][] _zoneStart = []; // [item][zone] → index into _colors
    Rgb[] _colors = [];
    Rgb[] _shown = [];
    Rgb[] _drawn = []; // the LEDs, then one average colour per ambient sprite
    readonly List<(int Start, int Count)> _ambient = []; // the LEDs each ambient sprite averages
    bool _dirty = true;
    LedRaster? _raster;
    WriteableBitmap? _bitmap;
    int[] _pixels = [];
    DrawingGroup? _below, _above;
    // Key caps as drawn, for HitTest: item, zone, LED index and rectangle in DIPs
    List<(int Item, int Zone, int Led, Rect Rect)> _hits = [];

    public LightingStage()
    {
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        SnapsToDevicePixels = true;
    }

    /// <summary>Space around the devices, in DIPs.</summary>
    public double Pad { get; set; } = 16;
    /// <summary>Draw device names (off for small thumbnails).</summary>
    public bool ShowNames { get; set; } = true;
    /// <summary>Scale of the light bitmap relative to the control's size: lower is cheaper and softer.</summary>
    public double LightScale { get; set; } = 1;

    public IReadOnlyList<StageItem> Items
    {
        get => _items;
        set
        {
            _items = value ?? [];
            _zoneStart = new int[_items.Count][];
            int n = 0;
            for (int i = 0; i < _items.Count; i++)
            {
                var zones = _items[i].Points;
                _zoneStart[i] = new int[zones.Length];
                for (int z = 0; z < zones.Length; z++) { _zoneStart[i][z] = n; n += zones[z].Length; }
            }
            _colors = new Rgb[n];
            _shown = new Rgb[n];
            Rebuild();
        }
    }

    /// <summary>Colours of one zone for the next <see cref="Present"/>; black = off.</summary>
    public Span<Rgb> Zone(int item, int zone) =>
        _colors.AsSpan(_zoneStart[item][zone], _items[item].Points[zone].Length);

    /// <summary>Every LED of every device, in item and zone order.</summary>
    public Span<Rgb> All => _colors;

    /// <summary>
    /// The key cap (or matrix cell) under <paramref name="point"/> (in this control's DIPs), as item,
    /// zone and LED index, or null. Only caps are hit, not underglow or fan LEDs.
    /// </summary>
    public (int Item, int Zone, int Led)? HitTest(Point point)
    {
        foreach (var (item, zone, led, rect) in _hits)
            if (rect.Contains(point)) return (item, zone, led);
        return null;
    }

    /// <summary>Shows the colours filled in since the last call. Cheap when nothing changed.</summary>
    public void Present()
    {
        if (_raster is null || _bitmap is null) return;
        if (!_dirty && MemoryMarshal.AsBytes(_colors.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(_shown.AsSpan()))) return;
        _dirty = false;
        _colors.CopyTo(_shown, 0);
        _raster.Draw(WithAmbient(), _pixels);
        _bitmap.Lock();
        try
        {
            int w = _raster.Width, h = _raster.Height;
            if (_bitmap.BackBufferStride == w * 4) Marshal.Copy(_pixels, 0, _bitmap.BackBuffer, w * h);
            else
                for (int y = 0; y < h; y++) Marshal.Copy(_pixels, y * w, _bitmap.BackBuffer + y * _bitmap.BackBufferStride, w);
            _bitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
        }
        finally { _bitmap.Unlock(); }
    }

    /// <summary>The LED colours, followed by the average colour of each zone that spills light into the scene.</summary>
    ReadOnlySpan<Rgb> WithAmbient()
    {
        if (_ambient.Count == 0) return _colors;
        _colors.CopyTo(_drawn, 0);
        for (int a = 0; a < _ambient.Count; a++)
        {
            var (start, count) = _ambient[a];
            int r = 0, g = 0, b = 0;
            foreach (var c in _colors.AsSpan(start, count)) { r += c.R; g += c.G; b += c.B; }
            _drawn[_colors.Length + a] = new Rgb((byte)(r / count), (byte)(g / count), (byte)(b / count));
        }
        return _drawn;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Rebuild();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // hit-testable everywhere
        if (_below is not null) dc.DrawDrawing(_below);
        if (_bitmap is not null) dc.DrawImage(_bitmap, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_above is not null) dc.DrawDrawing(_above);
        DrawHighlight(dc);
    }

    /// <summary>Canvas → DIP transform for the current items and size.</summary>
    readonly record struct Fit(double X0, double Y0, double K, double Ox, double Oy)
    {
        public Point At(double x, double y) => new(Ox + (x - X0) * K, Oy + (y - Y0) * K);
    }

    static double MmToCanvas(Placement p) => (double.IsFinite(p.Scale) && p.Scale > 0 ? p.Scale : 1) / LightingCanvas.MmPerUnit;

    /// <summary>Top-left corner of a device on the canvas (rotation is not drawn).</summary>
    static (double X, double Y) Corner(StageItem it)
    {
        double s = MmToCanvas(it.Placement);
        return (it.Placement.X - it.Geometry.Width * s / 2, it.Placement.Y - it.Geometry.Height * s / 2);
    }

    void Rebuild()
    {
        _dirty = true;
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4 || _items.Count == 0)
        {
            _raster = null; _bitmap = null; _below = _above = null; _hits = []; _ambient.Clear(); _places.Clear();
            InvalidateVisual();
            return;
        }
        // Bounding box of every device, in canvas units
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var it in _items)
        {
            var (cx, cy) = Corner(it);
            double s = MmToCanvas(it.Placement);
            x0 = Math.Min(x0, cx); y0 = Math.Min(y0, cy);
            x1 = Math.Max(x1, cx + it.Geometry.Width * s); y1 = Math.Max(y1, cy + it.Geometry.Height * s);
            foreach (var zone in it.Points)
                foreach (var p in zone)
                {
                    x0 = Math.Min(x0, p.X); x1 = Math.Max(x1, p.X);
                    y0 = Math.Min(y0, p.Y); y1 = Math.Max(y1, p.Y);
                }
        }
        double label = !ShowNames ? 0 : _items.Any(i => i.Note is not null) ? 34 : 20;
        double bw = Math.Max(x1 - x0, 1e-4), bh = Math.Max(y1 - y0, 1e-4);
        double k = Math.Min((w - 2 * Pad) / bw, (h - 2 * Pad - label) / bh);
        if (double.IsNaN(k) || k <= 0) k = 1;
        var fit = new Fit(x0, y0, k, (w - bw * k) / 2, (h - label - bh * k) / 2);

        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var below = new DrawingGroup();
        var above = new DrawingGroup();
        var sprites = new List<LedSprite>(_colors.Length);
        double ls = Math.Clamp(LightScale, 0.25, 2);
        _hits = [];
        using (var bg = below.Open())
        using (var fg = above.Open())
            if (_scene) DrawScene(bg, fg, sprites, w, h, ls, dip);
            else
            {
                _ambient.Clear();
                _places.Clear();
                for (int i = 0; i < _items.Count; i++) DrawItem(i, _items[i], fit, bg, fg, sprites, ls, dip);
            }
        below.Freeze();
        above.Freeze();
        _below = below;
        _above = above;

        int pw = Math.Max(1, (int)Math.Ceiling(w * ls)), ph = Math.Max(1, (int)Math.Ceiling(h * ls));
        _raster = new LedRaster(pw, ph, sprites);
        _drawn = new Rgb[_colors.Length + _ambient.Count];
        _pixels = new int[pw * ph];
        _bitmap = new WriteableBitmap(pw, ph, 96 * ls, 96 * ls, PixelFormats.Pbgra32, null);
        InvalidateVisual();
        Present();
    }

    /// <summary>Draws one device's silhouette and adds a light sprite for each of its LEDs (in zone order).</summary>
    void DrawItem(int index, StageItem it, Fit fit, DrawingContext bg, DrawingContext fg, List<LedSprite> sprites, double ls, double dip)
    {
        // Colours are laid out by point counts: a geometry that doesn't match them isn't drawn, but its
        // LEDs still get (empty) sprites so every later LED keeps its place.
        bool fits = it.Geometry.Zones.Count == it.Points.Length;
        for (int z = 0; fits && z < it.Points.Length; z++) fits = it.Geometry.Zones[z].Count == it.Points[z].Length;
        if (!fits)
        {
            foreach (var zone in it.Points) sprites.AddRange(Enumerable.Repeat(default(LedSprite), zone.Length));
            return;
        }
        double s = MmToCanvas(it.Placement) * fit.K; // DIPs per millimetre
        var (cx, cy) = Corner(it);
        if (!it.Lit) bg.PushOpacity(0.55);
        if (!it.Lit) fg.PushOpacity(0.55);

        // Whole-device body for a mouse: a rounded shell around its LEDs
        if (it.Kind == DeviceKind.Mouse)
        {
            var tl = fit.At(cx, cy);
            var body = new Rect(tl.X, tl.Y, it.Geometry.Width * s, it.Geometry.Height * s);
            body.Inflate(9 * s + 3, 14 * s + 3);
            double r = Math.Min(body.Width, body.Height) / 2;
            bg.DrawRoundedRectangle(ChassisFill, it.Lit ? ChassisPen : OffPen, body, r, r);
        }

        double bottom = 0, left = double.MaxValue, right = double.MinValue;
        for (int z = 0; z < it.Geometry.Zones.Count && z < it.Points.Length; z++)
        {
            var layout = it.Geometry.Zones[z];
            var (ox, oy) = it.Geometry.Offset(z);
            var zoneTl = fit.At(cx + ox * MmToCanvas(it.Placement), cy + oy * MmToCanvas(it.Placement));
            var zr = new Rect(zoneTl.X, zoneTl.Y, layout.Width * s, layout.Height * s);
            bottom = Math.Max(bottom, zr.Bottom);
            left = Math.Min(left, zr.Left);
            right = Math.Max(right, zr.Right);
            var points = it.Points[z];
            var pen = it.Lit ? ChassisPen : OffPen;

            switch (layout.Shape)
            {
                case LayoutShape.Keys:
                case LayoutShape.Matrix:
                {
                    var chassis = zr;
                    chassis.Inflate(4 * s, 4 * s);
                    bg.DrawRoundedRectangle(ChassisFill, pen, chassis, 6 * s, 6 * s);
                    break;
                }
                case LayoutShape.Ring:
                {
                    var c = new Point(zr.X + zr.Width / 2, zr.Y + zr.Height / 2);
                    double rad = Math.Min(zr.Width, zr.Height) / 2;
                    bg.DrawEllipse(ChassisFill, pen, c, rad, rad);
                    bg.DrawEllipse(HubFill, null, c, rad * 0.3, rad * 0.3);
                    break;
                }
                default:
                {
                    if (it.Kind == DeviceKind.Mouse) break;
                    var bar = zr;
                    bar.Inflate(2 * s, 2 * s);
                    double r = Math.Min(bar.Width, bar.Height) / 2;
                    bg.DrawRoundedRectangle(ChassisFill, pen, bar, r, r);
                    break;
                }
            }

            Dictionary<int, KeySpec>? keyAt = null;
            if (layout.Shape == LayoutShape.Keys && it.Keys is { } keys)
            {
                keyAt = [];
                foreach (var spec in keys.Keys) keyAt[spec.Row * keys.Matrix.Cols + spec.Col] = spec;
            }

            for (int i = 0; i < points.Length; i++)
            {
                var p = points[i];
                if (!p.Present) { sprites.Add(default); continue; }
                var at = fit.At(p.X, p.Y);
                double wMm, hMm, cornerMm, glowMm;
                string? legend = null;
                bool cap = false;
                switch (layout.Shape)
                {
                    case LayoutShape.Keys when keyAt is not null && keyAt.TryGetValue(i, out var spec):
                        double unit = it.Keys!.Unit;
                        wMm = spec.W * unit - 3.2; hMm = spec.H * unit - 3.2; cornerMm = 2.4; glowMm = 2.6;
                        legend = spec.Label;
                        cap = true;
                        break;
                    case LayoutShape.Keys: // underglow
                        wMm = 9; hMm = 3.5; cornerMm = 1.75; glowMm = 7;
                        break;
                    case LayoutShape.Matrix:
                        wMm = hMm = LedLayout.KeyPitchMm - 3.2; cornerMm = 2.4; glowMm = 2.6;
                        cap = true;
                        break;
                    case LayoutShape.Ring:
                        double around = 2 * Math.PI * 0.42 * Math.Min(layout.Width, layout.Height) / Math.Max(1, points.Length);
                        wMm = hMm = Math.Clamp(around * 0.55, 3, 11); cornerMm = wMm / 2; glowMm = wMm * 0.9;
                        break;
                    case LayoutShape.Strip:
                        double pitch = layout.Width / Math.Max(1, points.Length);
                        wMm = hMm = Math.Clamp(pitch * 0.6, 3, 10); cornerMm = wMm / 2; glowMm = wMm;
                        break;
                    default:
                        wMm = hMm = 12; cornerMm = 6; glowMm = 10;
                        break;
                }
                double wPx = Math.Max(2, wMm * s), hPx = Math.Max(2, hMm * s), cPx = Math.Min(cornerMm * s, Math.Min(wPx, hPx) / 2);
                var rect = new Rect(at.X - wPx / 2, at.Y - hPx / 2, wPx, hPx);
                bg.DrawRoundedRectangle(cap ? CapFill : DotFill, null, rect, cPx, cPx);
                if (cap) _hits.Add((index, z, i, rect));
                if (cap && wPx >= 6) fg.DrawRoundedRectangle(null, CapEdge, rect, cPx, cPx);
                if (legend is { Length: > 0 } && wPx >= 16 && ShowNames)
                {
                    double size = Math.Clamp(hPx * 0.3, 6.5, 10.5);
                    var text = new FormattedText(legend, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, Legend, dip) { MaxTextWidth = wPx - 2, MaxLineCount = 1, Trimming = TextTrimming.None };
                    fg.DrawText(text, new Point(rect.X + 3, rect.Y + 2));
                }
                // Halos stay at least a pixel or two wide, so small thumbnails still glow
                sprites.Add(new LedSprite((float)(at.X * ls), (float)(at.Y * ls), (float)(wPx * ls), (float)(hPx * ls), (float)(cPx * ls), (float)(Math.Max(1.5, glowMm * s) * ls)));
            }
        }

        if (!it.Lit) { bg.Pop(); fg.Pop(); }
        if (ShowNames)
        {
            var name = new FormattedText(it.Name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, FaceBold, 11.5, it.Lit ? NameLit : NameOff, dip)
            { MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis, MaxTextWidth = Math.Max(160, right - left + 40) };
            double mid = (left + right) / 2;
            double y = bottom + (it.Kind == DeviceKind.Mouse ? 18 * s + 6 : 6 * s + 4);
            fg.DrawText(name, new Point(mid - name.Width / 2, y));
            if (it.Note is { Length: > 0 } note)
            {
                var noteText = new FormattedText(note, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 10.5, NameOff, dip) { MaxLineCount = 1, MaxTextWidth = Math.Max(200, right - left + 40), Trimming = TextTrimming.CharacterEllipsis };
                fg.DrawText(noteText, new Point(mid - noteText.Width / 2, y + 14));
            }
        }
    }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new StagePeer(this);

    /// <summary>Screen readers see a picture, named by AutomationProperties.Name, with the devices in its help text.</summary>
    sealed class StagePeer(LightingStage owner) : System.Windows.Automation.Peers.FrameworkElementAutomationPeer(owner)
    {
        protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() => System.Windows.Automation.Peers.AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(LightingStage);
    }

    static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    static Pen FrozenPen(Color c, double thickness, bool dashed = false)
    {
        var p = new Pen(Frozen(c), thickness);
        if (dashed) p.DashStyle = new DashStyle([3, 3], 0);
        p.Freeze();
        return p;
    }
}
