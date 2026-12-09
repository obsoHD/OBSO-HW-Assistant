using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// Renders themes onto virtual devices for on-screen previews, with the real engine's code (canvas
/// positions, layers, masks, parts), so a preview looks exactly like the hardware would. Nothing is
/// ever sent to a device: the twins only keep the colours. No thread: the UI calls
/// <see cref="Render"/> itself (e.g. at 30 fps while a preview is on screen), and a frame allocates
/// nothing. Use from one thread.
/// </summary>
public sealed class StagePreview : IDisposable
{
    /// <summary>A device that only remembers what it was given.</summary>
    sealed class Twin(string name, DeviceKind kind, IReadOnlyList<LightingZone> zones) : ILightingDevice
    {
        public string Name => name;
        public DeviceKind Kind => kind;
        public IReadOnlyList<LightingZone> Zones { get; } = zones;
        public readonly Rgb[][] Colors = [.. zones.Select(z => new Rgb[Math.Max(0, z.LedCount)])];
        public void SetZone(int zone, ReadOnlySpan<Rgb> leds) => leds[..Math.Min(leds.Length, Colors[zone].Length)].CopyTo(Colors[zone]);
        public void Flush() { }
        public void Dispose() { }
    }

    readonly LightingEngine _engine = new() { Manual = true };
    readonly List<Twin> _twins = [];

    /// <summary>Number of devices added.</summary>
    public int Count => _twins.Count;

    /// <summary>
    /// Adds a virtual device with these zones and layouts (null = the default for its kind), placed
    /// like the engine would place it after the ones added before, or at <paramref name="placement"/>.
    /// Returns its index.
    /// </summary>
    public int Add(string name, DeviceKind kind, IReadOnlyList<LightingZone> zones, DeviceGeometry? geometry, Placement? placement = null)
    {
        ArgumentNullException.ThrowIfNull(zones);
        var twin = new Twin(name, kind, [.. zones]);
        _engine.Attach(twin, 1, geometry);
        if (placement is { } p) _engine.SetPlacement(twin, p);
        _twins.Add(twin);
        return _twins.Count - 1;
    }

    /// <summary>The device's zones as effects see them (canvas positions). Copies: call when the layout changes, not per frame.</summary>
    public LedPoint[][] Points(int device)
    {
        var twin = _twins[device];
        var result = new LedPoint[twin.Zones.Count][];
        for (int z = 0; z < result.Length; z++) result[z] = _engine.PointsOf(twin, z) ?? [];
        return result;
    }

    /// <summary>Where the device sits on the canvas.</summary>
    public Placement PlacementOf(int device) => _engine.PlacementOf(_twins[device]) ?? default;

    /// <summary>The colours of one zone from the last <see cref="Render"/>.</summary>
    public ReadOnlySpan<Rgb> Colors(int device, int zone) => _twins[device].Colors[zone];

    /// <summary>The theme to preview (null = dark). Rebuilds masks: call when it changes, not per frame.</summary>
    public void SetTheme(LightingTheme? theme) => _engine.SetTheme(theme);

    /// <summary>The sensor reading the theme sees, 0..1, or null.</summary>
    public void SetSensor(double? normalised) => _engine.SetSensor(normalised);

    /// <summary>Overall brightness 0..1 on top of the theme's (default 1).</summary>
    public double Brightness { get => _engine.MasterBrightness; set => _engine.MasterBrightness = value; }

    /// <summary>Draws one frame at <paramref name="time"/> seconds. Deterministic and allocation-free.</summary>
    public void Render(double time) => _engine.RenderFrame(time);

    public void Dispose() => _engine.Dispose();
}

/// <summary>Ready-made layouts for previews.</summary>
public static class PreviewRigs
{
    /// <summary>
    /// A compact 60 % keyboard (5 rows, 61 keys, real key widths), for gallery thumbnails. The matrix
    /// is 5 × 15; cells without a key are not present.
    /// </summary>
    public static KeyLayout CompactKeyboard()
    {
        // Each row: key widths in key units, left to right. Row width 15u.
        double[][] rows =
        [
            [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2],
            [1.5, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1.5],
            [1.75, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2.25],
            [2.25, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2.75],
            [1.25, 1.25, 1.25, 6.25, 1.25, 1.25, 1.25, 1.25],
        ];
        string[][] names =
        [
            ["esc", "1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "minus", "equals", "backspace"],
            ["tab", "q", "w", "e", "r", "t", "y", "u", "i", "o", "p", "lbracket", "rbracket", "backslash"],
            ["caps", "a", "s", "d", "f", "g", "h", "j", "k", "l", "semicolon", "quote", "enter"],
            ["lshift", "z", "x", "c", "v", "b", "n", "m", "comma", "period", "slash", "rshift"],
            ["lctrl", "lwin", "lalt", "space", "ralt", "fn", "menu", "rctrl"],
        ];
        var layout = new KeyLayout { Id = "compact-60", Name = "Compact keyboard", Matrix = new MatrixSize { Rows = 5, Cols = 15 } };
        for (int r = 0; r < rows.Length; r++)
        {
            double x = 0;
            for (int c = 0; c < rows[r].Length; c++)
            {
                layout.Keys.Add(new KeySpec { Key = names[r][c], Row = r, Col = c, X = x, Y = r, W = rows[r][c], H = 1 });
                x += rows[r][c];
            }
        }
        return layout;
    }

    /// <summary>
    /// A thumbnail rig: the compact keyboard with a 12-LED fan ring beside it, at real size, placed
    /// side by side in the middle of the canvas. Returns the preview and each device's index.
    /// </summary>
    public static (StagePreview Preview, KeyLayout Keys, int Keyboard, int Fan) Thumbnail()
    {
        var keys = CompactKeyboard();
        var preview = new StagePreview();
        var kbLayout = LedLayout.FromKeys(keys);
        int kb = preview.Add("Keyboard", DeviceKind.Keyboard, [new LightingZone("keys", kbLayout.Count)], new DeviceGeometry([kbLayout]), new Placement(0.42, 0.6));
        double right = 0.42 + kbLayout.Width / 2000 + 0.02 + LedLayout.FanDiameterMm / 2000;
        int fan = preview.Add("Fan", DeviceKind.FanHub, [new LightingZone("fan", 12)], null, new Placement(right, 0.6));
        return (preview, keys, kb, fan);
    }
}
