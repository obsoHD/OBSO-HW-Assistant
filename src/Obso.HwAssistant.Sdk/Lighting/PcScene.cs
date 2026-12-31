using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>The part of the PC picture a lighting zone is drawn on.</summary>
public enum SceneSlot : byte { Keyboard, Mouse, Headset, Gpu, Cooler, Board, Memory, Fan, FanEdge, CaseStrip, DeskStrip, Shelf }

/// <summary>A rectangle in scene units (see <see cref="PcScene"/>).</summary>
public readonly record struct SceneRect(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public double MidX => X + W / 2;
    public double MidY => Y + H / 2;
}

/// <summary>One LED in the picture: centre and lit size in scene units. Zero width = no LED there.</summary>
public readonly record struct SceneLed(double X, double Y, double W, double H);

/// <summary>One device to put in the picture, with its zones' names (used to tell a board's ARGB headers from its own LEDs).</summary>
public sealed record SceneDevice(DeviceKind Kind, DeviceGeometry Geometry, KeyLayout? Keys = null, IReadOnlyList<string>? ZoneNames = null);

/// <summary>Where one zone of one device is drawn. <see cref="Leds"/> is in the zone's LED order.</summary>
public sealed record SceneZone(int Device, int Zone, SceneSlot Slot, SceneRect Bounds, SceneLed[] Leds);

/// <summary>
/// The picture of a PC on a desk used by the lighting page: a case seen through its glass side with the
/// cooler, memory, graphics card and fans where they normally sit, and the keyboard and mouse in front.
/// Only a picture: what effects see is still <see cref="LightingCanvas"/>, so nothing on the hardware
/// changes. Where a part really is can't be detected, so a board's first ARGB header is assumed to be
/// the CPU cooler and further ones light strips in the case. One unit is about a millimetre. Pure functions.
/// </summary>
public static class PcScene
{
    public const double Width = 1000, Height = 690;
    /// <summary>How far down a surface lying on the desk is squashed by the viewing angle.</summary>
    public const double DeskTilt = 0.62;
    /// <summary>Width of a desk item's far edge relative to its near edge.</summary>
    public const double FarEdge = 0.94;
    /// <summary>Fans that fit in the column facing the glass; further ones are seen edge-on at the top and bottom.</summary>
    public const int FacingFans = 3;

    public static SceneRect Case { get; } = new(250, 8, 500, 466);
    public static SceneRect Board { get; } = new(270, 38, 300, 348);
    public static SceneRect Cooler { get; } = new(334, 86, 128, 128);
    public static SceneRect Memory { get; } = new(490, 72, 58, 160);
    public static SceneRect Gpu { get; } = new(270, 268, 316, 74);
    public static SceneRect IoCover { get; } = new(272, 44, 46, 176);
    public static SceneRect FanColumn { get; } = new(606, 34, 120, 356);
    public static SceneRect KeyboardArea { get; } = new(160, 536, 590, 112);
    public static SceneRect MouseArea { get; } = new(800, 550, 66, 84);
    public static SceneRect HeadsetArea { get; } = new(890, 500, 90, 100);

    /// <summary>Places every zone of every device; one result per zone, in device and zone order.</summary>
    public static IReadOnlyList<SceneZone> Arrange(IReadOnlyList<SceneDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var slots = new List<(int Device, int Zone, SceneSlot Slot, LedLayout Layout)>();
        bool coolerTaken = false;
        int fans = 0;
        for (int d = 0; d < devices.Count; d++)
            for (int z = 0; z < devices[d].Geometry.Zones.Count; z++)
            {
                var layout = devices[d].Geometry.Zones[z];
                var slot = SlotOf(devices[d], z, layout, ref coolerTaken, ref fans);
                slots.Add((d, z, slot, layout));
            }

        var total = slots.GroupBy(s => s.Slot).ToDictionary(g => g.Key, g => g.Count());
        var used = new Dictionary<SceneSlot, int>();
        var result = new List<SceneZone>(slots.Count);
        foreach (var (d, z, slot, layout) in slots)
        {
            int index = used.GetValueOrDefault(slot);
            used[slot] = index + 1;
            result.Add(Place(d, z, slot, index, total[slot], layout, devices[d].Keys));
        }
        return result;
    }

    static SceneSlot SlotOf(SceneDevice device, int zone, LedLayout layout, ref bool coolerTaken, ref int fans)
    {
        string name = device.ZoneNames is { } names && zone < names.Count ? names[zone] : "";
        switch (device.Kind)
        {
            case DeviceKind.Keyboard: return SceneSlot.Keyboard;
            case DeviceKind.Mouse: return SceneSlot.Mouse;
            case DeviceKind.Headset: return SceneSlot.Headset;
            case DeviceKind.Gpu: return SceneSlot.Gpu;
            case DeviceKind.Memory: return SceneSlot.Memory;
            case DeviceKind.LedStrip: return SceneSlot.DeskStrip;
            case DeviceKind.FanHub:
                if (name.Contains("strip", StringComparison.OrdinalIgnoreCase)) return SceneSlot.CaseStrip;
                return fans++ < FacingFans ? SceneSlot.Fan : SceneSlot.FanEdge;
            case DeviceKind.Motherboard:
                if (!name.StartsWith("ARGB", StringComparison.OrdinalIgnoreCase)) return SceneSlot.Board;
                if (coolerTaken) return SceneSlot.CaseStrip;
                coolerTaken = true;
                return SceneSlot.Cooler;
            default: return SceneSlot.Shelf;
        }
    }

    static SceneZone Place(int device, int zone, SceneSlot slot, int index, int count, LedLayout layout, KeyLayout? keys)
    {
        int n = layout.Count;
        switch (slot)
        {
            case SceneSlot.Keyboard:
            {
                var area = Column(KeyboardArea, index, count, 14);
                double s = Math.Min(area.W / Math.Max(1, layout.Width), area.H / (Math.Max(1, layout.Height) * DeskTilt));
                double w = layout.Width * s, h = layout.Height * s * DeskTilt;
                var b = new SceneRect(area.MidX - w / 2, area.MidY - h / 2, w, h);
                return new(device, zone, slot, b, KeyLeds(layout, keys, b, s));
            }
            case SceneSlot.Mouse:
            {
                var b = Column(MouseArea, index, count, 6);
                return new(device, zone, slot, b, MouseLeds(n, b));
            }
            case SceneSlot.Headset:
            {
                var b = Column(HeadsetArea, index, count, 6);
                var leds = new SceneLed[n];
                for (int i = 0; i < n; i++)
                {
                    int perCup = (n + 1) / 2, k = i / 2;
                    double t = perCup > 1 ? (double)k / (perCup - 1) - 0.5 : 0;
                    leds[i] = new(i % 2 == 0 ? b.X + b.W * 0.12 : b.Right - b.W * 0.12, b.Y + b.H * (0.72 + t * 0.3), 7, 7);
                }
                return new(device, zone, slot, b, leds);
            }
            case SceneSlot.Gpu:
            {
                // Lit bar on the card's edge, facing the glass; several zones share it end to end
                var b = Column(new SceneRect(Gpu.X + 96, Gpu.Y + 15, Gpu.W - 118, 9), index, count, 6);
                return new(device, zone, slot, b, Line(n, b, vertical: false));
            }
            case SceneSlot.Cooler:
                return new(device, zone, slot, Cooler, RingLeds(n, Cooler));
            case SceneSlot.Board:
            {
                var b = Column(new SceneRect(IoCover.X + 12, IoCover.Y + 22, 22, IoCover.H - 44), index, count, 4);
                return new(device, zone, slot, b, Line(n, b, vertical: true));
            }
            case SceneSlot.Memory:
            {
                var b = Column(Memory, index, count, 5);
                return new(device, zone, slot, b, Line(n, b, vertical: true));
            }
            case SceneSlot.Fan:
            {
                double size = FanColumn.W, gap = (FanColumn.H - count * size) / (count + 1);
                if (count == FacingFans) { size = (FanColumn.H - 4) / FacingFans; gap = 1; }
                var b = new SceneRect(FanColumn.MidX - size / 2, FanColumn.Y + gap + index * (size + gap), size, size);
                return new(device, zone, slot, b, RingLeds(n, b));
            }
            case SceneSlot.FanEdge:
            {
                // Three along the top, three along the bottom; more than six share those places
                int at = index % 6;
                var b = new SceneRect(276 + at % 3 * 110, at < 3 ? 18 : 377, 104, 13);
                var leds = new SceneLed[n];
                double pitch = Math.Clamp(b.W / Math.Max(1, n), 2.5, 9);
                for (int i = 0; i < n; i++)
                {
                    double a = 2 * Math.PI * i / n;
                    leds[i] = new(b.MidX + Math.Sin(a) * b.W * 0.45, b.MidY - Math.Cos(a) * b.H * 0.22, pitch, 4);
                }
                return new(device, zone, slot, b, leds);
            }
            case SceneSlot.CaseStrip:
            {
                int at = index % 3;
                var b = at switch
                {
                    0 => new SceneRect(264, 392, 472, 5),
                    1 => new SceneRect(264, 14, 472, 4),
                    _ => new SceneRect(592, 40, 5, 340),
                };
                return new(device, zone, slot, b, Line(n, b, vertical: at == 2));
            }
            case SceneSlot.DeskStrip:
            {
                var b = new SceneRect(30, 672 - index % 3 * 8, Width - 60, 5);
                return new(device, zone, slot, b, Line(n, b, vertical: false));
            }
            default:
            {
                var b = Column(new SceneRect(800, 440, 80, 44), index, count, 6);
                return new(device, zone, slot, b, Line(n, new SceneRect(b.X + b.W * 0.12, b.MidY - 4, b.W * 0.76, 8), vertical: false));
            }
        }
    }

    /// <summary>Part <paramref name="index"/> of <paramref name="count"/> side by side in an area.</summary>
    static SceneRect Column(SceneRect area, int index, int count, double gap)
    {
        if (count <= 1) return area;
        double g = Math.Min(gap, area.W / (count * 3)), w = (area.W - g * (count - 1)) / count;
        return new(area.X + index * (w + g), area.Y, w, area.H);
    }

    static SceneLed[] Line(int n, SceneRect b, bool vertical)
    {
        var leds = new SceneLed[n];
        double length = vertical ? b.H : b.W, pitch = length / Math.Max(1, n);
        double lit = n == 1 ? length : Math.Max(1.5, pitch * 0.86);
        for (int i = 0; i < n; i++)
        {
            double at = (i + 0.5) * pitch;
            leds[i] = vertical ? new(b.MidX, b.Y + at, Math.Min(b.W, 9), lit) : new(b.X + at, b.MidY, lit, Math.Min(b.H, 9));
        }
        return leds;
    }

    static SceneLed[] RingLeds(int n, SceneRect b)
    {
        var leds = new SceneLed[n];
        if (n == 1) { leds[0] = new(b.MidX, b.MidY, b.W * 0.3, b.H * 0.3); return leds; }
        double r = b.W * 0.43, size = Math.Clamp(2 * Math.PI * r / Math.Max(1, n) * 0.8, 3, 9);
        for (int i = 0; i < n; i++)
        {
            double a = 2 * Math.PI * i / n;
            leds[i] = new(b.MidX + r * Math.Sin(a), b.MidY - r * Math.Cos(a), size, size);
        }
        return leds;
    }

    /// <summary>Logo on the back, then the wheel, then a line of light around the base from the left side round the back to the right.</summary>
    static SceneLed[] MouseLeds(int n, SceneRect b)
    {
        var leds = new SceneLed[n];
        for (int i = 0; i < n; i++)
        {
            if (i == 0) { leds[i] = new(b.MidX, b.Y + b.H * 0.7, 13, 9); continue; }
            if (i == 1) { leds[i] = new(b.MidX, b.Y + b.H * 0.2, 6, 14); continue; }
            double t = n > 3 ? (double)(i - 2) / (n - 3) : 0.5, a = Math.PI * (1.12 - 1.24 * t);
            leds[i] = new(b.MidX + Math.Cos(a) * (b.W / 2 + 3), b.Y + b.H * 0.5 + Math.Sin(a) * (b.H / 2 + 2), 9, 7);
        }
        return leds;
    }

    static SceneLed[] KeyLeds(LedLayout layout, KeyLayout? keys, SceneRect b, double s)
    {
        Dictionary<int, KeySpec>? specs = null;
        if (layout.Shape == LayoutShape.Keys && keys is not null)
        {
            specs = [];
            foreach (var k in keys.Keys) specs[k.Row * keys.Matrix.Cols + k.Col] = k;
        }
        var leds = new SceneLed[layout.Count];
        for (int i = 0; i < leds.Length; i++)
        {
            var spot = layout.Leds[i];
            if (!spot.Present) continue;
            double v = layout.Height > 0 ? spot.Y / layout.Height : 0.5, near = FarEdge + (1 - FarEdge) * v;
            double w, h;
            if (specs is not null && specs.TryGetValue(i, out var k)) { w = k.W * keys!.Unit - 2.8; h = k.H * keys.Unit - 3.4; }
            else if (layout.Shape == LayoutShape.Keys) { w = 9; h = 4; } // underglow
            else if (layout.Shape == LayoutShape.Matrix) { w = LedLayout.KeyPitchMm - 2.8; h = LedLayout.KeyPitchMm - 3.4; }
            else { w = layout.Width / Math.Max(1, layout.Count) * 0.85; h = 8; }
            leds[i] = new(b.MidX + (spot.X - layout.Width / 2) * s * near, b.Y + b.H * v, w * s * near, h * s * DeskTilt);
        }
        return leds;
    }
}
