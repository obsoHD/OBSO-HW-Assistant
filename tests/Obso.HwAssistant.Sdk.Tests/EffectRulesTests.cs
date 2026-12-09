using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

/// <summary>The rules every effect must follow: stateless, deterministic, allocation-free, robust.</summary>
public class EffectRulesTests
{
    static readonly Rgb[] One = [new(255, 80, 0)];
    static readonly Rgb[] Many = Enumerable.Range(0, 16).Select(i => new Rgb((byte)(i * 16), (byte)(255 - i * 16), 128)).ToArray();

    public static IEnumerable<object[]> AllEffects() => Effects.All.Select(e => new object[] { e.Id });

    static ILightingEffect Get(string id) => Effects.Find(id)!;

    [Fact]
    public void Effect_ids_are_unique_and_described()
    {
        Assert.Equal(Effects.All.Count, Effects.All.Select(e => e.Id).Distinct().Count());
        Assert.All(Effects.All, e => { Assert.False(string.IsNullOrWhiteSpace(e.Name)); Assert.False(string.IsNullOrWhiteSpace(e.Description)); });
    }

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void Handles_any_strip_length_palette_and_knob(string id)
    {
        var e = Get(id);
        foreach (int n in new[] { 0, 1, 2, 7, 300 })
            foreach (var pal in new[] { One, Many })
                foreach (var knob in new[] { 0.0, 1.0 })
                    foreach (var t in new[] { 0.0, 0.016, 59.9, 86_400.5 })
                    {
                        var leds = new Rgb[n];
                        e.Render(new EffectFrame(t, pal, knob, 1, knob, knob), leds); // must not throw
                    }
    }

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void Same_moment_always_looks_the_same(string id)
    {
        var e = Get(id);
        var a = new Rgb[60];
        var b = new Rgb[60];
        foreach (var t in new[] { 0.5, 12.25, 999.9 })
        {
            e.Render(new EffectFrame(t, Many, 0.6, 1, 0.4, 0.7), a);
            e.Render(new EffectFrame(t, Many, 0.6, 1, 0.4, 0.7), b);
            Assert.Equal(a, b);
        }
    }

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void Allocates_nothing_per_frame(string id)
    {
        var e = Get(id);
        var leds = new Rgb[120];
        IReadOnlyList<Rgb> pal = Many;
        e.Render(new EffectFrame(0, pal, 0.5, 1, 0.5, 0.5), leds); // warm up (JIT)
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
            e.Render(new EffectFrame(i / 60.0, pal, 0.5, 1, 0.5, 0.5), leds);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void Animated_effects_move(string id)
    {
        if (Get(id).IsStill) return; // static, sensor, gradient, zones, lock keys
        var e = Get(id);
        var first = new Rgb[40];
        var later = new Rgb[40];
        e.Render(new EffectFrame(10, Many, 0.7, 1, 0.5, 0.8), first);
        bool changed = false;
        foreach (var t in new[] { 10.3, 11.1, 13.7, 17.2, 25.0, 40.0 })
        {
            e.Render(new EffectFrame(t, Many, 0.7, 1, 0.5, 0.8), later);
            if (!first.AsSpan().SequenceEqual(later)) { changed = true; break; }
        }
        Assert.True(changed, $"{id} looks frozen");
    }

    [Fact]
    public void Every_shipped_theme_has_a_category_and_every_effect_is_used()
    {
        var themes = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "themes"), "*.json")
            .Select(f => ThemeFile.Parse(File.ReadAllBytes(f))).ToList();
        Assert.All(themes, t => Assert.NotNull(t.Category));
        // Keyboard effects (lock keys) are overlays: they belong in a layer, not a theme of their own.
        var unused = Effects.All.Where(e => e.Category != EffectCategory.Keyboard).Select(e => e.Id).Except(themes.Select(t => t.Effect)).ToList();
        Assert.Empty(unused);
    }

    [Fact]
    public void Unknown_category_is_rejected_and_intensity_is_clamped()
    {
        Assert.Throws<ThemeException>(() => ThemeFile.Parse("""{ "schema": 1, "id": "x-y", "name": "X", "palette": ["#FFFFFF"], "category": "nope" }"""));
        var t = ThemeFile.Parse("""{ "schema": 1, "id": "x-y", "name": "X", "palette": ["#FFFFFF"], "intensity": 7 }""");
        Assert.Equal(1, t.Intensity);
    }
}
