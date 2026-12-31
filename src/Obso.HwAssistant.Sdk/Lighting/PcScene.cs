using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>The part of the PC picture a lighting zone is drawn on.</summary>
public enum SceneSlot : byte { Keyboard, Mouse, Headset, Gpu, Cooler, Board, Memory, Fan, FanEdge, CaseStrip, DeskStrip, Shelf, Mousepad, Monitor, Speaker }

/// <summary>A rectangle in scene units (see <see cref="PcScene"/>).</summary>
public readonly record struct SceneRect(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public double MidX => X + W / 2;
    public double MidY => Y + H / 2;
}

/// <summary>One LED in the picture: centre and lit size in scene units. Zero width = no LED there.</summary>
/// <param name="X">Centre.</param>
/// <param name="Y">Centre.</param>
/// <param name="W">Lit width.</param>
/// <param name="H">Lit height.</param>
/// <param name="Hidden">Under or behind the device: only its light is seen, nothing is drawn while it's off.</param>
public readonly record struct SceneLed(double X, double Y, double W, double H, bool Hidden = false);

/// <summary>What the user says is plugged into a zone that can't tell by itself, such as an ARGB header.</summary>
public enum ConnectedKind : byte { Cooler, Fans, Strip, Nothing }

/// <summary>A <see cref="ConnectedKind"/>, and how many fans when it is fans. Stored in the settings as "cooler", "fans:3", "strip" or "nothing".</summary>
public readonly record struct ConnectedPart(ConnectedKind Kind, int Fans = 1)
{
    /// <summary>Most fans one zone can be split into.</summary>
    public const int MaxFans = 12;

    public override string ToString() => Kind == ConnectedKind.Fans ? $"fans:{Fans}" : Kind.ToString().ToLowerInvariant();

    /// <summary>Reads the stored form; null for anything else, so a hand-edited setting falls back to the default.</summary>
    public static ConnectedPart? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "cooler" => new(ConnectedKind.Cooler),
        "strip" => new(ConnectedKind.Strip),
        "nothing" => new(ConnectedKind.Nothing),
        { } t when t.StartsWith("fans:", StringComparison.Ordinal)
            && int.TryParse(t.AsSpan(5), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n)
            && n is >= 1 and <= MaxFans => new(ConnectedKind.Fans, n),
        _ => null,
    };
}

/// <summary>One device to put in the picture.</summary>
/// <param name="Kind">What it is; decides where it goes.</param>
/// <param name="Geometry">Its zones' LED layouts.</param>
/// <param name="Keys">Key geometry, to draw real key sizes.</param>
/// <param name="ZoneNames">The zones' names, used to tell a board's headers from its own LEDs and a hub's fans from its pump or strips.</param>
/// <param name="Connected">What the user says is plugged into each zone; null (or a null entry) = work it out.</param>
public sealed record SceneDevice(DeviceKind Kind, DeviceGeometry Geometry, KeyLayout? Keys = null, IReadOnlyList<string>? ZoneNames = null,
    IReadOnlyList<ConnectedPart?>? Connected = null);

/// <summary>Where one zone of one device is drawn, or one fan of a zone that lights several.</summary>
/// <param name="Device">Index of the device.</param>
/// <param name="Zone">Index of its zone.</param>
/// <param name="Slot">The part of the picture it is drawn on.</param>
/// <param name="Bounds">The lit area.</param>
/// <param name="Leds">Spots for the zone's LEDs from <paramref name="First"/> on, in LED order.</param>
/// <param name="Body">The part it belongs to, e.g. the whole graphics card.</param>
/// <param name="First">First LED of the zone drawn here.</param>
/// <param name="Echo">Repeats the whole zone's colour: a further fan on a zone with fewer LEDs than fans.</param>
public sealed record SceneZone(int Device, int Zone, SceneSlot Slot, SceneRect Bounds, SceneLed[] Leds, SceneRect Body, int First = 0, bool Echo = false);

/// <summary>A finished arrangement. The case and the picture are wider when there are more parts to show.</summary>
/// <param name="Width">Width of the picture; its height is always <see cref="PcScene.Height"/>.</param>
/// <param name="Case">The PC case.</param>
/// <param name="Zones">In device, zone and LED order. A zone the user marked as having nothing connected is left out.</param>
public sealed record SceneLayout(double Width, SceneRect Case, IReadOnlyList<SceneZone> Zones);

/// <summary>
/// The picture of a PC on a desk used by the lighting page: a case seen through its glass side with the
/// cooler, memory, graphics cards and fans where they normally sit, the keyboard, mouse and headset in
/// front, and a monitor, speakers or anything else beside it. It adapts to whatever is there: any number
/// of any kind of device gets a place of its own. Only a picture: what effects see is still
/// <see cref="LightingCanvas"/>, so nothing on the hardware changes. Where a part really is can't be
/// detected, so unless the user says otherwise (<see cref="ConnectedPart"/>) a board's first addressable
/// header is taken to be the CPU cooler and further ones light strips. One unit is about a millimetre. Pure functions.
/// </summary>
public static class PcScene
{
    /// <summary>Width of the picture unless there is more to show than fits (<see cref="SceneLayout.Width"/>).</summary>
    public const double MinWidth = 1000;
    public const double Height = 690;
    /// <summary>How far down a surface lying on the desk is squashed by the viewing angle.</summary>
    public const double DeskTilt = 0.62;
    /// <summary>Width of a desk item's far edge relative to its near edge.</summary>
    public const double FarEdge = 0.94;
    /// <summary>Fans in one column facing the glass. A second column widens the case; the rest are seen edge-on at the top and bottom.</summary>
    public const int FansPerColumn = 3;
    public const int FacingFans = 2 * FansPerColumn;

    const double ColumnStep = 122;
    /// <summary>Where things beside the case stand on the desk.</summary>
    const double Standing = 484;

    public static SceneRect Board { get; } = new(270, 38, 300, 348);
    public static SceneRect Cooler { get; } = new(334, 86, 128, 128);
    public static SceneRect Memory { get; } = new(490, 72, 58, 160);
    /// <summary>The graphics card when there is one; more share the space below it.</summary>
    public static SceneRect Gpu { get; } = new(270, 268, 316, 74);
    public static SceneRect IoCover { get; } = new(272, 44, 46, 176);
    /// <summary>The first column of fans facing the glass.</summary>
    public static SceneRect FanColumn { get; } = new(606, 34, 120, 356);

    /// <summary>A piece of the picture before it has a place: a zone, or one fan of it.</summary>
    readonly record struct Piece(int Device, int Zone, SceneSlot Slot, LedLayout Layout, int First, int Count, bool Echo);

    /// <summary>Places every zone of every device.</summary>
    public static SceneLayout Arrange(IReadOnlyList<SceneDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var pieces = Pieces(devices);
        int fans = pieces.Count(p => p.Slot == SceneSlot.Fan);
        var pc = new SceneRect(250, 8, fans > FansPerColumn ? 500 + ColumnStep : 500, 466);
        var (bodies, width) = OnDesk(devices, pieces, pc);

        var total = pieces.GroupBy(p => p.Slot).ToDictionary(g => g.Key, g => g.Count());
        var used = new Dictionary<SceneSlot, int>();
        var cards = pieces.Where(p => p.Slot == SceneSlot.Gpu).Select(p => p.Device).Distinct().ToList();
        var zones = new List<SceneZone>(pieces.Count);
        foreach (var p in pieces)
        {
            int index = used.GetValueOrDefault(p.Slot), count = total[p.Slot];
            used[p.Slot] = index + 1;
            if (bodies.TryGetValue(p.Device, out var body)) zones.Add(DeskZone(devices[p.Device], p, body));
            else zones.Add(CaseZone(p, index, count, devices[p.Device], cards, pc));
        }
        return new(width, pc, zones);
    }

    // ── What each zone is ──

    /// <summary>
    /// True for a zone that lights whatever is plugged into it, which the device can't tell: the user can
    /// say what it is. False for LEDs that are part of the device and for fans that identify themselves.
    /// </summary>
    public static bool CanChoose(DeviceKind kind, string zoneName) => kind switch
    {
        DeviceKind.Motherboard => IsHeader(zoneName),
        DeviceKind.FanHub => Has(zoneName, "adapter") || !(Has(zoneName, "fan") || IsStrip(zoneName) || IsPump(zoneName)),
        _ => false,
    };

    static bool Has(string name, string word) => name.Contains(word, StringComparison.OrdinalIgnoreCase);
    static bool IsAddressable(string name) => Has(name, "ARGB") || Has(name, "addressable");
    static bool IsHeader(string name) => !Has(name, "board") && (Has(name, "header") || IsAddressable(name));
    static bool IsStrip(string name) => Has(name, "strip") || Has(name, "adapter");
    static bool IsPump(string name) => Has(name, "pump") || Has(name, "AIO") || Has(name, "cooler") || Has(name, "block");

    static List<Piece> Pieces(IReadOnlyList<SceneDevice> devices)
    {
        string NameOf(int d, int z) => devices[d].ZoneNames is { } names && z < names.Count ? names[z] ?? "" : "";
        ConnectedPart? ChoiceOf(int d, int z) =>
            devices[d].Connected is { } c && z < c.Count && CanChoose(devices[d].Kind, NameOf(d, z)) ? c[z] : null;

        // A header is only guessed to be the cooler while nothing else is known to be it
        bool coolerTaken = false;
        for (int d = 0; d < devices.Count; d++)
            for (int z = 0; z < devices[d].Geometry.Zones.Count; z++)
                coolerTaken |= ChoiceOf(d, z) is { Kind: ConnectedKind.Cooler }
                    || devices[d].Kind == DeviceKind.Cooler && !Has(NameOf(d, z), "fan")
                    || devices[d].Kind == DeviceKind.FanHub && IsPump(NameOf(d, z)) && ChoiceOf(d, z) is null;

        var pieces = new List<Piece>();
        for (int d = 0; d < devices.Count; d++)
            for (int z = 0; z < devices[d].Geometry.Zones.Count; z++)
            {
                var layout = devices[d].Geometry.Zones[z];
                int n = layout.Count;
                if (ChoiceOf(d, z) is { } choice)
                {
                    if (choice.Kind == ConnectedKind.Nothing) continue;
                    if (choice.Kind == ConnectedKind.Fans)
                    {
                        int fans = Math.Clamp(choice.Fans, 1, ConnectedPart.MaxFans);
                        for (int f = 0; f < fans; f++)
                        {
                            // Fans on one header are chained: each has the next equal share of its LEDs
                            bool echo = n < fans && f > 0;
                            int first = n < fans ? 0 : f * n / fans, end = n < fans ? n : (f + 1) * n / fans;
                            pieces.Add(new(d, z, SceneSlot.Fan, layout, first, end - first, echo));
                        }
                        continue;
                    }
                    pieces.Add(new(d, z, choice.Kind == ConnectedKind.Cooler ? SceneSlot.Cooler : SceneSlot.CaseStrip, layout, 0, n, false));
                    continue;
                }
                pieces.Add(new(d, z, SlotOf(devices[d].Kind, NameOf(d, z), ref coolerTaken), layout, 0, n, false));
            }
        return pieces;
    }

    static SceneSlot SlotOf(DeviceKind kind, string name, ref bool coolerTaken)
    {
        switch (kind)
        {
            case DeviceKind.Keyboard: return SceneSlot.Keyboard;
            case DeviceKind.Mouse: return SceneSlot.Mouse;
            case DeviceKind.Mousepad: return SceneSlot.Mousepad;
            case DeviceKind.Headset: return SceneSlot.Headset;
            case DeviceKind.Monitor: return SceneSlot.Monitor;
            case DeviceKind.Speaker: return SceneSlot.Speaker;
            case DeviceKind.Gpu: return SceneSlot.Gpu;
            case DeviceKind.Memory: return SceneSlot.Memory;
            case DeviceKind.LedStrip: return SceneSlot.DeskStrip;
            case DeviceKind.Cooler: return Has(name, "fan") ? SceneSlot.Fan : SceneSlot.Cooler;
            case DeviceKind.FanHub: return IsStrip(name) ? SceneSlot.CaseStrip : IsPump(name) ? SceneSlot.Cooler : SceneSlot.Fan;
            case DeviceKind.Motherboard:
                if (!IsHeader(name)) return SceneSlot.Board;
                if (coolerTaken || !IsAddressable(name)) return SceneSlot.CaseStrip;
                coolerTaken = true;
                return SceneSlot.Cooler;
            default: return SceneSlot.Shelf;
        }
    }

    // ── On the desk: one body per device, whatever its zones ──

    static (Dictionary<int, SceneRect> Bodies, double Width) OnDesk(IReadOnlyList<SceneDevice> devices, List<Piece> pieces, SceneRect pc)
    {
        List<int> Of(SceneSlot slot) => [.. pieces.Where(p => p.Slot == slot).Select(p => p.Device).Distinct()];
        var bodies = new Dictionary<int, SceneRect>();

        // Beside the case, left to right; the picture grows to fit them
        const double gap = 30;
        double x = pc.Right + 40;
        foreach (var (slot, w, h) in new[] { (SceneSlot.Monitor, 236.0, 152.0), (SceneSlot.Speaker, 104.0, 92.0), (SceneSlot.Shelf, 84.0, 56.0) })
            foreach (int d in Of(slot))
            {
                bodies[d] = new(x, Standing - h, w, h);
                x += w + gap;
            }
        double width = Math.Max(MinWidth, Math.Max(x, pc.Right + 128));

        // In front: keyboards, then mice (on their mousepads), then headsets
        var row = new List<(double W, double H, Action<SceneRect> Put)>();
        foreach (int d in Of(SceneSlot.Keyboard))
        {
            var keys = MainZone(devices[d]);
            double s = Math.Min(590 / Math.Max(1.0, keys.Width), 112 / (Math.Max(1.0, keys.Height) * DeskTilt));
            row.Add((keys.Width * s, keys.Height * s * DeskTilt, r => bodies[d] = r));
        }
        var mice = new Queue<int>(Of(SceneSlot.Mouse));
        foreach (int d in Of(SceneSlot.Mousepad))
        {
            int? mouse = mice.TryDequeue(out int m) ? m : null;
            row.Add((156, 112, r =>
            {
                bodies[d] = r;
                double k = r.W / 156;
                if (mouse is { } id) bodies[id] = new(r.MidX - 33 * k, r.MidY - 42 * k, 66 * k, 84 * k);
            }));
        }
        foreach (int d in mice) row.Add((66, 84, r => bodies[d] = r));
        foreach (int d in Of(SceneSlot.Headset)) row.Add((90, 100, r => bodies[d] = r));
        if (row.Count > 0)
        {
            const double space = 50;
            double natural = row.Sum(i => i.W) + space * (row.Count - 1), k = Math.Min(1, (width - 60) / natural);
            double at = (width - natural * k) / 2;
            foreach (var (w, h, put) in row)
            {
                put(new(at, 592 - h * k / 2, w * k, h * k));
                at += (w + space) * k;
            }
        }
        return (bodies, width);
    }

    /// <summary>A keyboard's keys: its zone with the most LEDs.</summary>
    static LedLayout MainZone(SceneDevice device) => device.Geometry.Zones.MaxBy(z => z.Count)!;

    static SceneZone DeskZone(SceneDevice device, Piece p, SceneRect body)
    {
        var all = device.Geometry.Zones;
        var layout = p.Layout;
        SceneZone Whole(SceneRect bounds, SceneLed[] leds) => new(p.Device, p.Zone, p.Slot, bounds, leds, body);
        if (p.Slot == SceneSlot.Keyboard)
        {
            var main = MainZone(device);
            if (ReferenceEquals(main, layout)) return Whole(body, KeyLeds(layout, device.Keys, body, body.W / Math.Max(1.0, layout.Width)));
            // Light bars, wrist rest, underglow: along the front edge
            int bar = 0;
            for (int z = 0; z < p.Zone; z++) if (!ReferenceEquals(all[z], main)) bar++;
            var edge = Column(new SceneRect(body.X + 8, body.Bottom + 5, body.W - 16, 5), bar, all.Count - 1, 6);
            return Whole(edge, Line(p.Count, edge, vertical: false));
        }
        if (p.Slot == SceneSlot.Shelf)
        {
            var b = Row(new SceneRect(body.X + body.W * 0.1, body.Y + 7, body.W * 0.8, body.H - 14), p.Zone, all.Count, 4);
            if (layout.Shape is LayoutShape.Matrix or LayoutShape.Keys)
                return Whole(b, KeyLeds(layout, device.Keys, b, Math.Min(b.W / Math.Max(1.0, layout.Width), b.H / (Math.Max(1.0, layout.Height) * DeskTilt))));
            double d = Math.Min(b.W, b.H);
            return Whole(b, layout.Shape == LayoutShape.Ring ? RingLeds(p.Count, new(b.MidX - d / 2, b.MidY - d / 2, d, d)) : Line(p.Count, b, vertical: false));
        }
        // The rest are one run of LEDs, however the device splits it into zones
        int before = 0, total = 0;
        for (int z = 0; z < all.Count; z++) { if (z < p.Zone) before += all[z].Count; total += all[z].Count; }
        var leds = p.Slot switch
        {
            SceneSlot.Mouse => MouseLeds(total, body),
            SceneSlot.Headset => HeadsetLeds(total, body),
            SceneSlot.Speaker => SpeakerLeds(total, body),
            SceneSlot.Monitor => EdgeLeds(total, new(body.X - 2, body.Y - 2, body.W + 4, body.H * 0.86 + 4), hidden: true),
            _ => EdgeLeds(total, body, hidden: false),
        };
        return Whole(body, leds[before..(before + p.Count)]);
    }

    // ── In the case ──

    static SceneZone CaseZone(Piece p, int index, int count, SceneDevice device, List<int> cards, SceneRect pc)
    {
        int n = p.Count;
        SceneZone At(SceneRect b, SceneLed[] leds, SceneRect? body = null) => new(p.Device, p.Zone, p.Slot, b, leds, body ?? b, p.First, p.Echo);
        switch (p.Slot)
        {
            case SceneSlot.Gpu:
            {
                // Lit bar on the card's edge, facing the glass; the card's zones share it end to end
                var card = cards.Count == 1 ? Gpu : Row(new SceneRect(Gpu.X, Gpu.Y, Gpu.W, 106), cards.IndexOf(p.Device), cards.Count, 6);
                double k = card.H / Gpu.H;
                var b = Column(new SceneRect(card.X + 96, card.Y + 15 * k, card.W - 118, Math.Min(9, 14 * k)), p.Zone, device.Geometry.Zones.Count, 6);
                return At(b, Line(n, b, vertical: false), card);
            }
            case SceneSlot.Cooler:
            {
                // Several (say a pump's ring and its logo) sit inside each other
                double d = Cooler.W * (1 - 0.72 * index / count);
                var b = new SceneRect(Cooler.MidX - d / 2, Cooler.MidY - d / 2, d, d);
                return At(b, RingLeds(n, b), Cooler);
            }
            case SceneSlot.Board:
            {
                var b = Row(new SceneRect(IoCover.X + 12, IoCover.Y + 22, 22, IoCover.H - 44), index, count, 6);
                return At(b, Line(n, b, vertical: true), IoCover);
            }
            case SceneSlot.Memory:
            {
                var b = Column(Memory, index, count, 5);
                return At(b, Line(n, b, vertical: true));
            }
            case SceneSlot.Fan when index < FacingFans:
            {
                int facing = Math.Min(count, FacingFans), column = index / FansPerColumn;
                int here = Math.Min(FansPerColumn, facing - column * FansPerColumn);
                double size = facing >= FansPerColumn ? (FanColumn.H - 4) / FansPerColumn : FanColumn.W;
                double gap = here == FansPerColumn ? 1 : (FanColumn.H - here * size) / (here + 1);
                var b = new SceneRect(FanColumn.MidX - size / 2 + column * ColumnStep, FanColumn.Y + gap + index % FansPerColumn * (size + gap), size, size);
                return At(b, RingLeds(n, b));
            }
            case SceneSlot.Fan:
            {
                // Edge-on: half along the top, half along the bottom, as narrow as it takes
                int edge = index - FacingFans, all = count - FacingFans, top = (all + 1) / 2;
                var b = edge < top
                    ? Column(new SceneRect(276, 18, 324, 13), edge, Math.Max(3, top), 6)
                    : Column(new SceneRect(276, 377, 324, 13), edge - top, Math.Max(3, all - top), 6);
                var leds = new SceneLed[n];
                double pitch = Math.Clamp(b.W / Math.Max(1, n), 2.5, 9);
                for (int i = 0; i < n; i++)
                {
                    double a = 2 * Math.PI * i / n;
                    leds[i] = new(b.MidX + Math.Sin(a) * b.W * 0.45, b.MidY - Math.Cos(a) * b.H * 0.22, pitch, 4);
                }
                return At(b, leds) with { Slot = SceneSlot.FanEdge };
            }
            case SceneSlot.CaseStrip:
            {
                // Bottom, top, then beside the fans; more than three share those end to end
                int at = index % 3, place = index / 3, sharing = (count - at + 2) / 3;
                var b = at switch
                {
                    0 => Column(new SceneRect(pc.X + 14, 392, pc.W - 28, 5), place, sharing, 8),
                    1 => Column(new SceneRect(pc.X + 14, 14, pc.W - 28, 4), place, sharing, 8),
                    _ => Row(new SceneRect(592, 40, 5, 330), place, sharing, 8),
                };
                return At(b, Line(n, b, vertical: at == 2));
            }
            default: // DeskStrip
            {
                // On the desk between the case and the keyboard, clear of the names
                int at = index % 3, place = index / 3, sharing = (count - at + 2) / 3;
                var b = Column(new SceneRect(40, 519 - at * 8, pc.Right - 40, 5), place, sharing, 10);
                return At(b, Line(n, b, vertical: false));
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

    /// <summary>Part <paramref name="index"/> of <paramref name="count"/> one above the other in an area.</summary>
    static SceneRect Row(SceneRect area, int index, int count, double gap)
    {
        if (count <= 1) return area;
        double g = Math.Min(gap, area.H / (count * 3)), h = (area.H - g * (count - 1)) / count;
        return new(area.X, area.Y + index * (h + g), area.W, h);
    }

    /// <summary>Alternating between the left and right ear cup, bottom to top.</summary>
    static SceneLed[] HeadsetLeds(int n, SceneRect b)
    {
        var leds = new SceneLed[n];
        for (int i = 0; i < n; i++)
        {
            int perCup = (n + 1) / 2, k = i / 2;
            double t = perCup > 1 ? (double)k / (perCup - 1) - 0.5 : 0;
            leds[i] = new(i % 2 == 0 ? b.X + b.W * 0.12 : b.Right - b.W * 0.12, b.Y + b.H * (0.72 + t * 0.3), 7, 7);
        }
        return leds;
    }

    /// <summary>Width of each speaker of a pair relative to the pair.</summary>
    public const double SpeakerWidth = 0.44;

    /// <summary>The first half around the left speaker's cone, the rest around the right one's.</summary>
    static SceneLed[] SpeakerLeds(int n, SceneRect b)
    {
        double w = b.W * SpeakerWidth, d = w * 0.8, y = b.Bottom - d - w * 0.12;
        int left = (n + 1) / 2;
        return [.. RingLeds(left, new(b.X + (w - d) / 2, y, d, d)), .. RingLeds(n - left, new(b.Right - w + (w - d) / 2, y, d, d))];
    }

    /// <summary>Around a rectangle: up the left side, across the top, down the right, back along the bottom.</summary>
    static SceneLed[] EdgeLeds(int n, SceneRect b, bool hidden)
    {
        var leds = new SceneLed[n];
        double around = 2 * (b.W + b.H), pitch = around / Math.Max(1, n), lit = Math.Clamp(pitch * 0.86, 2, 26);
        for (int i = 0; i < n; i++)
        {
            double d = (i + 0.5) * pitch;
            if (d < b.H) leds[i] = new(b.X, b.Bottom - d, 4, lit, hidden);
            else if ((d -= b.H) < b.W) leds[i] = new(b.X + d, b.Y, lit, 4, hidden);
            else if ((d -= b.W) < b.H) leds[i] = new(b.Right, b.Y + d, 4, lit, hidden);
            else leds[i] = new(b.Right - (d - b.H), b.Bottom, lit, 4, hidden);
        }
        return leds;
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
            leds[i] = new(b.MidX + Math.Cos(a) * (b.W / 2 + 3), b.Y + b.H * 0.5 + Math.Sin(a) * (b.H / 2 + 2), 9, 7, Hidden: true);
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
