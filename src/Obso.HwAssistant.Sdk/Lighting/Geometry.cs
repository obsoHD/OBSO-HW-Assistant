using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>What a zone's LEDs physically look like.</summary>
public enum LayoutShape : byte
{
    /// <summary>A straight run of LEDs (strip, light bar, a mouse's LEDs when nothing better is known).</summary>
    Strip,
    /// <summary>LEDs on a circle, e.g. a fan. LED 0 at the top, then clockwise.</summary>
    Ring,
    /// <summary>A rows × columns grid, row-major, every cell present.</summary>
    Matrix,
    /// <summary>A key matrix with real key positions; cells without a key are not present.</summary>
    Keys,
    /// <summary>A single LED.</summary>
    Point,
}

/// <summary>One LED of a layout in device-local millimetres (x right, y down).</summary>
/// <param name="X">Millimetres from the zone's left edge.</param>
/// <param name="Y">Millimetres from the zone's top edge.</param>
/// <param name="Present">False for a matrix cell that has no LED: the engine keeps it black.</param>
/// <param name="Key">Key name for keyboard LEDs ("w", "f1", "underglow-3"), used by layer masks.</param>
public readonly record struct LedSpot(float X, float Y, bool Present = true, string? Key = null);

/// <summary>
/// Where each LED of one zone sits, in device-local millimetres. Immutable. Built by the providers
/// (<see cref="Strip"/>, <see cref="Ring"/>, <see cref="Matrix"/>, <see cref="FromKeys"/>), never per frame.
/// </summary>
public sealed class LedLayout
{
    /// <summary>LED spacing of a typical 60 LEDs/m strip.</summary>
    public const float StripPitchMm = 16.7f;
    /// <summary>One key unit (1u).</summary>
    public const float KeyPitchMm = 19.05f;
    /// <summary>A 120 mm fan.</summary>
    public const float FanDiameterMm = 120f;

    readonly LedSpot[] _leds;

    public LedLayout(LayoutShape shape, float width, float height, IReadOnlyList<LedSpot> leds)
    {
        ArgumentNullException.ThrowIfNull(leds);
        if (!float.IsFinite(width) || !float.IsFinite(height) || width < 0 || height < 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Layout size must be finite and not negative.");
        _leds = [.. leds];
        foreach (var s in _leds)
            if (!float.IsFinite(s.X) || !float.IsFinite(s.Y)) throw new ArgumentException("LED positions must be finite.", nameof(leds));
        Shape = shape;
        Width = width;
        Height = height;
    }

    public LayoutShape Shape { get; }
    /// <summary>Size of the zone in millimetres; LED positions fall within it.</summary>
    public float Width { get; }
    public float Height { get; }
    public IReadOnlyList<LedSpot> Leds => _leds;
    public int Count => _leds.Length;

    /// <summary>A straight horizontal run; one LED becomes a <see cref="LayoutShape.Point"/>.</summary>
    public static LedLayout Strip(int count, float pitchMm = StripPitchMm)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 1) return new LedLayout(LayoutShape.Point, pitchMm, pitchMm, [new LedSpot(pitchMm / 2, pitchMm / 2)]);
        var leds = new LedSpot[count];
        for (int i = 0; i < count; i++) leds[i] = new LedSpot((i + 0.5f) * pitchMm, pitchMm / 2);
        return new LedLayout(LayoutShape.Strip, count * pitchMm, pitchMm, leds);
    }

    /// <summary><paramref name="count"/> LEDs on a circle, LED 0 at the top, then clockwise.</summary>
    public static LedLayout Ring(int count, float diameterMm = FanDiameterMm)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 1) return new LedLayout(LayoutShape.Point, diameterMm, diameterMm, [new LedSpot(diameterMm / 2, diameterMm / 2)]);
        float c = diameterMm / 2, r = diameterMm * 0.42f;
        var leds = new LedSpot[count];
        for (int i = 0; i < count; i++)
        {
            double a = 2 * Math.PI * i / count;
            leds[i] = new LedSpot((float)(c + r * Math.Sin(a)), (float)(c - r * Math.Cos(a)));
        }
        return new LedLayout(LayoutShape.Ring, diameterMm, diameterMm, leds);
    }

    /// <summary>A rows × columns grid, row-major (index = row * cols + col).</summary>
    public static LedLayout Matrix(int rows, int cols, float pitchMm = KeyPitchMm)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cols);
        var leds = new LedSpot[rows * cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                leds[r * cols + c] = new LedSpot((c + 0.5f) * pitchMm, (r + 0.5f) * pitchMm);
        return new LedLayout(LayoutShape.Matrix, cols * pitchMm, rows * pitchMm, leds);
    }

    /// <summary>
    /// A keyboard from a key-geometry file: one LED per matrix cell (row-major), at the centre of its
    /// key. Cells with no key are not present. Underglow LEDs (the file's <c>edge</c> list) are spread
    /// evenly around the outline, clockwise from the bottom-left corner, in the order given.
    /// </summary>
    public static LedLayout FromKeys(KeyLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        int rows = layout.Matrix.Rows, cols = layout.Matrix.Cols;
        float unit = (float)layout.Unit;
        var leds = new LedSpot[rows * cols];
        for (int i = 0; i < leds.Length; i++) leds[i] = new LedSpot(0, 0, Present: false);

        double right = 0, bottom = 0;
        foreach (var k in layout.Keys)
        {
            right = Math.Max(right, k.X + k.W);
            bottom = Math.Max(bottom, k.Y + k.H);
        }
        var edge = layout.Edge ?? [];
        float margin = edge.Count > 0 ? unit * 0.4f : 0;
        float width = (float)right * unit + 2 * margin, height = (float)bottom * unit + 2 * margin;
        foreach (var k in layout.Keys)
            leds[k.Row * cols + k.Col] = new LedSpot(margin + (float)(k.X + k.W / 2) * unit, margin + (float)(k.Y + k.H / 2) * unit, true, k.Key);

        // Perimeter walk: up the left side, across the top, down the right, back along the bottom.
        float x0 = margin / 2, y0 = margin / 2, x1 = width - margin / 2, y1 = height - margin / 2;
        float sideV = y1 - y0, sideH = x1 - x0, perimeter = 2 * (sideV + sideH);
        for (int e = 0; e < edge.Count; e++)
        {
            float d = (e + 0.5f) / edge.Count * perimeter;
            float x, y;
            if (d < sideV) { x = x0; y = y1 - d; }
            else if ((d -= sideV) < sideH) { x = x0 + d; y = y0; }
            else if ((d -= sideH) < sideV) { x = x1; y = y0 + d; }
            else { d -= sideV; x = Math.Max(x0, x1 - d); y = y1; }
            var spec = edge[e];
            leds[spec.Row * cols + spec.Col] = new LedSpot(x, y, true, spec.Key ?? $"underglow-{e + 1}");
        }
        return new LedLayout(LayoutShape.Keys, width, height, leds);
    }

    /// <summary>The layout used when nothing better is known: rings for fan hubs and coolers, strips for everything else.</summary>
    public static LedLayout Default(DeviceKind kind, int count) =>
        kind is DeviceKind.FanHub or DeviceKind.Cooler ? Ring(count) : Strip(count);
}

/// <summary>
/// The LED layouts of all of a device's zones, in the device's zone order, plus an optional device id
/// (from the device database) that layer masks can name. Zones are stacked top to bottom in one
/// device-local space, 10 mm apart.
/// </summary>
public sealed class DeviceGeometry
{
    const float ZoneGapMm = 10;
    readonly LedLayout[] _zones;
    readonly (float X, float Y)[] _offsets;

    public DeviceGeometry(IReadOnlyList<LedLayout> zones, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(zones);
        _zones = [.. zones];
        foreach (var z in _zones) ArgumentNullException.ThrowIfNull(z, nameof(zones));
        Id = string.IsNullOrWhiteSpace(id) ? null : id.Trim().ToLowerInvariant();
        _offsets = new (float, float)[_zones.Length];
        float y = 0, w = 0;
        for (int i = 0; i < _zones.Length; i++)
        {
            _offsets[i] = (0, y);
            y += _zones[i].Height + (i < _zones.Length - 1 ? ZoneGapMm : 0);
            w = Math.Max(w, _zones[i].Width);
        }
        Width = w;
        Height = y;
    }

    /// <summary>Device id from the device database, lowercase, or null.</summary>
    public string? Id { get; }
    public IReadOnlyList<LedLayout> Zones => _zones;
    /// <summary>Size of the whole device in millimetres.</summary>
    public float Width { get; }
    public float Height { get; }
    /// <summary>Top-left corner of zone <paramref name="zone"/> in device-local millimetres.</summary>
    public (float X, float Y) Offset(int zone) => _offsets[zone];

    /// <summary>Default layouts for a device's zones (see <see cref="LedLayout.Default"/>).</summary>
    public static DeviceGeometry Default(DeviceKind kind, IReadOnlyList<LightingZone> zones, string? id = null) =>
        new(zones.Select(z => LedLayout.Default(kind, Math.Max(0, z.LedCount))).ToArray(), id);

    /// <summary>
    /// The best layout the device database knows for an open device: the entry's key-geometry file
    /// when its matrix matches the zone, else a rows × rowLength grid when the entry gives one, else
    /// the default for its kind.
    /// </summary>
    public static DeviceGeometry For(DeviceEntry entry, IReadOnlyList<LightingZone> zones, KeyLayout? keys)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(zones);
        var layouts = new LedLayout[zones.Count];
        int? rows = entry.Param("rows"), cols = entry.Param("rowLength");
        for (int i = 0; i < zones.Count; i++)
        {
            int n = Math.Max(0, zones[i].LedCount);
            if (i == 0 && keys is not null && keys.Matrix.Rows * keys.Matrix.Cols == n) layouts[i] = LedLayout.FromKeys(keys);
            else if (i == 0 && rows is > 0 && cols is > 0 && rows * cols == n) layouts[i] = LedLayout.Matrix(rows.Value, cols.Value);
            else layouts[i] = LedLayout.Default(entry.Kind, n);
        }
        return new DeviceGeometry(layouts, entry.Id);
    }

    /// <summary>This geometry with any zone whose LED count doesn't match the device replaced by the default.</summary>
    public DeviceGeometry FitTo(DeviceKind kind, IReadOnlyList<LightingZone> zones)
    {
        bool fits = _zones.Length == zones.Count;
        for (int i = 0; fits && i < zones.Count; i++) fits = _zones[i].Count == Math.Max(0, zones[i].LedCount);
        if (fits) return this;
        var fixedZones = new LedLayout[zones.Count];
        for (int i = 0; i < zones.Count; i++)
        {
            int n = Math.Max(0, zones[i].LedCount);
            fixedZones[i] = i < _zones.Length && _zones[i].Count == n ? _zones[i] : LedLayout.Default(kind, n);
        }
        return new DeviceGeometry(fixedZones, Id);
    }
}

/// <summary>
/// Where a device sits on the shared lighting canvas. The canvas is a unit square: x 0..1 left to
/// right, y 0..1 top to bottom, and at <see cref="Scale"/> 1 one unit is a metre.
/// </summary>
/// <param name="X">Centre of the device on the canvas, 0..1.</param>
/// <param name="Y">Centre of the device on the canvas, 0..1.</param>
/// <param name="Scale">Size multiplier: 1 = real size (1 canvas unit = 1000 mm).</param>
/// <param name="Rotation">Clockwise, in degrees.</param>
public readonly record struct Placement(double X, double Y, double Scale = 1, double Rotation = 0);

/// <summary>
/// One LED as an effect sees it: everything needed to draw it at its real position, computed when
/// layouts or placements change, never per frame.
/// </summary>
/// <param name="X">Canvas position, left to right: 0..1 on the canvas, beyond it for a device placed partly off it.</param>
/// <param name="Y">Canvas position, top to bottom: 0..1 on the canvas, beyond it for a device placed partly off it.</param>
/// <param name="U">Position across its own zone 0..1, left to right.</param>
/// <param name="V">Position across its own zone 0..1, top to bottom.</param>
/// <param name="Radius">Distance from the zone centre, 0 (centre) .. 1 (edge).</param>
/// <param name="Angle">Angle around the zone centre in turns 0..1, 0 = straight up, clockwise.</param>
/// <param name="T">Position along the zone in LED order, 0 (first) .. 1 (last).</param>
/// <param name="Index">LED index within the zone.</param>
/// <param name="Key">Key name for keyboard LEDs, else null.</param>
/// <param name="Shape">Shape of the zone the LED belongs to.</param>
/// <param name="Present">False for a matrix cell without an LED; the engine keeps it black.</param>
public readonly record struct LedPoint(
    float X, float Y, float U, float V, float Radius, float Angle, float T, int Index, string? Key, LayoutShape Shape, bool Present = true);

/// <summary>One device to arrange on the canvas: its kind and size in millimetres.</summary>
public readonly record struct CanvasItem(DeviceKind Kind, double WidthMm, double HeightMm);

/// <summary>
/// The shared canvas: default arrangement of devices by kind, and turning layouts plus placements
/// into per-LED <see cref="LedPoint"/>s. Pure functions; called when devices, layouts or placements change.
/// </summary>
public static class LightingCanvas
{
    /// <summary>Millimetres per canvas unit at scale 1.</summary>
    public const double MmPerUnit = 1000;

    // Where each kind goes by default (centre) and the largest it may be (longest side, canvas units).
    // Roughly a desk seen from the front: case parts top-left, the keyboard bottom-centre, mouse right.
    static (double X, double Y, double Max) Anchor(DeviceKind kind) => kind switch
    {
        DeviceKind.Keyboard => (0.5, 0.82, 0.62),
        DeviceKind.Mouse => (0.9, 0.84, 0.1),
        DeviceKind.Headset => (0.9, 0.6, 0.14),
        DeviceKind.Gpu => (0.4, 0.5, 0.34),
        DeviceKind.Motherboard => (0.4, 0.26, 0.28),
        DeviceKind.Memory => (0.62, 0.2, 0.12),
        DeviceKind.FanHub => (0.1, 0.3, 0.42),
        DeviceKind.LedStrip => (0.5, 0.05, 0.9),
        DeviceKind.Cooler => (0.4, 0.26, 0.13),
        DeviceKind.Mousepad => (0.9, 0.84, 0.2),
        DeviceKind.Monitor => (0.75, 0.4, 0.4),
        DeviceKind.Speaker => (0.75, 0.6, 0.2),
        _ => (0.75, 0.4, 0.2),
    };

    /// <summary>
    /// A sensible default placement for each device, without a surface editor: keyboard centre-bottom,
    /// mouse and headset right, GPU, motherboard and memory centre-top, fans and case strips left and
    /// top. Further devices of the same kind sit to the right of the first. Big devices are shrunk to fit.
    /// </summary>
    public static Placement[] AutoArrange(IReadOnlyList<CanvasItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var result = new Placement[items.Count];
        var used = new Dictionary<DeviceKind, double>(); // x already taken by earlier devices of a kind
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var (ax, ay, max) = Anchor(it.Kind);
            double longest = Math.Max(1, Math.Max(SafeSize(it.WidthMm), SafeSize(it.HeightMm)));
            double scale = Math.Min(1, max * MmPerUnit / longest);
            double w = SafeSize(it.WidthMm) * scale / MmPerUnit;
            double x = ax;
            if (used.TryGetValue(it.Kind, out var right)) x = right + 0.03 + w / 2;
            used[it.Kind] = x + w / 2;
            result[i] = new Placement(Math.Clamp(x, 0.05, 0.95), ay, scale, 0);
        }
        return result;
    }

    static double SafeSize(double mm) => double.IsFinite(mm) && mm > 0 ? mm : 0;

    /// <summary>
    /// Every LED of a device on the canvas: one array per zone, in LED order. A device placed partly
    /// off the canvas keeps its shape: its LEDs get positions below 0 or above 1 (effects draw them as
    /// if the canvas went on) instead of piling up on the edge.
    /// </summary>
    public static LedPoint[][] Bake(DeviceGeometry geometry, Placement placement)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        double scale = (double.IsFinite(placement.Scale) && placement.Scale > 0 ? placement.Scale : 1) / MmPerUnit;
        double rot = (double.IsFinite(placement.Rotation) ? placement.Rotation : 0) * Math.PI / 180;
        double cos = Math.Cos(rot), sin = Math.Sin(rot);
        double px = double.IsFinite(placement.X) ? placement.X : 0.5, py = double.IsFinite(placement.Y) ? placement.Y : 0.5;
        double cx = geometry.Width / 2.0, cy = geometry.Height / 2.0;
        var result = new LedPoint[geometry.Zones.Count][];
        for (int z = 0; z < geometry.Zones.Count; z++)
        {
            var layout = geometry.Zones[z];
            var (ox, oy) = geometry.Offset(z);
            int n = layout.Count;
            var points = new LedPoint[n];
            double zcx = layout.Width / 2.0, zcy = layout.Height / 2.0;
            double half = Math.Max(layout.Width, layout.Height) / 2.0;
            for (int i = 0; i < n; i++)
            {
                var s = layout.Leds[i];
                double lx = s.X + ox - cx, ly = s.Y + oy - cy;
                double x = px + (lx * cos - ly * sin) * scale;
                double y = py + (lx * sin + ly * cos) * scale;
                double dx = s.X - zcx, dy = s.Y - zcy;
                double radius = half > 0 ? Math.Sqrt(dx * dx + dy * dy) / half : 0;
                double angle = Math.Atan2(dx, -dy) / (2 * Math.PI);
                if (angle < 0) angle += 1;
                points[i] = new LedPoint(
                    (float)x, (float)y,
                    layout.Width > 0 ? Math.Clamp(s.X / layout.Width, 0, 1) : 0.5f,
                    layout.Height > 0 ? Math.Clamp(s.Y / layout.Height, 0, 1) : 0.5f,
                    (float)Math.Clamp(radius, 0, 1), (float)angle,
                    n > 1 ? (float)i / (n - 1) : 0, i, s.Key, layout.Shape, s.Present);
            }
            result[z] = points;
        }
        return result;
    }

    /// <summary>
    /// Distance along a direction across the canvas, about 0 at the side the motion starts from and 1
    /// at the side it moves to (a little beyond for corners). Direction is in degrees: 0 = to the
    /// right, 90 = up, 180 = to the left, 270 = down.
    /// </summary>
    public static double Along(in LedPoint p, double directionDegrees)
    {
        double a = directionDegrees * (Math.PI / 180);
        return (p.X - 0.5) * Math.Cos(a) - (p.Y - 0.5) * Math.Sin(a) + 0.5;
    }

    /// <summary>Distance across a direction (perpendicular to <see cref="Along"/>), about 0..1.</summary>
    public static double Across(in LedPoint p, double directionDegrees)
    {
        double a = directionDegrees * (Math.PI / 180);
        return (p.X - 0.5) * Math.Sin(a) + (p.Y - 0.5) * Math.Cos(a) + 0.5;
    }
}
