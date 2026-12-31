using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace ObsoHwAssistant.Controls;

/// <summary>
/// The "PC on a desk" picture: a case seen through its glass side with the parts where they normally
/// sit, and the keyboard and mouse in front. Where everything goes comes from <see cref="PcScene"/>;
/// this draws it. The parts are always there; only devices on the stage light up and get a label.
/// </summary>
public sealed partial class LightingStage
{
    static readonly Brush Wall = Gradient(Color.FromRgb(0x1b, 0x1b, 0x1c), Color.FromRgb(0x12, 0x12, 0x12), 90);
    static readonly Brush Desk = Gradient(Color.FromRgb(0x2b, 0x27, 0x24), Color.FromRgb(0x17, 0x15, 0x14), 90);
    static readonly Brush DeskEdge = Frozen(Color.FromRgb(0x45, 0x3e, 0x39));
    static readonly Brush Shell = Gradient(Color.FromRgb(0x3a, 0x3a, 0x3b), Color.FromRgb(0x24, 0x24, 0x25), 90);
    static readonly Brush Inside = Gradient(Color.FromRgb(0x16, 0x17, 0x19), Color.FromRgb(0x0d, 0x0e, 0x0f), 90);
    static readonly Brush Pcb = Gradient(Color.FromRgb(0x20, 0x23, 0x26), Color.FromRgb(0x18, 0x1a, 0x1c), 90);
    static readonly Brush Metal = Gradient(Color.FromRgb(0x46, 0x47, 0x4a), Color.FromRgb(0x2c, 0x2d, 0x2f), 90);
    static readonly Brush MetalDark = Gradient(Color.FromRgb(0x30, 0x31, 0x33), Color.FromRgb(0x20, 0x21, 0x22), 90);
    static readonly Brush Slot = Frozen(Color.FromRgb(0x0c, 0x0c, 0x0d));
    static readonly Brush Blade = Frozen(Color.FromRgb(0x2b, 0x2c, 0x2e));
    static readonly Brush FanHole = Frozen(Color.FromRgb(0x11, 0x12, 0x13));
    static readonly Brush KeyboardTop = Gradient(Color.FromRgb(0x2a, 0x2a, 0x2b), Color.FromRgb(0x1d, 0x1d, 0x1e), 90);
    static readonly Brush KeyboardFront = Frozen(Color.FromRgb(0x10, 0x10, 0x10));
    static readonly Brush SceneCap = Frozen(Color.FromRgb(0x3a, 0x3a, 0x3b));
    static readonly Brush SceneLed = Frozen(Color.FromArgb(0x80, 0x55, 0x56, 0x59));
    static readonly Brush Shadow = MakeShadow();
    static readonly Brush Glass = Frozen(Color.FromArgb(0x0b, 0xff, 0xff, 0xff));
    static readonly Pen ShellEdge = FrozenPen(Color.FromRgb(0x5a, 0x5a, 0x5c), 1.6);
    static readonly Pen PartEdge = FrozenPen(Color.FromRgb(0x4b, 0x4d, 0x50), 1.1);
    static readonly Pen Faint = FrozenPen(Color.FromRgb(0x33, 0x36, 0x39), 1);
    static readonly Pen Fins = FrozenPen(Color.FromRgb(0x1c, 0x1d, 0x1e), 1.2);
    static readonly Pen Leader = FrozenPen(Color.FromArgb(0x90, 0x9a, 0x99, 0x90), 1);
    static readonly Pen HighlightPen = FrozenPen(Color.FromRgb(0xb5, 0x8c, 0xff), 2);
    static readonly Brush HighlightFill = Frozen(Color.FromArgb(0x18, 0xb5, 0x8c, 0xff));
    static readonly Brush LabelTitle = Frozen(Color.FromRgb(0xe8, 0xe7, 0xe0));

    bool _scene;
    int _highlight = -1;
    readonly List<(int Item, Rect Rect)> _places = [];

    /// <summary>Draw the devices as parts of a PC on a desk instead of where effects see them on the canvas.</summary>
    public bool Scene
    {
        get => _scene;
        set { if (_scene == value) return; _scene = value; Rebuild(); }
    }

    /// <summary>Index of the item to outline in the scene, or -1.</summary>
    public int Highlight
    {
        get => _highlight;
        set { if (_highlight == value) return; _highlight = value; InvalidateVisual(); }
    }

    /// <summary>The item drawn under a point of the scene, or -1.</summary>
    public int ItemAt(Point point)
    {
        foreach (var (item, rect) in _places)
            if (rect.Contains(point)) return item;
        return -1;
    }

    void DrawHighlight(DrawingContext dc)
    {
        if (!_scene || _highlight < 0) return;
        foreach (var (item, rect) in _places)
            if (item == _highlight) dc.DrawRoundedRectangle(HighlightFill, HighlightPen, rect, 6, 6);
    }

    /// <summary>Draws the whole scene and adds one light sprite per LED, in item, zone and LED order, then the ambient ones.</summary>
    void DrawScene(DrawingContext bg, DrawingContext fg, List<LedSprite> sprites, double w, double h, double ls, double dip)
    {
        const double pad = 6;
        double k = Math.Max(0.05, Math.Min((w - 2 * pad) / PcScene.Width, (h - pad) / PcScene.Height));
        double ox = (w - PcScene.Width * k) / 2, oy = Math.Max(0, (h - PcScene.Height * k) / 2);
        Point At(double x, double y) => new(ox + x * k, oy + y * k);
        Rect Box(SceneRect r) => new(At(r.X, r.Y), new Size(r.W * k, r.H * k));

        double horizon = At(0, 446).Y;
        bg.DrawRectangle(Wall, null, new Rect(0, 0, w, horizon));
        bg.DrawRectangle(Desk, null, new Rect(0, horizon, w, Math.Max(0, h - horizon)));
        bg.DrawRectangle(DeskEdge, null, new Rect(0, horizon, w, 1));

        var devices = _items.Select(i => new SceneDevice(i.Kind, i.Geometry, i.Keys, i.ZoneNames)).ToList();
        var zones = PcScene.Arrange(devices);

        var toScene = new MatrixTransform(k, 0, 0, k, ox, oy);
        toScene.Freeze();
        bg.PushTransform(toScene);
        DrawCase(bg, zones);
        foreach (var z in zones) DrawDeskItem(bg, z);
        bg.Pop();

        // LEDs: colours are laid out by the items' point counts, so a zone that doesn't match them
        // keeps its (empty) sprites and every later LED stays in step.
        var byZone = zones.ToDictionary(z => (z.Device, z.Zone));
        int start = 0;
        _ambient.Clear();
        var washes = new List<LedSprite>();
        for (int i = 0; i < _items.Count; i++)
            for (int z = 0; z < _items[i].Points.Length; z++)
            {
                int n = _items[i].Points[z].Length;
                if (!byZone.TryGetValue((i, z), out var place) || place.Leds.Length != n)
                {
                    sprites.AddRange(Enumerable.Repeat(default(LedSprite), n));
                    start += n;
                    continue;
                }
                bool caps = place.Slot == SceneSlot.Keyboard, round = place.Slot is SceneSlot.Fan or SceneSlot.Cooler or SceneSlot.Mouse or SceneSlot.Headset;
                for (int l = 0; l < n; l++)
                {
                    var led = place.Leds[l];
                    if (led.W <= 0) { sprites.Add(default); continue; }
                    var c = At(led.X, led.Y);
                    double lw = Math.Max(caps ? 1.5 : 2, led.W * k), lh = Math.Max(caps ? 1.5 : 2, led.H * k);
                    double corner = Math.Min(lw, lh) / (round ? 2 : caps ? 4 : 2.2);
                    // A mouse's base light is under it: nothing to see there while it's off
                    if (place.Slot != SceneSlot.Mouse || l < 2) bg.DrawRoundedRectangle(caps ? SceneCap : SceneLed, null, new Rect(c.X - lw / 2, c.Y - lh / 2, lw, lh), corner, corner);
                    double glow = Math.Max(1.5, (caps ? 3.5 : 11) * k);
                    sprites.Add(new LedSprite((float)(c.X * ls), (float)(c.Y * ls), (float)(lw * ls), (float)(lh * ls), (float)(corner * ls), (float)(glow * ls)));
                }
                // Light spilling onto the case, wall or desk around the zone
                if (n > 0)
                {
                    var b = place.Bounds;
                    bool desk = place.Slot is SceneSlot.Keyboard or SceneSlot.Mouse or SceneSlot.Headset or SceneSlot.DeskStrip;
                    double spill = desk ? 34 : 95;
                    var c = At(b.MidX, b.MidY);
                    washes.Add(new LedSprite((float)(c.X * ls), (float)(c.Y * ls), (float)(b.W * k * ls), (float)(b.H * k * ls), (float)(Math.Min(b.W, b.H) * k * ls / 3), (float)(spill * k * ls), Ambient: true));
                    _ambient.Add((start, n));
                    if (!desk)
                    {
                        // ... and its reflection on the desk in front of the case
                        var f = At(b.MidX, 500);
                        washes.Add(new LedSprite((float)(f.X * ls), (float)(f.Y * ls), (float)(30 * k * ls), (float)(2 * k * ls), 1, (float)(80 * k * ls), Ambient: true));
                        _ambient.Add((start, n));
                    }
                }
                start += n;
            }
        sprites.AddRange(washes);

        fg.PushTransform(toScene);
        DrawGlass(fg);
        fg.Pop();

        _places.Clear();
        foreach (var z in zones)
        {
            var r = Box(z.Slot == SceneSlot.Gpu ? PcScene.Gpu : z.Slot == SceneSlot.Board ? PcScene.IoCover : z.Bounds);
            r.Inflate(5, 5);
            _places.Add((z.Device, r));
        }
        if (ShowNames) DrawLabels(fg, zones, At, w, h, dip);
    }

    // ── Parts, in scene units ──

    static void DrawCase(DrawingContext dc, IReadOnlyList<SceneZone> zones)
    {
        var c = PcScene.Case;
        dc.DrawEllipse(Shadow, null, new Point(c.MidX, 492), 330, 34);
        dc.DrawRoundedRectangle(MetalDark, null, new Rect(c.X + 34, c.Bottom - 2, 60, 16), 4, 4);
        dc.DrawRoundedRectangle(MetalDark, null, new Rect(c.Right - 94, c.Bottom - 2, 60, 16), 4, 4);
        dc.DrawRoundedRectangle(Shell, ShellEdge, new Rect(c.X, c.Y, c.W, c.H), 12, 12);
        dc.DrawRoundedRectangle(Inside, PartEdge, new Rect(c.X + 11, c.Y + 7, c.W - 22, c.H - 16), 6, 6);

        // Power supply cover along the bottom
        dc.DrawRectangle(MetalDark, PartEdge, new Rect(c.X + 11, 398, c.W - 22, 67));
        for (int i = 0; i < 9; i++) dc.DrawRoundedRectangle(Slot, null, new Rect(620 + i * 11, 412, 5, 38), 2.5, 2.5);

        var b = PcScene.Board;
        dc.DrawRoundedRectangle(Pcb, Faint, new Rect(b.X, b.Y, b.W, b.H), 4, 4);
        for (int i = 0; i < 5; i++) dc.DrawLine(Faint, new Point(330 + i * 6, 226), new Point(420 + i * 22, 264)); // traces
        var io = PcScene.IoCover;
        dc.DrawRoundedRectangle(Metal, PartEdge, new Rect(io.X, io.Y, io.W, io.H), 5, 5);
        dc.DrawRoundedRectangle(Metal, PartEdge, new Rect(330, 48, 140, 26), 4, 4);  // VRM heatsink
        for (int i = 1; i < 14; i++) dc.DrawLine(Fins, new Point(330 + i * 10, 52), new Point(330 + i * 10, 70));
        dc.DrawRoundedRectangle(MetalDark, PartEdge, new Rect(330, 232, 150, 24), 4, 4); // M.2 cover
        dc.DrawRoundedRectangle(MetalDark, PartEdge, new Rect(478, 350, 82, 30), 4, 4);  // chipset
        dc.DrawRoundedRectangle(Slot, Faint, new Rect(300, 358, 160, 8), 2, 2);          // free slot

        var m = PcScene.Memory;
        for (int i = 0; i < 4; i++)
        {
            double x = m.X + i * (m.W / 4);
            dc.DrawRoundedRectangle(i % 2 == 1 ? Metal : Slot, i % 2 == 1 ? PartEdge : Faint, new Rect(x + 1.5, m.Y, m.W / 4 - 3, m.H), 2, 2);
        }

        DrawFan(dc, PcScene.Cooler, square: false);

        var g = PcScene.Gpu;
        dc.DrawRoundedRectangle(Metal, PartEdge, new Rect(g.X, g.Y, g.W, g.H), 7, 7);
        dc.DrawRectangle(MetalDark, null, new Rect(g.X + 1, g.Y + 32, g.W - 2, 9));
        for (int i = 0; i < 26; i++) dc.DrawLine(Fins, new Point(g.X + 20 + i * 11, g.Y + 47), new Point(g.X + 14 + i * 11, g.Bottom - 7));
        dc.DrawRectangle(Slot, null, new Rect(g.X - 6, g.Y - 6, 6, g.H + 14)); // bracket
        dc.DrawRoundedRectangle(Slot, PartEdge, new Rect(g.X + 16, g.Y + 12, 62, 15), 3, 3);

        foreach (var z in zones)
            switch (z.Slot)
            {
                case SceneSlot.Fan: DrawFan(dc, z.Bounds, square: true); break;
                case SceneSlot.FanEdge: dc.DrawRoundedRectangle(MetalDark, PartEdge, new Rect(z.Bounds.X, z.Bounds.Y, z.Bounds.W, z.Bounds.H), 3, 3); break;
                case SceneSlot.CaseStrip: dc.DrawRectangle(Slot, null, new Rect(z.Bounds.X, z.Bounds.Y, z.Bounds.W, z.Bounds.H)); break;
            }
        if (!zones.Any(z => z.Slot == SceneSlot.Fan))
        {
            // No fan lighting found: an ordinary dark fan
            double s = PcScene.FanColumn.W;
            DrawFan(dc, new SceneRect(PcScene.FanColumn.X, PcScene.FanColumn.MidY - s / 2, s, s), square: true);
        }
    }

    static void DrawFan(DrawingContext dc, SceneRect b, bool square)
    {
        var c = new Point(b.MidX, b.MidY);
        double r = b.W / 2;
        if (square)
        {
            dc.DrawRoundedRectangle(MetalDark, PartEdge, new Rect(b.X, b.Y, b.W, b.H), 9, 9);
            foreach (var (sx, sy) in new[] { (-1, -1), (1, -1), (-1, 1), (1, 1) })
                dc.DrawEllipse(Slot, null, new Point(c.X + sx * r * 0.86, c.Y + sy * r * 0.86), 3, 3);
        }
        else dc.DrawEllipse(MetalDark, PartEdge, c, r, r);
        dc.DrawEllipse(FanHole, null, c, r * 0.92, r * 0.92);
        const int blades = 7;
        for (int i = 0; i < blades; i++)
        {
            double a = 2 * Math.PI * i / blades;
            Point P(double radius, double turn) => new(c.X + radius * r * Math.Sin(a + turn), c.Y - radius * r * Math.Cos(a + turn));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(P(0.2, 0), isFilled: true, isClosed: true);
                ctx.QuadraticBezierTo(P(0.55, 0.05), P(0.76, 0.42), isStroked: true, isSmoothJoin: true);
                ctx.ArcTo(P(0.76, 0.98), new Size(r * 0.76, r * 0.76), 0, false, SweepDirection.Clockwise, true, true);
                ctx.QuadraticBezierTo(P(0.5, 0.75), P(0.2, 0.7), isStroked: true, isSmoothJoin: true);
            }
            g.Freeze();
            dc.DrawGeometry(Blade, Faint, g);
        }
        dc.DrawEllipse(Metal, PartEdge, c, r * 0.26, r * 0.26);
    }

    static void DrawDeskItem(DrawingContext dc, SceneZone z)
    {
        var b = z.Bounds;
        switch (z.Slot)
        {
            case SceneSlot.Keyboard:
            {
                dc.DrawEllipse(Shadow, null, new Point(b.MidX, b.Bottom + 4), b.W * 0.56, 26);
                double far = b.W / 2 * PcScene.FarEdge + 8, near = b.W / 2 + 9, top = b.Y - 7, bottom = b.Bottom + 6;
                dc.DrawGeometry(KeyboardFront, null, Quad(b.MidX, near - 1, near - 3, bottom - 4, bottom + 7));
                dc.DrawGeometry(KeyboardTop, PartEdge, Quad(b.MidX, far, near, top, bottom));
                break;
            }
            case SceneSlot.Mouse:
            {
                dc.DrawEllipse(Shadow, null, new Point(b.MidX, b.Bottom - 4), b.W * 0.8, 20);
                double rx = b.W / 2;
                dc.DrawRoundedRectangle(KeyboardFront, null, new Rect(b.X, b.Y + 5, b.W, b.H), rx, rx);
                dc.DrawRoundedRectangle(KeyboardTop, PartEdge, new Rect(b.X, b.Y, b.W, b.H), rx, rx);
                dc.DrawLine(Fins, new Point(b.MidX, b.Y + 2), new Point(b.MidX, b.Y + b.H * 0.42));
                dc.DrawLine(Fins, new Point(b.X + 3, b.Y + b.H * 0.42), new Point(b.Right - 3, b.Y + b.H * 0.42));
                break;
            }
            case SceneSlot.Headset:
            {
                dc.DrawEllipse(Shadow, null, new Point(b.MidX, b.Bottom), b.W * 0.6, 14);
                var band = new Pen(MetalDark, 9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                var arc = new StreamGeometry();
                using (var ctx = arc.Open())
                {
                    ctx.BeginFigure(new Point(b.X + b.W * 0.12, b.Y + b.H * 0.6), false, false);
                    ctx.ArcTo(new Point(b.Right - b.W * 0.12, b.Y + b.H * 0.6), new Size(b.W * 0.38, b.H * 0.5), 0, false, SweepDirection.Clockwise, true, true);
                }
                dc.DrawGeometry(null, band, arc);
                foreach (double x in new[] { b.X + b.W * 0.12, b.Right - b.W * 0.12 })
                    dc.DrawRoundedRectangle(Metal, PartEdge, new Rect(x - 11, b.Y + b.H * 0.48, 22, b.H * 0.48), 9, 9);
                break;
            }
            case SceneSlot.DeskStrip:
                dc.DrawRoundedRectangle(Slot, null, new Rect(b.X - 2, b.Y - 1, b.W + 4, b.H + 2), 3, 3);
                break;
            case SceneSlot.Shelf:
                dc.DrawEllipse(Shadow, null, new Point(b.MidX, b.Bottom), b.W * 0.7, 9);
                dc.DrawRoundedRectangle(MetalDark, PartEdge, new Rect(b.X, b.Y, b.W, b.H), 5, 5);
                break;
        }
    }

    static void DrawGlass(DrawingContext dc)
    {
        var c = PcScene.Case;
        var inner = new Rect(c.X + 11, c.Y + 7, c.W - 22, c.H - 16);
        dc.PushClip(new RectangleGeometry(inner, 6, 6));
        foreach (var (x, width) in new[] { (430.0, 70.0), (520.0, 22.0) })
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(x, c.Y), true, true);
                ctx.PolyLineTo([new Point(x + width, c.Y), new Point(x + width - 230, c.Bottom), new Point(x - 230, c.Bottom)], true, false);
            }
            g.Freeze();
            dc.DrawGeometry(Glass, null, g);
        }
        dc.Pop();
        foreach (double x in new[] { c.X + 22, c.Right - 22 })
            foreach (double y in new[] { c.Y + 18, c.Bottom - 20 })
                dc.DrawEllipse(Metal, PartEdge, new Point(x, y), 4, 4);
    }

    /// <summary>A shape lying on the desk: narrower at its far (top) edge.</summary>
    static StreamGeometry Quad(double x, double far, double near, double top, double bottom)
    {
        const double r = 7;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(x - far + r, top), true, true);
            ctx.LineTo(new Point(x + far - r, top), true, true);
            ctx.QuadraticBezierTo(new Point(x + far, top), new Point(x + far + 1, top + r), true, true);
            ctx.LineTo(new Point(x + near - 1, bottom - r), true, true);
            ctx.QuadraticBezierTo(new Point(x + near, bottom), new Point(x + near - r, bottom), true, true);
            ctx.LineTo(new Point(x - near + r, bottom), true, true);
            ctx.QuadraticBezierTo(new Point(x - near, bottom), new Point(x - near + 1, bottom - r), true, true);
            ctx.LineTo(new Point(x - far - 1, top + r), true, true);
            ctx.QuadraticBezierTo(new Point(x - far, top), new Point(x - far + r, top), true, true);
        }
        g.Freeze();
        return g;
    }

    // ── Labels, in DIPs ──

    void DrawLabels(DrawingContext dc, IReadOnlyList<SceneZone> zones, Func<double, double, Point> at, double w, double h, double dip)
    {
        FormattedText Text(string s, bool title, bool lit, double max, TextAlignment align, int lines = 1) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, title ? FaceBold : Face, title ? 12 : 11, title ? lit ? LabelTitle : NameOff : NameOff, dip)
            { MaxTextWidth = Math.Max(20, max), MaxLineCount = lines, Trimming = TextTrimming.CharacterEllipsis, TextAlignment = align };

        // On the desk: the name under the device
        foreach (var z in zones.Where(z => z.Zone == 0 && z.Slot is SceneSlot.Keyboard or SceneSlot.Mouse or SceneSlot.Headset or SceneSlot.Shelf))
        {
            var item = _items[z.Device];
            var name = Text(item.Note is null ? item.Name : $"{item.Name} · {item.Note}", true, item.Lit, z.Slot == SceneSlot.Keyboard ? 420 : 170, TextAlignment.Center);
            var p = at(z.Bounds.MidX, z.Bounds.Bottom + 17);
            double y = Math.Min(p.Y, h - name.Height - 2);
            dc.DrawText(name, new Point(Math.Clamp(p.X - name.MaxTextWidth / 2, 0, Math.Max(0, w - name.MaxTextWidth)), y));
        }

        // In the case: beside it, with a line to the part
        double caseLeft = at(PcScene.Case.X, 0).X, caseRight = at(PcScene.Case.Right, 0).X;
        double room = Math.Min(230, caseLeft - 34);
        if (room < 84) return;
        var labels = zones.GroupBy(z => (z.Device, Part: PartOf(z.Slot))).Where(g => g.Key.Part.Length > 0).Select(g =>
        {
            var item = _items[g.Key.Device];
            var first = g.First();
            bool right = first.Slot is SceneSlot.Fan or SceneSlot.FanEdge;
            int n = g.Count();
            string title = right && n > 1 ? $"{n} fans" : g.Key.Part;
            // A header only tells that something is plugged in, so name the header rather than claim a cooler model
            string sub = first.Slot is SceneSlot.Cooler or SceneSlot.CaseStrip && item.ZoneNames is { } names ? names[first.Zone] : item.Name;
            if (item.Note is { } note) sub = $"{sub}, {note}";
            var target = first.Slot switch
            {
                SceneSlot.Gpu => at(PcScene.Gpu.X + 10, PcScene.Gpu.Y + 52),
                SceneSlot.Board => at(PcScene.IoCover.X + 8, PcScene.IoCover.Y + 16),
                SceneSlot.Cooler => at(PcScene.Cooler.X + 6, PcScene.Cooler.MidY),
                SceneSlot.Memory => at(PcScene.Memory.X + 4, PcScene.Memory.Bottom - 8),
                SceneSlot.Fan => at(first.Bounds.Right - 6, first.Bounds.MidY),
                SceneSlot.FanEdge => at(first.Bounds.Right, first.Bounds.MidY),
                _ => at(first.Bounds.X + 4, first.Bounds.MidY),
            };
            return (Right: right, Target: target, item.Lit, Title: title, Sub: sub);
        }).OrderBy(l => l.Target.Y).ToList();

        foreach (bool right in new[] { false, true })
        {
            double floor = 6;
            foreach (var l in labels.Where(l => l.Right == right))
            {
                var align = right ? TextAlignment.Left : TextAlignment.Right;
                var title = Text(l.Title, true, l.Lit, room, align);
                var sub = Text(l.Sub, false, l.Lit, room, align, lines: 2);
                double y = Math.Max(floor, l.Target.Y - title.Height / 2);
                double x = right ? caseRight + 26 : caseLeft - 26 - room;
                dc.DrawText(title, new Point(x, y));
                dc.DrawText(sub, new Point(x, y + title.Height + 1));
                var from = new Point(right ? caseRight + 20 : caseLeft - 20, y + title.Height / 2);
                var bend = new Point(right ? caseRight + 6 : caseLeft - 6, l.Target.Y);
                dc.DrawLine(Leader, from, bend);
                dc.DrawLine(Leader, bend, l.Target);
                dc.DrawEllipse(LabelTitle, null, l.Target, 2, 2);
                floor = y + title.Height + sub.Height + 9;
            }
        }
    }

    static string PartOf(SceneSlot slot) => slot switch
    {
        SceneSlot.Cooler => "CPU cooler",
        SceneSlot.Board => "Motherboard",
        SceneSlot.Gpu => "Graphics card",
        SceneSlot.Memory => "Memory",
        SceneSlot.Fan or SceneSlot.FanEdge => "Fan",
        SceneSlot.CaseStrip => "Light strip",
        _ => "",
    };

    static LinearGradientBrush Gradient(Color a, Color b, double angle)
    {
        var g = new LinearGradientBrush(a, b, angle);
        g.Freeze();
        return g;
    }

    static RadialGradientBrush MakeShadow()
    {
        var g = new RadialGradientBrush(Color.FromArgb(0xb0, 0, 0, 0), Color.FromArgb(0, 0, 0, 0));
        g.Freeze();
        return g;
    }
}
