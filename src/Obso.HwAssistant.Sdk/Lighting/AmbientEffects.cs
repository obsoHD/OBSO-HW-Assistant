using static Obso.HwAssistant.Sdk.Lighting.EffectKit;

namespace Obso.HwAssistant.Sdk.Lighting;

// Calm canvas effects. Each draws at the LEDs' canvas positions; the 1-D drawing (strip previews)
// lays the strip out as a line from left to right.

/// <summary>The palette laid out as one smooth gradient across the canvas, at any angle. Still.</summary>
public sealed class GradientEffect : ILightingEffect
{
    public string Id => "gradient";
    public string Name => "Gradient";
    public string Description => "The palette as one smooth gradient across all your devices, at any angle.";
    public EffectCategory Category => EffectCategory.Ambient;
    public EffectSpace Space => EffectSpace.Canvas;
    public bool IsStill => true;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: true, "Colours from start to end");

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        for (int i = 0; i < n; i++)
            leds[i] = Effects.Gradient(f.Palette, n == 1 ? 0 : (double)i / (n - 1), wrap: false).Scale(f.Brightness);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Effects.Gradient(f.Palette, LightingCanvas.Along(points[i], f.Direction), wrap: false).Scale(f.Brightness);
    }
}

/// <summary>Bands of solid colour across the canvas, one palette colour each, with soft or hard edges. Still.</summary>
public sealed class ZonesEffect : ILightingEffect
{
    public string Id => "zones";
    public string Name => "Colour zones";
    public string Description => "Splits your setup into bands, one palette colour each, from left to right or at any angle.";
    public string IntensityMeaning => "Edge blend";
    public EffectCategory Category => EffectCategory.Ambient;
    public EffectSpace Space => EffectSpace.Canvas;
    public bool IsStill => true;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: true, "One colour per band");

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        for (int i = 0; i < n; i++)
            leds[i] = Band(f.Palette, n == 1 ? 0 : (double)i / (n - 1), f.Intensity).Scale(f.Brightness);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Band(f.Palette, LightingCanvas.Along(points[i], f.Direction), f.Intensity).Scale(f.Brightness);
    }

    /// <summary>Colour of band position t (0..1): plateaus of each colour, blended over <paramref name="blend"/> of a band at the edges.</summary>
    static Rgb Band(IReadOnlyList<Rgb> palette, double t, double blend)
    {
        int n = palette.Count;
        if (n == 1) return palette[0];
        double s = Math.Clamp(t, 0, 1) * n - 0.5; // band centres sit on whole numbers
        int i = Floor(s);
        double fr = s - i;
        double soft = Math.Clamp(blend, 0, 1) * 0.9;
        double mix = soft <= 0.001 ? (fr >= 0.5 ? 1 : 0) : Smooth(0.5 - soft / 2, 0.5 + soft / 2, fr);
        return Rgb.Lerp(palette[Math.Clamp(i, 0, n - 1)], palette[Math.Clamp(i + 1, 0, n - 1)], mix);
    }
}

/// <summary>The palette gradient breathing in and out while it drifts slowly across the canvas.</summary>
public sealed class BreathingGradientEffect : ILightingEffect
{
    public string Id => "breathing-gradient";
    public string Name => "Breathing gradient";
    public string Description => "The palette gradient breathes in and out while drifting slowly across your devices.";
    public string IntensityMeaning => "Breath depth";
    public EffectCategory Category => EffectCategory.Ambient;
    public EffectSpace Space => EffectSpace.Canvas;

    const double Wavelength = 0.9;

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        var (level, drift) = State(f);
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Effects.Gradient(f.Palette, (double)i / Math.Max(1, leds.Length) - drift, wrap: true).Scale(level * f.Brightness);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        var (level, drift) = State(f);
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Effects.Gradient(f.Palette, LightingCanvas.Along(points[i], f.Direction) / Wavelength - drift, wrap: true).Scale(level * f.Brightness);
    }

    static (double Level, double Drift) State(in EffectFrame f)
    {
        double hz = Effects.Hz(f.Speed);
        double cycles = Frac(f.Time * hz);
        double breath = 0.5 - 0.5 * Math.Cos(2 * Math.PI * cycles); // 0 → 1 → 0
        double depth = 0.25 + 0.7 * Math.Clamp(f.Intensity, 0, 1);
        return (1 - depth * (1 - breath), Frac(f.Time * hz * 0.08));
    }
}

/// <summary>Domain-warped 2D value noise drifting in one direction: soft, curling clouds of palette colour.</summary>
public sealed class FlowEffect : ILightingEffect
{
    public string Id => "flow";
    public string Name => "Noise flow";
    public string Description => "Smooth clouds of colour drift and curl across your devices, like ink in water.";
    public string IntensityMeaning => "Pattern scale";
    public EffectCategory Category => EffectCategory.Ambient;
    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double t = f.Time * Rate(f.Speed) * 0.3;
        double scale = 2.5 + 9 * Math.Clamp(f.Intensity, 0, 1);
        for (int i = 0; i < leds.Length; i++)
            leds[i] = At(f, i * 0.02, 0.5, t, scale);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double t = f.Time * Rate(f.Speed) * 0.3;
        double scale = 2.5 + 9 * Math.Clamp(f.Intensity, 0, 1);
        for (int i = 0; i < leds.Length; i++)
            leds[i] = At(f, LightingCanvas.Along(points[i], f.Direction), LightingCanvas.Across(points[i], f.Direction), t, scale);
    }

    static Rgb At(in EffectFrame f, double a, double b, double t, double scale)
    {
        double x = a * scale, y = b * scale;
        double warp = Noise(x * 0.5 + t * 0.4, y * 0.5 - t * 0.3, 5);
        double v = Fbm(x - t + warp * 1.8, y + warp * 1.2, 3);
        return Effects.Gradient(f.Palette, (v - 0.5) * 2.2 + 0.5 + t * 0.05, wrap: true).Scale(f.Brightness);
    }
}

/// <summary>A steady base colour with short bright glints at random LEDs.</summary>
public sealed class SparkleEffect : ILightingEffect
{
    public string Id => "sparkle";
    public string Name => "Sparkle";
    public string Description => "A steady base colour with bright sparks glinting across it. First colour is the base, the rest are sparks.";
    public string IntensityMeaning => "Sparkle amount";
    public EffectCategory Category => EffectCategory.Ambient;
    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false, "Base colour, then the spark colours");

    static readonly Rgb White = new(255, 255, 255);

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double slot = 0.6 / Rate(f.Speed), chance = 0.03 + 0.3 * Math.Clamp(f.Intensity, 0, 1);
        for (int i = 0; i < leds.Length; i++) leds[i] = At(f, i, slot, chance);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double slot = 0.6 / Rate(f.Speed), chance = 0.03 + 0.3 * Math.Clamp(f.Intensity, 0, 1);
        for (int i = 0; i < leds.Length; i++) leds[i] = At(f, Seed(points[i]), slot, chance);
    }

    static Rgb At(in EffectFrame f, int seed, double slot, double chance)
    {
        var pal = f.Palette;
        var baseColor = pal[0].Scale(0.55);
        double u = f.Time / slot + Rand(seed, 1);
        int cycle = Floor(u);
        double phase = u - cycle;
        if (Rand(seed, cycle, 2) >= chance) return baseColor.Scale(f.Brightness);
        double glint = Math.Exp(-phase * 5) * Smooth(0, 0.04, phase);
        var spark = pal.Count > 1 ? pal[1 + (int)(Hash(seed, cycle) % (uint)(pal.Count - 1))] : Rgb.Lerp(pal[0], White, 0.75);
        return Rgb.Lerp(baseColor, spark, glint).Scale(f.Brightness);
    }
}
