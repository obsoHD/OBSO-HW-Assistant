using System.Diagnostics;
using System.Text.Json;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using Xunit.Abstractions;

namespace Obso.HwAssistant.Sdk.Tests;

/// <summary>Runs on its own: the raster benchmark keeps the CPU busy, which upsets other tests' allocation counts.</summary>
[CollectionDefinition(nameof(EffectGalleryTests), DisableParallelization = true)]
public sealed class EffectGallerySerial;

/// <summary>The effect gallery's SDK side: metadata, favourites, theme composing, previews and the raster.</summary>
[Collection(nameof(EffectGalleryTests))]
public class EffectGalleryTests(ITestOutputHelper output)
{
    static readonly Rgb Red = new(255, 0, 0);
    static readonly Rgb Blue = new(0, 0, 255);

    // ── Gallery metadata ──

    [Fact]
    public void Every_effect_is_in_the_gallery_with_a_group_and_a_one_line_summary()
    {
        Assert.Equal(Effects.All.Select(e => e.Id), EffectGallery.All.Select(e => e.Id));
        foreach (var info in EffectGallery.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(info.Summary));
            Assert.DoesNotContain(". ", info.Summary.TrimEnd('.'), StringComparison.Ordinal);
        }
        Assert.Equal(EffectCategory.Sensor, EffectGallery.Find("sensor")!.Category);
        Assert.Equal(EffectInputs.Sensor, EffectGallery.Find("SENSOR")!.Inputs);
        Assert.All(EffectGallery.All, e => Assert.Equal((e.Effect.Category, e.Effect.Inputs), (e.Category, e.Inputs)));
        Assert.True(EffectGallery.Find("wave")!.OnCanvas);
        // Every group has effects, so no chip is empty
        foreach (var c in Enum.GetValues<EffectCategory>())
            Assert.Contains(EffectGallery.All, e => e.Category == c);
    }

    [Fact]
    public void Search_matches_every_word_in_name_description_or_group()
    {
        var fire = EffectGallery.Find("fire")!;
        Assert.True(EffectGallery.Matches(fire, null));
        Assert.True(EffectGallery.Matches(fire, "  "));
        Assert.True(EffectGallery.Matches(fire, "FIRE"));
        Assert.True(EffectGallery.Matches(fire, "nature flames"));
        Assert.False(EffectGallery.Matches(fire, "fire ocean"));
        Assert.Equal("Fades in and out, one palette colour per breath.", EffectGallery.FirstSentence("Fades in and out, one palette colour per breath."));
        Assert.Equal("One.", EffectGallery.FirstSentence("One. Two."));
        Assert.Equal("v1.2 works", EffectGallery.FirstSentence("v1.2 works"));
    }

    // ── Favourites ──

    sealed class Holder
    {
        public List<string>? FavouriteEffects { get; set; } = [];
    }

    [Fact]
    public void Favourites_repair_nulls_junk_duplicates_and_size()
    {
        Assert.Empty(EffectFavourites.Repair(null));
        Assert.Equal(["fire", "wave", "future-effect"], EffectFavourites.Repair(["Fire ", null, "", "wave", "fire", "../x", "a b", "future-effect"]));
        var many = Enumerable.Range(0, 200).Select(i => $"e{i}").ToList();
        Assert.Equal(EffectFavourites.Max, EffectFavourites.Repair(many).Count);
    }

    [Fact]
    public void Favourites_round_trip_through_settings_json_and_repair_a_null()
    {
        var json = JsonSerializer.Serialize(new Holder { FavouriteEffects = ["fire", "aurora"] });
        var back = JsonSerializer.Deserialize<Holder>(json)!;
        Assert.Equal(["fire", "aurora"], EffectFavourites.Repair(back.FavouriteEffects));

        var hand = JsonSerializer.Deserialize<Holder>("""{ "FavouriteEffects": null }""")!;
        Assert.Null(hand.FavouriteEffects);
        Assert.Empty(EffectFavourites.Repair(hand.FavouriteEffects));
        var withNulls = JsonSerializer.Deserialize<Holder>("""{ "FavouriteEffects": [null, "WAVE"] }""")!;
        Assert.Equal(["wave"], EffectFavourites.Repair(withNulls.FavouriteEffects));
    }

    [Fact]
    public void Favourite_toggle_adds_and_removes()
    {
        var favs = new List<string>();
        Assert.True(EffectFavourites.Toggle(favs, "Fire"));
        Assert.Equal(["fire"], favs);
        Assert.False(EffectFavourites.Toggle(favs, "fire"));
        Assert.Empty(favs);
        Assert.False(EffectFavourites.Toggle(favs, "not valid!"));
        Assert.Empty(favs);
    }

    // ── Apply to: masks become layers ──

    static EffectChoice Choice(string effect, params Rgb[] palette) => new(effect, palette.Length > 0 ? palette : [Red], 0.3, 0.7, 90);

    const string Violet = """{ "schema": 1, "id": "obso-violet", "name": "Violet", "palette": ["#8B3DFF", "#3D8BFF"], "effect": "wave", "speed": 0.4, "brightness": 0.8, "category": "signature" }""";

    [Fact]
    public void Apply_to_all_devices_is_a_plain_theme_that_keeps_the_brightness()
    {
        var current = ThemeFile.Parse(Violet);
        var t = ThemeComposer.Apply(current, Choice("fire", Red, Blue), null);
        Assert.Equal(ThemeComposer.LiveId, t.Id);
        Assert.Equal("fire", t.Effect);
        Assert.Null(t.Layers);
        Assert.Empty(t.ResolvedLayers);
        Assert.Equal(0.8, t.Brightness);
        Assert.Equal([Red, Blue], t.Colors);
        Assert.Equal(90, t.Direction);
        Assert.Null(ThemeComposer.Apply(current, Choice("fire"), ["ALL", "@wasd"]).Layers); // "all" wins: no layers
        Assert.Equal("wave", current.Effect); // the current theme is never changed
    }

    [Fact]
    public void Apply_to_a_key_group_adds_a_masked_layer_on_top_of_the_current_theme()
    {
        var current = ThemeFile.Parse(Violet);
        var t = ThemeComposer.Apply(current, Choice("static", Red), ["@WASD"]);
        Assert.Equal(2, t.ResolvedLayers.Count);
        Assert.Equal("wave", t.ResolvedLayers[0].Look.Effect.Id); // the current theme, underneath
        Assert.Empty(t.ResolvedLayers[0].Mask);
        Assert.Equal(["@wasd"], t.ResolvedLayers[1].Mask);
        Assert.Equal([Red], t.ResolvedLayers[1].Look.Colors);
        Assert.Null(t.Category);
        Assert.Equal("Wave everywhere, Static on WASD keys.", t.Description);

        // Applying to the same keys again replaces that layer; another group stacks
        var again = ThemeComposer.Apply(t, Choice("breathing", Blue), ["@wasd"]);
        Assert.Equal(2, again.ResolvedLayers.Count);
        Assert.Equal("breathing", again.ResolvedLayers[1].Look.Effect.Id);
        var more = ThemeComposer.Apply(again, Choice("fire"), ["@arrows"], label: m => m == "@arrows" ? "the arrows" : m);
        Assert.Equal(3, more.ResolvedLayers.Count);
        Assert.Contains("Fire on the arrows", more.Description, StringComparison.Ordinal);

        // The result is a valid theme file: it saves and loads back unchanged
        Assert.Equal(ThemeFile.Serialize(more), ThemeFile.Serialize(ThemeFile.Parse(ThemeFile.Serialize(more))));
    }

    [Fact]
    public void Apply_to_a_device_masks_by_its_id_and_parts_become_layers()
    {
        var parts = ThemeFile.Parse("""
            { "schema": 1, "id": "parts", "name": "Parts", "palette": ["#FF0000"], "effect": "static",
              "parts": { "fans": { "effect": "wave", "palette": ["#00FF00"] } } }
            """);
        var t = ThemeComposer.Apply(parts, Choice("fire"), ["razer-blackwidow-v4"]);
        Assert.Null(t.Parts);
        Assert.Equal(3, t.ResolvedLayers.Count);
        Assert.Equal(["fans"], t.ResolvedLayers[1].Mask);
        Assert.Equal("wave", t.ResolvedLayers[1].Look.Effect.Id);
        Assert.Equal(["razer-blackwidow-v4"], t.ResolvedLayers[2].Mask);
    }

    [Fact]
    public void The_gallery_marks_its_themes_and_never_takes_over_another_themes_id()
    {
        var mine = ThemeComposer.Apply(null, Choice("fire"), null);
        Assert.Equal(ThemeComposer.LiveAuthor, mine.Author);
        Assert.Equal(ThemeComposer.LiveAuthor, ThemeComposer.Apply(mine, Choice("static"), ["@wasd"]).Author);

        Assert.Equal("my-lighting", ThemeComposer.PickLiveId(_ => null));
        Assert.Equal("my-lighting", ThemeComposer.PickLiveId(id => id == "my-lighting" ? mine : null));
        var foreign = ThemeFile.Parse("""{ "schema": 1, "id": "my-lighting", "name": "Someone's", "palette": ["#FF0000"] }""");
        var foreign2 = ThemeFile.Parse("""{ "schema": 1, "id": "my-lighting-2", "name": "Also", "author": "Bob", "palette": ["#FF0000"] }""");
        Assert.Equal("my-lighting-3", ThemeComposer.PickLiveId(id => id switch { "my-lighting" => foreign, "my-lighting-2" => foreign2, _ => null }));
        Assert.Equal("my-lighting-2", ThemeComposer.PickLiveId(id => id == "my-lighting" ? foreign : id == "my-lighting-2" ? mine : null));
    }

    [Fact]
    public void Apply_keeps_at_most_eight_layers_and_the_bottom_one()
    {
        var t = ThemeFile.Parse(Violet);
        string[] masks = ["@wasd", "@arrows", "@frow", "@numbers", "@numpad", "@underglow", "@macros", "w", "q", "e"];
        foreach (var m in masks) t = ThemeComposer.Apply(t, Choice("static"), [m]);
        Assert.Equal(ThemeFile.MaxLayers, t.ResolvedLayers.Count);
        Assert.Equal("wave", t.ResolvedLayers[0].Look.Effect.Id);
        Assert.Equal(["e"], t.ResolvedLayers[^1].Mask);
        Assert.DoesNotContain(t.ResolvedLayers, l => l.Mask.Contains("@wasd"));
    }

    [Fact]
    public void Apply_without_a_current_theme_or_with_a_sensor_effect()
    {
        var dark = ThemeComposer.Apply(null, Choice("static", Red), ["@wasd"]);
        Assert.Equal("static", dark.ResolvedLayers[0].Look.Effect.Id);
        Assert.Equal([Rgb.Black], dark.ResolvedLayers[0].Look.Colors);

        var sensor = ThemeComposer.Apply(null, new EffectChoice("sensor", [Blue, Red], Sensor: "gpu.temp", SensorMin: 30, SensorMax: 80), null);
        Assert.Equal("gpu.temp", sensor.Sensor);
        Assert.Equal("sensor", sensor.Category);
        var layered = ThemeComposer.Apply(ThemeFile.Parse(Violet), new EffectChoice("sensor", [Blue, Red]), ["@frow"]);
        Assert.Equal("cpu.temp", layered.Sensor);
        Assert.Throws<ThemeException>(() => ThemeComposer.Apply(null, Choice("static"), ["@nope"]));
    }

    [Fact]
    public void A_masked_layer_lights_only_those_keys_on_the_preview()
    {
        var current = ThemeComposer.Everywhere(new EffectChoice("static", [Blue]));
        var t = ThemeComposer.Apply(current, new EffectChoice("static", [Red]), ["@wasd"]);
        var (preview, _, kb, fan) = PreviewRigs.Thumbnail();
        using (preview)
        {
            preview.SetTheme(t);
            preview.Render(1);
            var points = preview.Points(kb)[0];
            var colors = preview.Colors(kb, 0);
            for (int i = 0; i < points.Length; i++)
            {
                if (!points[i].Present) continue;
                Assert.Equal(points[i].Key is "w" or "a" or "s" or "d" ? Red : Blue, colors[i]);
            }
            Assert.All(preview.Colors(fan, 0).ToArray(), c => Assert.Equal(Blue, c));
        }
    }

    // ── Stage preview ──

    [Fact]
    public void Stage_preview_places_devices_like_the_engine()
    {
        var keyboard = new FakeDevice(DeviceKind.Keyboard, 61);
        var fans = new FakeDevice(DeviceKind.FanHub, 16, 16);
        var mouse = new FakeDevice(DeviceKind.Mouse, 3);
        using var engine = new LightingEngine { Manual = true };
        using var preview = new StagePreview();
        foreach (var d in new ILightingDevice[] { keyboard, fans, mouse })
        {
            engine.Attach(d);
            preview.Add(d.Name, d.Kind, d.Zones, null);
        }
        Assert.Equal(engine.PlacementOf(fans), preview.PlacementOf(1));
        Assert.Equal(engine.PointsOf(fans, 1), preview.Points(1)[1]);
        Assert.Equal(engine.PointsOf(mouse, 0), preview.Points(2)[0]);
    }

    [Fact]
    public void Stage_preview_is_deterministic_and_allocation_free()
    {
        var theme = ThemeFile.Parse("""
            { "schema": 1, "id": "heavy", "name": "Heavy", "palette": ["#200040", "#8B3DFF", "#FF3D8B"], "effect": "aurora",
              "layers": [ { }, { "effect": "ripple", "blend": "add", "opacity": 0.6 }, { "effect": "static", "palette": ["#FFFFFF"], "mask": ["@wasd"] } ] }
            """);
        var (a, _, kbA, fanA) = PreviewRigs.Thumbnail();
        var (b, _, kbB, _) = PreviewRigs.Thumbnail();
        using (a)
        using (b)
        {
            a.SetTheme(theme);
            b.SetTheme(theme);
            for (int i = 0; i < 5; i++) a.Render(i / 30.0); // warm up (JIT)
            a.Render(7.25);
            b.Render(7.25);
            Assert.Equal(a.Colors(kbA, 0).ToArray(), b.Colors(kbB, 0).ToArray());
            Assert.Contains(a.Colors(fanA, 0).ToArray(), c => c != Rgb.Black);

            Assert.Equal(0, Allocations.Measure(() =>
            {
                for (int i = 0; i < 300; i++) a.Render(1 + i / 30.0);
            }));
        }
    }

    // ── Engine mirror for the live stage ──

    [Fact]
    public void Engine_mirrors_sent_frames_only_when_asked_without_allocating()
    {
        var device = new FakeDevice(DeviceKind.LedStrip, 8);
        using var engine = new LightingEngine { Manual = true };
        engine.SetTheme(ThemeComposer.Everywhere(new EffectChoice("wave", [Red, Blue])));
        engine.Attach(device);
        var shown = new Rgb[8];

        engine.RenderFrame(1);
        Assert.True(engine.CopyFrame(device, 0, shown));
        Assert.All(shown, c => Assert.Equal(Rgb.Black, c)); // mirror off: nothing copied

        engine.MirrorFrames = true;
        for (int i = 0; i < 5; i++) engine.RenderFrame(i / 30.0);
        engine.RenderFrame(2.5);
        engine.CopyFrame(device, 0, shown);
        Assert.Equal(device.Sent[0], shown);

        Assert.Equal(0, Allocations.Measure(() =>
        {
            for (int i = 0; i < 300; i++) { engine.RenderFrame(3 + i / 30.0); engine.CopyFrame(device, 0, shown); }
        }));

        engine.RenderBlack();
        engine.CopyFrame(device, 0, shown);
        Assert.All(shown, c => Assert.Equal(Rgb.Black, c));
        Assert.False(engine.CopyFrame(new FakeDevice(DeviceKind.Mouse, 1), 0, shown));
        Assert.False(engine.CopyFrame(device, 3, shown));
    }

    // ── Raster ──

    [Fact]
    public void Raster_lights_a_sprite_exactly_and_leaves_the_rest_transparent()
    {
        var raster = new LedRaster(40, 20, [new LedSprite(10, 10, 10, 10, 2, 3), new LedSprite(30, 10, 0, 0, 0, 0)]);
        var pixels = new int[40 * 20];
        raster.Draw([Red, Blue], pixels);
        int centre = pixels[10 * 40 + 10];
        Assert.Equal(unchecked((int)0xEBEB0000), centre); // 92 % of the colour: B=0, G=0, R=235, A=235
        Assert.Equal(0, pixels[10 * 40 + 30]); // a zero-size sprite draws nothing
        Assert.Equal(0, pixels[0]);
        int halo = pixels[10 * 40 + 16]; // one pixel outside the body
        Assert.InRange((halo >> 16) & 0xFF, 1, 200);

        raster.Draw([Rgb.Black], pixels); // off: transparent again
        Assert.All(pixels, p => Assert.Equal(0, p));
        Assert.Throws<ArgumentException>(() => raster.Draw([Red], new int[10]));
    }

    [Fact]
    public void Raster_is_deterministic_allocation_free_and_cheap_at_stage_size()
    {
        // About the stage: a 161-key keyboard, 3 fan rings and a strip in a 900 × 260 pixel area.
        var sprites = new List<LedSprite>();
        for (int r = 0; r < 7; r++)
            for (int c = 0; c < 23; c++) sprites.Add(new LedSprite(60f + c * 26f, 110f + r * 22f, 22, 18, 3, 3));
        for (int f = 0; f < 3; f++)
            for (int i = 0; i < 16; i++)
                sprites.Add(new LedSprite((float)(720.0 + f * 60.0 + 22 * Math.Sin(i * Math.PI / 8)), (float)(60 - 22 * Math.Cos(i * Math.PI / 8)), 7, 7, 3.5f, 6));
        for (int i = 0; i < 40; i++) sprites.Add(new LedSprite(60f + i * 15f, 20, 8, 8, 4, 6));
        var raster = new LedRaster(900, 260, sprites);
        var colors = new Rgb[sprites.Count];
        var pixels = new int[900 * 260];
        var again = new int[900 * 260];
        void Fill(double t) { for (int i = 0; i < colors.Length; i++) colors[i] = EffectKit.Hsv(t + i / 50.0, 1, 1); }

        Fill(0.3);
        raster.Draw(colors, pixels);
        raster.Draw(colors, again);
        Assert.Equal(pixels, again);

        for (int i = 0; i < 10; i++) raster.Draw(colors, pixels); // warm up
        Assert.Equal(0, Allocations.Measure(() =>
        {
            for (int i = 0; i < 100; i++) raster.Draw(colors, pixels);
        }));

        const int frames = 300;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < frames; i++) raster.Draw(colors, pixels);
        double ms = sw.Elapsed.TotalMilliseconds / frames;
        output.WriteLine($"{raster.Count} LEDs, {raster.Coverage} pixel writes, 900 x 260: {ms:0.000} ms per frame ({ms * 30 / 10:0.00}% of a core at 30 fps)");
        Assert.True(ms < 20, $"a frame took {ms:0.00} ms");
    }
}
