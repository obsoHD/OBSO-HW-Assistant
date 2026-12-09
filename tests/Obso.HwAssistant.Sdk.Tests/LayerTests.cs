using System.Diagnostics;
using System.Text.Json.Nodes;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using Xunit.Abstractions;

namespace Obso.HwAssistant.Sdk.Tests;

public class LayerTests(ITestOutputHelper output)
{
    static readonly Rgb Grey = new(100, 100, 100);
    static readonly Rgb Orange = new(200, 100, 0);

    [Theory]
    [InlineData(BlendMode.Normal, 200, 100, 0)]
    [InlineData(BlendMode.Add, 255, 200, 100)]
    [InlineData(BlendMode.Multiply, 78, 39, 0)]     // 100*200/255, 100*100/255, 0
    [InlineData(BlendMode.Screen, 222, 161, 100)]   // 255 - (155*55/255), 255 - (155*155/255), 100
    [InlineData(BlendMode.Max, 200, 100, 100)]
    public void Blend_modes_at_full_opacity(BlendMode mode, int r, int g, int b) =>
        Assert.Equal(new Rgb((byte)r, (byte)g, (byte)b), Compositor.Blend(Grey, Orange, 1, mode));

    [Fact]
    public void Opacity_mixes_between_below_and_the_blend()
    {
        Assert.Equal(Grey, Compositor.Blend(Grey, Orange, 0, BlendMode.Normal));
        Assert.Equal(new Rgb(150, 100, 50), Compositor.Blend(Grey, Orange, 0.5, BlendMode.Normal));
        Assert.Equal(new Rgb(178, 150, 100), Compositor.Blend(Grey, Orange, 0.5, BlendMode.Add)); // halfway to (255,200,100)
        Assert.Equal(Grey, Compositor.Blend(Grey, new Rgb(255, 255, 255), 1, BlendMode.Multiply)); // white keeps what's below
        Assert.Equal(Grey, Compositor.Blend(Grey, Rgb.Black, 1, BlendMode.Screen)); // black keeps what's below
    }

    [Fact]
    public void Span_blend_uses_mask_weights()
    {
        Rgb[] below = [Grey, Grey, Grey];
        Rgb[] layer = [Orange, Orange, Orange];
        Compositor.Blend(below, layer, [0, 255, 128], 1, BlendMode.Normal);
        Assert.Equal(Grey, below[0]);
        Assert.Equal(Orange, below[1]);
        Assert.Equal(new Rgb(150, 100, 50), below[2]);

        Rgb[] all = [Grey, Grey];
        Compositor.Blend(all, layer.AsSpan(0, 2), [], 0.5, BlendMode.Normal); // empty weights: every LED
        Assert.All(all, c => Assert.Equal(new Rgb(150, 100, 50), c));
    }

    static LedPoint Key(string? key) => new(0.5f, 0.5f, 0, 0, 0, 0, 0, 0, key, LayoutShape.Keys);

    [Fact]
    public void Masks_resolve_kinds_ids_keys_and_groups()
    {
        LedPoint[] kb = [Key("w"), Key("a"), Key("q"), Key("f5"), Key("underglow-3"), Key("num7"), Key(null)];
        Assert.Null(LayerMasks.For([], DeviceKind.Keyboard, null, kb));
        Assert.Null(LayerMasks.For(["keyboard"], DeviceKind.Keyboard, null, kb));
        Assert.Same(LayerMasks.None, LayerMasks.For(["fans"], DeviceKind.Keyboard, null, kb));
        Assert.Null(LayerMasks.For(["razer-blackwidow-v4"], DeviceKind.Keyboard, "razer-blackwidow-v4", kb));
        Assert.Same(LayerMasks.None, LayerMasks.For(["razer-basilisk-v3"], DeviceKind.Keyboard, "razer-blackwidow-v4", kb));
        Assert.Equal([255, 255, 0, 0, 0, 0, 0], LayerMasks.For(["@wasd"], DeviceKind.Keyboard, null, kb)!);
        Assert.Equal([0, 0, 255, 255, 0, 0, 0], LayerMasks.For(["q", "@frow"], DeviceKind.Keyboard, null, kb)!);
        Assert.Equal([0, 0, 0, 0, 255, 255, 0], LayerMasks.For(["@underglow", "@numpad"], DeviceKind.Keyboard, null, kb)!);
        // Key names on a device without keys: nothing to light.
        Assert.Same(LayerMasks.None, LayerMasks.For(["@wasd"], DeviceKind.FanHub, null, [Key(null), Key(null)]));
    }

    const string Layered = """
        { "schema": 1, "id": "layered", "name": "Layered", "palette": ["#102040", "#40A0FF"], "effect": "wave", "speed": 0.4,
          "direction": 450,
          "layers": [
            { },
            { "effect": "static", "palette": ["#FF0000"], "mask": ["@wasd", "Arrows-X"], "blend": "ADD", "opacity": 3 },
            { "effect": "breathing", "direction": -90, "mask": ["all", "q"], "blend": "screen" }
          ] }
        """;

    [Fact]
    public void Layers_parse_with_defaults_from_the_theme()
    {
        var t = ThemeFile.Parse(Layered);
        Assert.Equal(90, t.Direction);
        Assert.Equal(3, t.ResolvedLayers.Count);
        var base0 = t.ResolvedLayers[0];
        Assert.Equal("wave", base0.Look.Effect.Id);
        Assert.Equal(0.4, base0.Look.Speed);
        Assert.Equal(90, base0.Look.Direction);
        Assert.Equal(BlendMode.Normal, base0.Blend);
        Assert.Empty(base0.Mask);
        var keys = t.ResolvedLayers[1];
        Assert.Equal(BlendMode.Add, keys.Blend);
        Assert.Equal(1, keys.Opacity);
        Assert.Equal(["@wasd", "arrows-x"], keys.Mask);
        Assert.Equal([new Rgb(255, 0, 0)], keys.Look.Colors);
        Assert.Equal(270, t.ResolvedLayers[2].Look.Direction);
        Assert.Empty(t.ResolvedLayers[2].Mask); // "all" wins
        Assert.False(t.IsStill);
    }

    [Fact]
    public void Theme_json_round_trips_with_and_without_layers()
    {
        var layered = ThemeFile.Parse(Layered);
        var again = ThemeFile.Parse(ThemeFile.Serialize(layered));
        Assert.Equal(ThemeFile.Serialize(layered), ThemeFile.Serialize(again));
        Assert.Equal(layered.ResolvedLayers.Count, again.ResolvedLayers.Count);
        Assert.Equal("add", again.Layers![1].Blend);
        Assert.Null(again.Layers[2].Mask);

        const string plain = """{ "schema": 1, "id": "plain", "name": "Plain", "palette": ["#FF0000"], "effect": "wave", "speed": 0.3 }""";
        var t = ThemeFile.Parse(plain);
        var json = ThemeFile.Serialize(t);
        Assert.DoesNotContain("layers", json);
        Assert.DoesNotContain("direction", json); // default direction isn't written: old files stay as they were
        Assert.Empty(ThemeFile.Parse(json).ResolvedLayers);
        Assert.Contains("\"direction\": 45", ThemeFile.Serialize(ThemeFile.Parse(plain.Replace("\"speed\"", "\"direction\": 45, \"speed\""))));
    }

    public static TheoryData<string> BadLayers() => new()
    {
        """{ "layers": [ { "effect": "nope" } ] }""",
        """{ "layers": [ { "blend": "overlay" } ] }""",
        """{ "layers": [ { "mask": ["../x"] } ] }""",
        """{ "layers": [ { "mask": ["@nope"] } ] }""",
        """{ "layers": [ { "palette": [] } ] }""",
        """{ "layers": [ { "palette": ["red"] } ] }""",
        """{ "layers": [ null ] }""",
        """{ "layers": [ { } ], "parts": { "keyboard": { "palette": ["#FF0000"] } } }""",
        """{ "layers": [ {}, {}, {}, {}, {}, {}, {}, {}, {} ] }""",
        """{ "layers": [ { "effect": "sensor" } ] }""", // sensor layer without a sensor
    };

    [Theory]
    [MemberData(nameof(BadLayers))]
    public void Rejects_bad_layers(string extra)
    {
        var o = JsonNode.Parse("""{ "schema": 1, "id": "bad", "name": "Bad", "palette": ["#FFFFFF"] }""")!.AsObject();
        foreach (var (k, v) in JsonNode.Parse(extra)!.AsObject()) o[k] = v?.DeepClone();
        Assert.Throws<ThemeException>(() => ThemeFile.Parse(o.ToJsonString()));
    }

    [Fact]
    public void Rejects_too_many_mask_entries()
    {
        var mask = string.Join(", ", Enumerable.Range(0, ThemeFile.MaxMaskEntries + 1).Select(i => $"\"k{i}\""));
        Assert.Throws<ThemeException>(() => ThemeFile.Parse($$"""{ "schema": 1, "id": "m", "name": "M", "palette": ["#FFFFFF"], "layers": [ { "mask": [{{mask}}] } ] }"""));
    }

    [Fact]
    public void Shipped_and_catalog_themes_still_load_and_have_no_layers()
    {
        var files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "themes"), "*.json")
            .Concat(Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "catalog", "themes"), "*.json")).ToList();
        Assert.NotEmpty(files);
        foreach (var f in files)
        {
            var t = ThemeFile.Parse(File.ReadAllBytes(f));
            Assert.Empty(t.ResolvedLayers);
            Assert.Equal(0, t.Direction);
            Assert.Equal(t.Look.IsStill && t.Parts is null, t.IsStill);
        }
    }

    [Fact]
    public void Engine_composites_layers_with_masks()
    {
        var layout = KeyLayoutFile.Parse("""
            { "schema": 1, "id": "mini", "name": "Mini", "matrix": { "rows": 1, "cols": 4 },
              "keys": [ { "key": "q", "row": 0, "col": 0, "x": 0, "y": 0 }, { "key": "w", "row": 0, "col": 1, "x": 1, "y": 0 },
                        { "key": "e", "row": 0, "col": 2, "x": 2, "y": 0 } ] }
            """);
        var kb = new FakeDevice(DeviceKind.Keyboard, 4);
        var fan = new FakeDevice(DeviceKind.FanHub, 3);
        using var engine = new LightingEngine();
        engine.Pause(false);
        engine.Attach(kb, 1, new DeviceGeometry([LedLayout.FromKeys(layout)], "mini-kb"));
        engine.Attach(fan);
        engine.SetTheme(ThemeFile.Parse("""
            { "schema": 1, "id": "stack", "name": "Stack", "palette": ["#202020"], "effect": "static", "brightness": 0.5,
              "layers": [
                { },
                { "palette": ["#FF0000"], "mask": ["w"], "blend": "normal" },
                { "palette": ["#0000FF"], "mask": ["fans"], "blend": "add", "opacity": 0.5 },
                { "palette": ["#00FF00"], "mask": ["mini-kb"], "blend": "max", "opacity": 0 }
              ] }
            """));
        engine.RenderFrame(1);
        Assert.Equal(new Rgb(16, 16, 16), kb.Sent[0][0]);   // base only, at half brightness
        Assert.Equal(new Rgb(128, 0, 0), kb.Sent[0][1]);    // "w" is red
        Assert.Equal(new Rgb(16, 16, 16), kb.Sent[0][2]);
        Assert.Equal(Rgb.Black, kb.Sent[0][3]);             // no key on that cell
        Assert.All(fan.Sent[0], c => Assert.Equal(new Rgb(16, 16, 72), c)); // grey + half the added blue, at half brightness
    }

    [Fact]
    public void Still_layered_themes_are_refreshed_slowly_and_animated_ones_are_not()
    {
        Assert.True(ThemeFile.Parse("""{ "schema": 1, "id": "st", "name": "S", "palette": ["#FFFFFF"], "layers": [ {}, { "mask": ["w"] } ] }""").IsStill);
        Assert.False(ThemeFile.Parse("""{ "schema": 1, "id": "st", "name": "S", "palette": ["#FFFFFF"], "layers": [ {}, { "effect": "comet" } ] }""").IsStill);
        Assert.False(new LightingTheme().IsStill); // not validated yet: refreshed at full rate, never too slowly
    }

    /// <summary>A keyboard that records any frame lighting a key other than "w".</summary>
    sealed class WatchedKeyboard : ILightingDevice
    {
        public volatile bool LitOutsideMask;
        public int Frames;
        public string Name => "Watched";
        public DeviceKind Kind => DeviceKind.Keyboard;
        public IReadOnlyList<LightingZone> Zones { get; } = [new("keys", 4)];
        public void SetZone(int zone, ReadOnlySpan<Rgb> leds)
        {
            for (int i = 0; i < leds.Length; i++)
                if (i != 1 && leds[i] != Rgb.Black) LitOutsideMask = true;
        }
        public void Flush() => Interlocked.Increment(ref Frames);
        public void Dispose() { }
    }

    [Fact]
    public void Switching_to_a_masked_theme_never_flashes_the_whole_device()
    {
        var layout = KeyLayoutFile.Parse("""
            { "schema": 1, "id": "mini", "name": "Mini", "matrix": { "rows": 1, "cols": 4 },
              "keys": [ { "key": "q", "row": 0, "col": 0, "x": 0, "y": 0 }, { "key": "w", "row": 0, "col": 1, "x": 1, "y": 0 },
                        { "key": "e", "row": 0, "col": 2, "x": 2, "y": 0 }, { "key": "r", "row": 0, "col": 3, "x": 3, "y": 0 } ] }
            """);
        var masked = ThemeFile.Parse("""
            { "schema": 1, "id": "keys", "name": "Keys", "palette": ["#000000"], "effect": "static",
              "layers": [ { }, { "palette": ["#FF0000"], "mask": ["w"] } ] }
            """);
        var dark = ThemeFile.Parse("""{ "schema": 1, "id": "dark", "name": "Dark", "palette": ["#000000"], "effect": "static" }""");
        var kb = new WatchedKeyboard();
        using var engine = new LightingEngine();
        engine.Pause(false);
        engine.Attach(kb, 1, new DeviceGeometry([LedLayout.FromKeys(layout)]));
        engine.SetTheme(dark);

        bool stop = false;
        var renderer = new Thread(() =>
        {
            double t = 0;
            while (!Volatile.Read(ref stop)) engine.RenderFrame(t += 0.01);
        });
        renderer.Start();
        for (int i = 0; i < 3000 && !kb.LitOutsideMask; i++)
        {
            engine.SetTheme(i % 2 == 0 ? masked : dark);
            // Re-validating the live theme swaps its resolved layers; frames must stay consistent.
            if (i % 7 == 0) ThemeFile.Validate(masked);
        }
        Volatile.Write(ref stop, true);
        renderer.Join();
        Assert.True(kb.Frames > 0);
        Assert.False(kb.LitOutsideMask, "a frame drew the masked layer on keys outside its mask");
    }

    static (LightingEngine Engine, FakeDevice[] Devices) Rig(string theme)
    {
        var layout = KeyLayoutFile.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", "layouts", "razer-blackwidow-v4.json")));
        var entry = DeviceDatabase.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", "razer-blackwidow-v4.json")));
        var engine = new LightingEngine();
        engine.Pause(false);
        var kb = new FakeDevice(DeviceKind.Keyboard, 161);
        var mouse = new FakeDevice(DeviceKind.Mouse, 11);
        var fans = new FakeDevice(DeviceKind.FanHub, 24, 24, 24, 24);
        var gpu = new FakeDevice(DeviceKind.Gpu, 3);
        var board = new FakeDevice(DeviceKind.Motherboard, 12, 30);
        engine.Attach(kb, 0.9, DeviceGeometry.For(entry, kb.Zones, layout));
        engine.Attach(mouse);
        engine.Attach(fans, 0.7);
        engine.Attach(gpu);
        engine.Attach(board);
        engine.SetTheme(ThemeFile.Parse(theme));
        return (engine, [kb, mouse, fans, gpu, board]);
    }

    const string HeavyTheme = """
        { "schema": 1, "id": "heavy", "name": "Heavy", "palette": ["#FF0000", "#00FF00", "#0000FF", "#FFFF00"], "effect": "wave",
          "layers": [
            { "effect": "aurora" },
            { "effect": "ripple", "blend": "add", "opacity": 0.7 },
            { "effect": "comet", "blend": "max", "direction": 30 },
            { "effect": "fire", "blend": "screen", "mask": ["keyboard", "fans"] },
            { "effect": "plasma", "blend": "multiply", "opacity": 0.4 },
            { "effect": "static", "palette": ["#FFFFFF"], "mask": ["@wasd", "@arrows", "@underglow"] }
          ] }
        """;

    [Theory]
    [InlineData(HeavyTheme)]
    [InlineData("""{ "schema": 1, "id": "single", "name": "Single", "palette": ["#FF0000", "#0000FF"], "effect": "wave" }""")]
    [InlineData("""{ "schema": 1, "id": "strip", "name": "Strip", "palette": ["#FF0000", "#0000FF"], "effect": "twinkle", "parts": { "fans": { "effect": "scanner" } } }""")]
    public void A_frame_allocates_nothing(string theme)
    {
        var (engine, _) = Rig(theme);
        using (engine)
        {
            for (int i = 0; i < 5; i++) engine.RenderFrame(i / 30.0); // warm up (JIT)
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 300; i++) engine.RenderFrame(1 + i / 30.0);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
    }

    [Theory]
    [InlineData(HeavyTheme)]
    [InlineData("""{ "schema": 1, "id": "single", "name": "Single", "palette": ["#FF0000", "#0000FF"], "effect": "wave" }""")]
    public void Frame_cost_stays_small(string theme)
    {
        var (engine, devices) = Rig(theme);
        using (engine)
        {
            int leds = devices.Sum(d => d.Zones.Sum(z => z.LedCount));
            for (int i = 0; i < 30; i++) engine.RenderFrame(i / 30.0);
            const int frames = 600;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < frames; i++) engine.RenderFrame(1 + i / 30.0);
            double ms = sw.Elapsed.TotalMilliseconds / frames;
            output.WriteLine($"{leds} LEDs, {Math.Max(1, ThemeFile.Parse(theme).ResolvedLayers.Count)} layer(s): {ms:0.000} ms per frame ({ms * 30 / 10:0.00}% of a core at 30 fps)");
            Assert.True(ms < 20, $"a frame took {ms:0.00} ms");
        }
    }
}
