using System.Reflection;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

/// <summary>Effect categories and inputs, the 2-D effect set, the 2-D upgrades and the lock-key effect.</summary>
public class MoreEffectsTests
{
    static readonly Rgb[] Violet = [new(0x3A, 0x0C, 0xA3), new(0x7B, 0x2C, 0xFF), new(0xB5, 0x7B, 0xFF)];
    static readonly Rgb[] One = [new(255, 196, 0)];

    public static IEnumerable<object[]> AllEffects() => Effects.All.Select(e => new object[] { e.Id });

    static readonly string[] NewEffects =
    [
        "gradient", "zones", "breathing-gradient", "flow", "sparkle", "sweep", "rainbow-spiral", "swirl", "shockwave",
        "wipe", "starfield", "matrix", "meteors", "pond", "fireflies", "lock-keys",
    ];

    static KeyLayout BlackWidow() =>
        KeyLayoutFile.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", "layouts", "razer-blackwidow-v4.json")));

    /// <summary>Every kind of zone an effect can meet, including empty, single-LED and odd-sized ones.</summary>
    static LedPoint[][] Zones()
    {
        var g = new DeviceGeometry([
            LedLayout.FromKeys(BlackWidow()), LedLayout.Matrix(3, 5), LedLayout.Ring(7), LedLayout.Ring(1),
            LedLayout.Strip(13), LedLayout.Strip(1), LedLayout.Strip(0),
        ]);
        return LightingCanvas.Bake(g, new Placement(0.5, 0.8, 0.9, 7));
    }

    [Fact]
    public void All_the_new_effects_are_registered_and_on_the_canvas()
    {
        foreach (var id in NewEffects)
        {
            var e = Effects.Find(id);
            Assert.NotNull(e);
            Assert.Equal(EffectSpace.Canvas, e.Space);
        }
        Assert.True(Effects.All.Count >= 41);
    }

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void Every_effect_states_its_category(string id)
    {
        var e = Effects.Find(id)!;
        // Declared by the effect itself, not left to the interface default.
        var declared = e.GetType().GetProperty(nameof(ILightingEffect.Category), BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.NotNull(declared);
        Assert.True(Enum.IsDefined(e.Category));
        Assert.Equal(e.Category == EffectCategory.Sensor, e.Inputs.HasFlag(EffectInputs.Sensor));
        Assert.Equal(e.Category == EffectCategory.Keyboard, e.Inputs.HasFlag(EffectInputs.LockState));
        Assert.False(e.Inputs.HasFlag(EffectInputs.Keys)); // nothing reads key presses yet
    }

    [Fact]
    public void Categories_cover_the_gallery_groups()
    {
        var used = Effects.All.Select(e => e.Category).ToHashSet();
        foreach (var c in Enum.GetValues<EffectCategory>()) Assert.Contains(c, used);
        Assert.Equal(EffectCategory.Sensor, Effects.Find("sensor")!.Category);
        Assert.Equal(EffectInputs.Sensor, Effects.Find("sensor")!.Inputs);
        Assert.Equal(EffectInputs.LockState, Effects.Find("lock-keys")!.Inputs);
        Assert.Equal(EffectInputs.None, Effects.Find("wave")!.Inputs);
    }

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void Positional_drawing_is_deterministic_for_any_zone(string id)
    {
        var e = Effects.Find(id)!;
        foreach (var pts in Zones())
            foreach (var pal in new[] { One, Violet })
                foreach (var knob in new[] { 0.0, 0.5, 1.0 })
                    foreach (var t in new[] { 0.0, 3.7, 86_400.5, 1e7 })
                    {
                        var a = new Rgb[pts.Length];
                        var b = new Rgb[pts.Length];
                        var frame = new EffectFrame(t, pal, knob, 1, knob, knob, knob * 359, LockKeys.CapsLock | LockKeys.NumLock);
                        e.Render(frame, pts, a);
                        e.Render(frame, pts, b);
                        Assert.Equal(a, b);
                    }
    }

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void Positional_drawing_allocates_nothing(string id)
    {
        var e = Effects.Find(id)!;
        var zones = Zones();
        IReadOnlyList<Rgb> pal = Violet;
        var buffers = zones.Select(z => new Rgb[z.Length]).ToArray();
        void Frame(double t)
        {
            var frame = new EffectFrame(t, pal, 0.6, 1, 0.5, 0.7, 45, LockKeys.ScrollLock);
            for (int z = 0; z < zones.Length; z++) e.Render(frame, zones[z], buffers[z]);
        }
        Frame(0); // JIT
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 120; i++) Frame(i / 30.0);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void Brightness_zero_is_black_on_the_canvas(string id)
    {
        var e = Effects.Find(id)!;
        foreach (var pts in Zones())
        {
            var leds = new Rgb[pts.Length];
            e.Render(new EffectFrame(5.5, Violet, 0.5, 0, 0.5, 0.5, 0, LockKeys.CapsLock | LockKeys.NumLock | LockKeys.ScrollLock), pts, leds);
            Assert.All(leds, c => Assert.Equal(Rgb.Black, c));
        }
    }

    [Theory]
    [InlineData("gradient")]
    [InlineData("zones")]
    [InlineData("breathing-gradient")]
    [InlineData("flow")]
    [InlineData("sweep")]
    [InlineData("rainbow-spiral")]
    [InlineData("swirl")]
    [InlineData("pond")]
    [InlineData("sparkle")]
    public void Full_field_effects_light_every_key(string id)
    {
        var pts = LightingCanvas.Bake(new DeviceGeometry([LedLayout.Matrix(6, 22)]), new Placement(0.5, 0.82))[0];
        var leds = new Rgb[pts.Length];
        Effects.Find(id)!.Render(new EffectFrame(2.5, Violet, 0.5, 1, null, 0.5), pts, leds);
        Assert.DoesNotContain(Rgb.Black, leds);
    }

    [Fact]
    public void Gradient_runs_across_the_canvas_in_its_direction()
    {
        var pts = LightingCanvas.Bake(new DeviceGeometry([LedLayout.Matrix(3, 20)]), new Placement(0.5, 0.5))[0];
        var leds = new Rgb[pts.Length];
        Rgb[] pal = [new(0, 0, 0), new(255, 0, 0)];
        var gradient = Effects.Find("gradient")!;
        gradient.Render(new EffectFrame(0, pal, 0, 1, null), pts, leds);
        for (int c = 1; c < 20; c++) Assert.True(leds[c].R >= leds[c - 1].R); // brighter to the right
        gradient.Render(new EffectFrame(0, pal, 0, 1, null, 0.5, 180), pts, leds);
        Assert.True(leds[0].R > leds[19].R); // flipped
    }

    [Fact]
    public void Zones_give_each_palette_colour_its_own_band()
    {
        var pts = LightingCanvas.Bake(new DeviceGeometry([LedLayout.Matrix(1, 60, 16.7f)]), new Placement(0.5, 0.5))[0];
        var leds = new Rgb[pts.Length];
        Rgb[] pal = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255)];
        Effects.Find("zones")!.Render(new EffectFrame(0, pal, 0, 1, null, Intensity: 0), pts, leds);
        // The strip spans the middle of the canvas, so it shows the middle band and the edges of the outer two.
        Assert.Contains(pal[0], leds);
        Assert.Contains(pal[1], leds);
        Assert.Contains(pal[2], leds);
        Assert.All(leds, c => Assert.Contains(c, pal)); // hard edges: nothing in between
    }

    [Fact]
    public void Digital_rain_falls_down_the_columns()
    {
        const int rows = 7, cols = 23;
        var pts = LightingCanvas.Bake(new DeviceGeometry([LedLayout.Matrix(rows, cols)]), new Placement(0.5, 0.8))[0];
        var leds = new Rgb[pts.Length];
        Rgb[] pal = [new(0, 0, 0), new(255, 255, 255)];
        var matrix = Effects.Find("matrix")!;
        // The bright head of each stream sits below its trail: in every lit column the brightest LED is the lowest lit one.
        int checkedColumns = 0;
        for (int s = 0; s < 30; s++)
        {
            matrix.Render(new EffectFrame(s * 0.41, pal, 0.5, 1, null, 1), pts, leds);
            for (int c = 0; c < cols; c++)
            {
                int lowest = -1, brightest = -1;
                for (int r = 0; r < rows; r++)
                {
                    var v = leds[r * cols + c].R;
                    if (v == 0) continue;
                    lowest = r;
                    if (brightest < 0 || v >= leds[brightest * cols + c].R) brightest = r;
                }
                if (lowest < 0 || lowest == rows - 1) continue; // head below the bottom: trail only
                Assert.True(brightest >= lowest - 1, $"column {c}: head at row {brightest}, lowest lit row {lowest}");
                checkedColumns++;
            }
        }
        Assert.True(checkedColumns > 10);
    }

    [Fact]
    public void Shockwave_rings_spread_out_from_the_middle()
    {
        var pts = LightingCanvas.Bake(new DeviceGeometry([LedLayout.Matrix(1, 50, 18f)]), new Placement(0.5, 0.5))[0];
        var leds = new Rgb[pts.Length];
        Rgb[] pal = [new(255, 0, 0)];
        var e = Effects.Find("shockwave")!;
        double Spread(double t)
        {
            e.Render(new EffectFrame(t, pal, 0.5, 1, null, 0.2), pts, leds);
            int lit = leds.Count(c => c.R > 0);
            return lit;
        }
        // Just after a ring is born it is small; a little later it is wider (two lit arcs further apart).
        double hz = Effects.Hz(0.5) * 3;
        double born = Math.Ceiling(10 * hz) / hz;
        e.Render(new EffectFrame(born + 0.02, pal, 0.5, 1, null, 0.2), pts, leds);
        int inner = Array.FindIndex(leds, c => c.R > 0);
        e.Render(new EffectFrame(born + 0.25 / hz, pal, 0.5, 1, null, 0.2), pts, leds);
        int outer = Array.FindIndex(leds, c => c.R > 0);
        Assert.True(Spread(born + 0.02) > 0);
        Assert.True(outer < inner, $"ring did not grow: first lit LED {inner} → {outer}");
    }

    [Fact]
    public void Lock_keys_light_only_the_lock_keys_that_are_on()
    {
        var layout = BlackWidow();
        var pts = LightingCanvas.Bake(new DeviceGeometry([LedLayout.FromKeys(layout)]), new Placement(0.5, 0.8))[0];
        var leds = new Rgb[pts.Length];
        Rgb[] pal = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255)];
        var e = Effects.Find("lock-keys")!;
        Assert.True(e.IsStill);

        e.Render(new EffectFrame(1, pal, 0.5, 1, null), pts, leds);
        Assert.All(leds, c => Assert.Equal(Rgb.Black, c)); // nothing on

        e.Render(new EffectFrame(1, pal, 0.5, 1, null, LockState: LockKeys.CapsLock | LockKeys.ScrollLock), pts, leds);
        int lit = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            var expected = pts[i].Key switch { "caps" => pal[0], "scrlk" => pal[2], _ => Rgb.Black };
            Assert.Equal(expected, leds[i]);
            if (expected != Rgb.Black) lit++;
        }
        Assert.Equal(2, lit);

        e.Render(new EffectFrame(1, pal, 0.5, 1, null, LockState: LockKeys.NumLock), pts, leds);
        Assert.Equal(pal[1], leds[Array.FindIndex(pts, p => p.Key == "numlock")]);
        Assert.Equal(1, leds.Count(c => c != Rgb.Black));

        // A strip or fan has no lock keys.
        var strip = new Rgb[10];
        e.Render(new EffectFrame(1, pal, 0.5, 1, null, LockState: LockKeys.CapsLock), strip);
        Assert.All(strip, c => Assert.Equal(Rgb.Black, c));
    }

    [Fact]
    public void Engine_passes_the_lock_state_to_a_lock_key_layer()
    {
        var layout = BlackWidow();
        var entry = DeviceDatabase.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", "razer-blackwidow-v4.json")));
        var kb = new FakeDevice(DeviceKind.Keyboard, 161);
        using var engine = new LightingEngine();
        engine.Pause(false);
        engine.Attach(kb, 1, DeviceGeometry.For(entry, kb.Zones, layout));
        engine.SetTheme(ThemeFile.Parse("""
            { "schema": 1, "id": "locks", "name": "Locks", "palette": ["#100010"], "effect": "static",
              "layers": [ { }, { "effect": "lock-keys", "palette": ["#FFFFFF"], "blend": "max" } ] }
            """));
        var spots = LedLayout.FromKeys(layout).Leds;
        int caps = Enumerable.Range(0, spots.Count).First(i => spots[i].Key == "caps");
        engine.RenderFrame(1);
        Assert.Equal(new Rgb(0x10, 0, 0x10), kb.Sent[0][caps]);
        engine.SetLockState(LockKeys.CapsLock);
        Assert.Equal(LockKeys.CapsLock, engine.LockState);
        engine.RenderFrame(2);
        Assert.Equal(new Rgb(255, 255, 255), kb.Sent[0][caps]);
        int white = kb.Sent[0].Count(c => c == new Rgb(255, 255, 255));
        Assert.Equal(1, white);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 3; i < 60; i++) engine.RenderFrame(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [InlineData("twinkle")]
    [InlineData("rain")]
    [InlineData("lightning")]
    [InlineData("fireworks")]
    [InlineData("popcorn")]
    public void Upgraded_effects_draw_strips_as_before_and_keyboards_in_2d(string id)
    {
        var e = Effects.Find(id)!;
        var strip = LightingCanvas.Bake(new DeviceGeometry([LedLayout.Strip(30)]), new Placement(0.5, 0.1))[0];
        var grid = LightingCanvas.Bake(new DeviceGeometry([LedLayout.Matrix(6, 22)]), new Placement(0.5, 0.8))[0];
        bool differs = false;
        foreach (var t in new[] { 0.4, 2.3, 7.9, 15.1, 33.3 })
        {
            var f = new EffectFrame(t, Violet, 0.6, 1, null, 0.8);
            var a = new Rgb[30];
            var b = new Rgb[30];
            e.Render(f, a);
            e.Render(f, strip, b);
            Assert.Equal(a, b);
            var flat = new Rgb[grid.Length];
            var placed = new Rgb[grid.Length];
            e.Render(f, flat);
            e.Render(f, grid, placed);
            differs |= !flat.AsSpan().SequenceEqual(placed);
        }
        Assert.True(differs, $"{id} draws a keyboard as a 1-D strip");
    }

    [Fact]
    public void Twinkle_on_two_fans_is_not_in_lockstep()
    {
        var g = new DeviceGeometry([LedLayout.Ring(16), LedLayout.Ring(16)]);
        var zones = LightingCanvas.Bake(g, new Placement(0.1, 0.3));
        var a = new Rgb[16];
        var b = new Rgb[16];
        var twinkle = Effects.Find("twinkle")!;
        twinkle.Render(new EffectFrame(9.5, Violet, 0.5, 1, null, 0.8), zones[0], a);
        twinkle.Render(new EffectFrame(9.5, Violet, 0.5, 1, null, 0.8), zones[1], b);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Still_effects_are_still_themes()
    {
        foreach (var id in new[] { "gradient", "zones", "lock-keys", "static", "sensor" })
            Assert.True(Effects.Find(id)!.IsStill, id);
        var t = ThemeFile.Parse("""{ "schema": 1, "id": "gg", "name": "G", "palette": ["#3A0CA3", "#B57BFF"], "effect": "gradient" }""");
        Assert.True(t.IsStill);
        Assert.DoesNotContain(Effects.Find("gradient")!.Params, p => p.Kind == EffectParamKind.Speed);
        Assert.Contains(Effects.Find("gradient")!.Params, p => p.Kind == EffectParamKind.Direction);
        Assert.DoesNotContain(Effects.Find("swirl")!.Params, p => p.Kind == EffectParamKind.Direction);
    }
}
