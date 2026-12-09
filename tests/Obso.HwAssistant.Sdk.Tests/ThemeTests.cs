using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class ThemeTests
{
    const string Valid = """
        { "schema": 1, "id": "test-theme", "name": "Test", "palette": ["#FF0000", "00ff00"], "effect": "wave", "speed": 0.5, "brightness": 1 }
        """;

    [Fact]
    public void Parses_valid_theme_and_normalises_colours()
    {
        var t = ThemeFile.Parse(Valid);
        Assert.Equal("test-theme", t.Id);
        Assert.Equal(["#FF0000", "#00FF00"], t.Palette);
        Assert.Equal(new Rgb(0, 255, 0), t.Colors[1]);
    }

    public static IEnumerable<object[]> ShippedThemes() =>
        Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "themes"), "*.json").Select(f => new object[] { Path.GetFileName(f) });

    [Theory]
    [MemberData(nameof(ShippedThemes))]
    public void Every_shipped_theme_is_valid_and_named_after_its_id(string file)
    {
        var t = ThemeFile.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "themes", file)));
        Assert.Equal(Path.GetFileNameWithoutExtension(file), t.Id);
    }

    [Theory]
    [InlineData("""{ "schema": 1, "id": "../evil", "name": "x", "palette": ["#000000"], "effect": "static" }""")]
    [InlineData("""{ "schema": 1, "id": "Upper", "name": "x", "palette": ["#000000"], "effect": "static" }""")]
    [InlineData("""{ "schema": 2, "id": "ok-id", "name": "x", "palette": ["#000000"], "effect": "static" }""")]
    [InlineData("""{ "schema": 1, "id": "ok-id", "name": "", "palette": ["#000000"], "effect": "static" }""")]
    [InlineData("""{ "schema": 1, "id": "ok-id", "name": "x", "palette": [], "effect": "static" }""")]
    [InlineData("""{ "schema": 1, "id": "ok-id", "name": "x", "palette": ["red"], "effect": "static" }""")]
    [InlineData("""{ "schema": 1, "id": "ok-id", "name": "x", "palette": ["#000000"], "effect": "run-script" }""")]
    [InlineData("""{ "schema": 1, "id": "ok-id", "name": "x", "palette": ["#000000"], "effect": "sensor" }""")]
    [InlineData("""{ "schema": 1, "id": "ok-id", "name": "x", "palette": ["#000000"], "effect": "sensor", "sensor": "C:\\secrets" }""")]
    [InlineData("""{ "schema": 1, "id": "ok-id", "name": "x\u0007", "palette": ["#000000"], "effect": "static" }""")]
    [InlineData("""not json""")]
    public void Rejects_bad_themes(string json) =>
        Assert.Throws<ThemeException>(() => ThemeFile.Parse(json));

    [Fact]
    public void Rejects_oversized_files()
    {
        var big = new byte[ThemeFile.MaxBytes + 1];
        Assert.Throws<ThemeException>(() => ThemeFile.Parse(big));
    }

    [Fact]
    public void Rejects_too_many_colours()
    {
        var palette = string.Join(",", Enumerable.Repeat("\"#112233\"", ThemeFile.MaxColors + 1));
        Assert.Throws<ThemeException>(() => ThemeFile.Parse($$"""{ "schema": 1, "id": "ok-id", "name": "x", "palette": [{{palette}}], "effect": "static" }"""));
    }

    [Fact]
    public void Clamps_speed_and_brightness()
    {
        var t = ThemeFile.Parse("""{ "schema": 1, "id": "ok-id", "name": "x", "palette": ["#000000"], "effect": "static", "speed": 9, "brightness": -2 }""");
        Assert.Equal(1, t.Speed);
        Assert.Equal(0, t.Brightness);
    }
}

public class EffectTests
{
    static readonly Rgb[] Palette = [new(255, 0, 0), new(0, 0, 255)];

    [Fact]
    public void Every_effect_fills_every_led_for_any_time()
    {
        var leds = new Rgb[37];
        foreach (var e in Effects.All)
            foreach (var t in new[] { 0, 0.33, 7.5, 1234.5 })
            {
                Array.Fill(leds, new Rgb(1, 2, 3));
                e.Render(new EffectFrame(t, Palette, 0.5, 1, 0.5), leds);
                Assert.DoesNotContain(new Rgb(1, 2, 3), leds);
            }
    }

    [Fact]
    public void Static_spreads_palette_from_first_to_last()
    {
        var leds = new Rgb[5];
        Effects.Find("static")!.Render(new EffectFrame(0, Palette, 0, 1, null), leds);
        Assert.Equal(Palette[0], leds[0]);
        Assert.Equal(Palette[1], leds[^1]);
    }

    [Fact]
    public void Sensor_maps_cold_and_hot_to_palette_ends()
    {
        var leds = new Rgb[1];
        var sensor = Effects.Find("sensor")!;
        sensor.Render(new EffectFrame(0, Palette, 0, 1, 0), leds);
        Assert.Equal(Palette[0], leds[0]);
        sensor.Render(new EffectFrame(0, Palette, 0, 1, 1), leds);
        Assert.Equal(Palette[1], leds[0]);
    }

    [Fact]
    public void Brightness_zero_is_black()
    {
        var leds = new Rgb[3];
        foreach (var e in Effects.All)
        {
            e.Render(new EffectFrame(1, Palette, 0.5, 0, 0.5), leds);
            Assert.All(leds, c => Assert.Equal(Rgb.Black, c));
        }
    }
}
