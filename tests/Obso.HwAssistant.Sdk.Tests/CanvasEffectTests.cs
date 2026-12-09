using System.Security.Cryptography;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

/// <summary>Effects drawn at real LED positions, and proof that strip effects did not change.</summary>
public class CanvasEffectTests
{
    static readonly Rgb[] Palette3 = [new(255, 32, 0), new(0, 192, 255), new(64, 255, 64)];
    static readonly double[] Times = [0.0, 0.5, 3.25, 17.9];

    // SHA-256 of the frames these effects produced before the canvas existed, recorded from the
    // previous engine: a strip device must still get exactly these bytes.
    public static TheoryData<string, string> StripGolden() => new()
    {
        { "static", "0FBAC291C8F8BA401D8372F00FA06C7E60A08832389D8B2AD95B4693AD447F59" },
        { "breathing", "388B993E6E6A6BBF9A471AA05A03396D851A7640534FCB84B454614F64DBB40B" },
        { "twinkle", "5C023080E159EE5A7E90909BB6CFE8CB6CE722C328349AC367495D934E2EB957" },
        { "lightning", "3C06A413F5A3DEDFAFCCD4808DA7CED9D3E54DAFC36C9E4C189EB9BA18692093" },
        { "disco", "76B70D0F9AAD09254B9CABE5DCE9D860EB615CFFB1732DD559E1B5624CAFCF8E" },
        { "candle", "EEE15E608A9D888FB6A6680E44B8764161EB051D02574FD97E83F0096CEDD853" },
        { "rain", "1A4F3AF8DCCBFAF3EEB4C5356328F0C0EA70D57AA47FFE1635C2CFCE57CD267F" },
        { "lava", "CC27D1EADA72F47F4089901DD855625711E70C53FBDD3F112483BB6E124B26E1" },
    };

    // The 1-D drawing of the effects that gained a canvas version (still used by the strip previews).
    public static TheoryData<string, string> OneDimensionalGolden() => new()
    {
        { "wave", "D4E0BFE5106A153E23BF0AF4A9439D8A649BD2DB9B976209FE1886A8D1EE9107" },
        { "rainbow", "9775F2C51B2998867BDAA96788CB6F79AA714867CC297AB7B88C30229EB9DF8F" },
        { "ripple", "98622CF24981C5B4A313AFB1C13A9B9D5FBEB9905733EA3EF3A319BC9D65754A" },
        { "plasma", "109640AC40AC90E6D91F23DF2B76358EF735D54766EFA02B4045E4F85EEC7702" },
        { "aurora", "6CA8C6DE933434C6195141ABE014AAACA7CB106054168D80E9E2BBA55CE2734E" },
        { "fire", "2AE62100F0F3513A25552AC8E2CCA6D5AE080B1B2DE7E2F8EF770FD19429B0B0" },
        { "comet", "C75CF6031047E53204A30AFF66518C4D8DF95D4D7CB64CC2F89BDDA8A9652763" },
        { "scanner", "4745FCEC0439716F94278760C365EFD4E287E44BC9C5BC1A64F1765843AF5D5F" },
        { "twinkle", "86C6FE5669DEAF03E09AD3C1668681AFCC1AC1BCAC7172BA8949C7C6F90A24EC" },
        { "rain", "2F805DD5DC2B198092AD14CEA158F2EDE0C3053007A9B55800CCD163A210E3DA" },
        { "lightning", "5EC96B1E23579CDFA2B498BE7521CBF32A993E56F66C077197447F8C9E8B56E2" },
        { "fireworks", "6451A516183C7F694EBB9BF714F01505C57104B535A1BF941736EA7E732A1888" },
        { "popcorn", "C09558CCDBD025B1A5A44C8859DD3E4666DF402CD5A249373C9F4E0CCB15F18E" },
    };

    static string Hash(List<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes.ToArray()));

    static void Append(List<byte> all, IEnumerable<Rgb> leds)
    {
        foreach (var c in leds) { all.Add(c.R); all.Add(c.G); all.Add(c.B); }
    }

    [Theory]
    [MemberData(nameof(StripGolden))]
    public void Strip_effects_on_strip_devices_are_byte_for_byte_unchanged(string id, string golden)
    {
        // Twinkle, rain and lightning became canvas effects, but draw strip zones with their 1-D code.
        using var engine = new LightingEngine();
        engine.Pause(false);
        var strip = new FakeDevice(DeviceKind.LedStrip, 30, 7);
        engine.Attach(strip, 0.8);
        engine.SetTheme(ThemeFile.Parse($$"""{ "schema": 1, "id": "g-{{id}}", "name": "G", "palette": ["#FF2000", "#00C0FF", "#40FF40"], "effect": "{{id}}", "speed": 0.6, "brightness": 0.9, "intensity": 0.7 }"""));
        var all = new List<byte>();
        foreach (var t in Times)
        {
            engine.RenderFrame(t);
            foreach (var z in strip.Sent) Append(all, z);
        }
        Assert.Equal(golden, Hash(all));
    }

    [Theory]
    [MemberData(nameof(OneDimensionalGolden))]
    public void Upgraded_effects_still_draw_the_same_strip(string id, string golden)
    {
        var e = Effects.Find(id)!;
        var all = new List<byte>();
        var leds = new Rgb[45];
        foreach (var t in Times)
        {
            e.Render(new EffectFrame(t, Palette3, 0.6, 0.9, null, 0.7), leds);
            Append(all, leds);
        }
        Assert.Equal(golden, Hash(all));
        Assert.Equal(EffectSpace.Canvas, e.Space);
    }

    static LedPoint[] Grid(int rows, int cols, out DeviceGeometry g)
    {
        g = new DeviceGeometry([LedLayout.Matrix(rows, cols)]);
        return LightingCanvas.Bake(g, new Placement(0.5, 0.8))[0];
    }

    static int Brightest(ReadOnlySpan<Rgb> row)
    {
        int best = 0;
        for (int i = 1; i < row.Length; i++) if (row[i].R > row[best].R) best = i;
        return best;
    }

    [Fact]
    public void Canvas_wave_moves_across_keyboard_columns_not_row_by_row()
    {
        const int rows = 7, cols = 23;
        var points = Grid(rows, cols, out _);
        var wave = Effects.Find("wave")!;
        Rgb[] palette = [new(0, 0, 0), new(255, 0, 0)]; // brightest red at the middle of each loop
        var leds = new Rgb[rows * cols];
        int? lastPeak = null;
        bool moved = false;
        for (int step = 0; step < 6; step++)
        {
            wave.Render(new EffectFrame(step * 0.1, palette, 1, 1, null), points, leds);
            // Every row looks the same: the band is vertical, it does not wrap from row to row.
            for (int r = 1; r < rows; r++)
                Assert.True(leds.AsSpan(0, cols).SequenceEqual(leds.AsSpan(r * cols, cols)), $"row {r} differs from row 0");
            // Along a row the colour changes smoothly (no jumps from wrapping).
            for (int c = 1; c < cols; c++)
                Assert.InRange(Math.Abs(leds[c].R - leds[c - 1].R), 0, 40);
            int peak = Brightest(leds.AsSpan(0, cols));
            if (lastPeak is { } lp)
            {
                Assert.True(peak >= lp, $"the band moved left: {lp} → {peak}");
                moved |= peak > lp;
            }
            lastPeak = peak;
        }
        Assert.True(moved, "the band never moved to the right");
    }

    [Fact]
    public void Canvas_wave_follows_its_direction()
    {
        const int rows = 7, cols = 23;
        var points = Grid(rows, cols, out _);
        var leds = new Rgb[rows * cols];
        Rgb[] palette = [new(0, 0, 0), new(255, 0, 0)];
        Effects.Find("wave")!.Render(new EffectFrame(1, palette, 0.5, 1, null, 0.5, Direction: 90), points, leds);
        for (int r = 0; r < rows; r++)
            for (int c = 1; c < cols; c++)
                Assert.Equal(leds[r * cols], leds[r * cols + c]); // moving up: each row is one colour
    }

    [Fact]
    public void Strip_effects_fall_back_to_the_strip_when_given_positions()
    {
        var points = Grid(3, 5, out _);
        foreach (var e in Effects.All.Where(e => e.Space == EffectSpace.Strip))
        {
            var a = new Rgb[15];
            var b = new Rgb[15];
            var f = new EffectFrame(2.5, Palette3, 0.5, 1, 0.5, 0.5);
            e.Render(f, a);
            e.Render(f, points, b);
            Assert.Equal(a, b);
        }
    }

    public static IEnumerable<object[]> CanvasEffects() => Effects.All.Where(e => e.Space == EffectSpace.Canvas).Select(e => new object[] { e.Id });

    [Fact]
    public void The_promised_effects_are_canvas_effects()
    {
        foreach (var id in new[] { "wave", "rainbow", "ripple", "plasma", "aurora", "fire", "comet", "scanner" })
            Assert.Equal(EffectSpace.Canvas, Effects.Find(id)!.Space);
        foreach (var id in new[] { "static", "breathing", "cycle", "sensor" })
            Assert.Equal(EffectSpace.Strip, Effects.Find(id)!.Space);
    }

    [Theory]
    [MemberData(nameof(CanvasEffects))]
    public void Canvas_effects_handle_any_points_and_allocate_nothing(string id)
    {
        var e = Effects.Find(id)!;
        var g = new DeviceGeometry([LedLayout.Matrix(7, 23), LedLayout.Ring(12), LedLayout.Strip(1), LedLayout.Strip(0)]);
        var zones = LightingCanvas.Bake(g, new Placement(0.5, 0.5));
        foreach (var pts in zones)
            foreach (var knob in new[] { 0.0, 1.0 })
                foreach (var t in new[] { 0.0, 59.9, 86_400.5 })
                    foreach (var dir in new[] { 0.0, 135.0, 359.0 })
                        e.Render(new EffectFrame(t, Palette3, knob, 1, knob, knob, dir), pts, new Rgb[pts.Length]);
        // Mismatched lengths fall back to the strip instead of reading past the points.
        e.Render(new EffectFrame(1, Palette3, 0.5, 1, null), zones[1].AsSpan(0, 3), new Rgb[5]);

        var leds = new Rgb[zones[0].Length];
        IReadOnlyList<Rgb> pal = Palette3;
        e.Render(new EffectFrame(0, pal, 0.5, 1, 0.5, 0.5, 30), zones[0], leds);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
            e.Render(new EffectFrame(i / 60.0, pal, 0.5, 1, 0.5, 0.5, 30), zones[0], leds);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [MemberData(nameof(CanvasEffects))]
    public void Canvas_effects_are_deterministic_and_move(string id)
    {
        var e = Effects.Find(id)!;
        var g = new DeviceGeometry([LedLayout.Matrix(7, 23)]);
        var pts = LightingCanvas.Bake(g, new Placement(0.5, 0.8))[0];
        var a = new Rgb[pts.Length];
        var b = new Rgb[pts.Length];
        e.Render(new EffectFrame(12.25, Palette3, 0.7, 1, null, 0.8), pts, a);
        e.Render(new EffectFrame(12.25, Palette3, 0.7, 1, null, 0.8), pts, b);
        Assert.Equal(a, b);
        if (e.IsStill) return; // gradient, zones, lock keys: change only with their inputs
        bool changed = false;
        foreach (var t in new[] { 12.5, 13.1, 14.7, 18.2, 25.0, 40.0 })
        {
            e.Render(new EffectFrame(t, Palette3, 0.7, 1, null, 0.8), pts, b);
            if (!a.AsSpan().SequenceEqual(b)) { changed = true; break; }
        }
        Assert.True(changed, $"{id} looks frozen on the canvas");
    }

    [Fact]
    public void Fire_rises_from_the_bottom_of_a_keyboard()
    {
        const int rows = 7, cols = 23;
        var pts = Grid(rows, cols, out _);
        Rgb[] palette = [new(0, 0, 0), new(255, 255, 255)]; // brightness = heat
        double bottom = 0, top = 0;
        var leds = new Rgb[rows * cols];
        for (int s = 0; s < 40; s++)
        {
            Effects.Find("fire")!.Render(new EffectFrame(s * 0.37, palette, 0.5, 1, null, 0.5), pts, leds);
            for (int c = 0; c < cols; c++) { bottom += leds[(rows - 1) * cols + c].R; top += leds[c].R; }
        }
        Assert.True(bottom > top * 2, $"bottom row {bottom} should be much hotter than the top {top}");
    }

    [Fact]
    public void Every_effect_lists_its_parameters()
    {
        foreach (var e in Effects.All)
        {
            var ps = e.Params;
            Assert.Contains(ps, p => p.Kind == EffectParamKind.Palette);
            Assert.Equal(e.IntensityMeaning is not null, ps.Any(p => p.Kind == EffectParamKind.Intensity));
            // Only canvas effects have a direction; those that turn or fall around a centre don't list one.
            if (ps.Any(p => p.Kind == EffectParamKind.Direction)) Assert.Equal(EffectSpace.Canvas, e.Space);
            Assert.Equal(!e.IsStill, ps.Any(p => p.Kind == EffectParamKind.Speed));
            Assert.Equal(ps.Count, ps.Select(p => p.Kind).Distinct().Count());
            Assert.All(ps, p => Assert.True(p.Min <= p.Default && p.Default <= p.Max, $"{e.Id} {p.Label}"));
            if (ps.FirstOrDefault(p => p.Kind == EffectParamKind.Intensity) is { } intensity) Assert.Equal(e.IntensityMeaning, intensity.Meaning);
        }
        Assert.DoesNotContain(Effects.Find("static")!.Params, p => p.Kind == EffectParamKind.Speed);
        Assert.Contains(Effects.Find("wave")!.Params, p => p.Kind == EffectParamKind.Speed);
    }

    [Fact]
    public void Engine_keeps_matrix_cells_without_a_key_black()
    {
        var layout = KeyLayoutFile.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", "layouts", "razer-blackwidow-v4.json")));
        var kb = new FakeDevice(DeviceKind.Keyboard, 161);
        using var engine = new LightingEngine();
        engine.Pause(false);
        var entry = DeviceDatabase.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", "razer-blackwidow-v4.json")));
        engine.Attach(kb, 1, DeviceGeometry.For(entry, kb.Zones, layout));
        engine.SetTheme(ThemeFile.Parse("""{ "schema": 1, "id": "white", "name": "White", "palette": ["#FFFFFF"], "effect": "static" }"""));
        engine.RenderFrame(1);
        var spots = LedLayout.FromKeys(layout).Leds;
        for (int i = 0; i < 161; i++)
            Assert.Equal(spots[i].Present ? new Rgb(255, 255, 255) : Rgb.Black, kb.Sent[0][i]);
        Assert.Equal(Rgb.Black, kb.Sent[0][22]);
    }
}
