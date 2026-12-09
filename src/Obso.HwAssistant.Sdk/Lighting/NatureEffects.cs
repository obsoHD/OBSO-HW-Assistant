using static Obso.HwAssistant.Sdk.Lighting.EffectKit;

namespace Obso.HwAssistant.Sdk.Lighting;

// Nature effects. Strip convention: LED 0 is the bottom / start, the last LED the top / end.

/// <summary>Flames: noise-driven heat, hottest at the base, mapped through the palette (dark → hot).</summary>
public sealed class FireEffect : ILightingEffect
{
    public string Id => "fire";
    public EffectCategory Category => EffectCategory.Nature;
    public string Name => "Fire";
    public string Description => "Flickering flames rising from the bottom of each device. Palette runs from embers to the hottest colour.";
    public string IntensityMeaning => "Flame height";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double t = f.Time * Rate(f.Speed);
        double height = 0.35 + 0.65 * f.Intensity;
        int n = leds.Length;
        for (int i = 0; i < n; i++)
        {
            double y = n == 1 ? 0 : (double)i / (n - 1);
            double turbulence = Fbm(i * 0.45 - t * 0.6, t * 2.2);
            double heat = turbulence * 1.25 * (1.1 - y / height) + (y < 0.12 ? 0.15 : 0);
            heat += (Noise(t * 7, i) - 0.5) * 0.15; // fast flicker
            leds[i] = Effects.Gradient(f.Palette, Math.Clamp(heat, 0, 1), wrap: false).Scale(f.Brightness);
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double t = f.Time * Rate(f.Speed);
        double height = 0.35 + 0.65 * f.Intensity;
        for (int i = 0; i < leds.Length; i++)
        {
            ref readonly var p = ref points[i];
            // Flames rise from the bottom of each device; along a strip from its first LED.
            double y = p.Shape is LayoutShape.Strip or LayoutShape.Point ? p.T : 1 - p.V;
            double turbulence = Fbm(p.X * 16 - t * 0.6, y * 3 - t * 2.2);
            double heat = turbulence * 1.25 * (1.1 - y / height) + (y < 0.12 ? 0.15 : 0);
            heat += (Noise(t * 7, p.Index) - 0.5) * 0.15;
            leds[i] = Effects.Gradient(f.Palette, Math.Clamp(heat, 0, 1), wrap: false).Scale(f.Brightness);
        }
    }
}

/// <summary>A candle or fireplace glow: warm, mostly steady, with irregular flickers and dips.</summary>
public sealed class CandleEffect : ILightingEffect
{
    public string Id => "candle";
    public EffectCategory Category => EffectCategory.Ambient;
    public string Name => "Candle";
    public string Description => "Warm, irregular flicker like a candle or a fireplace glow.";
    public string IntensityMeaning => "Flicker strength";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double t = f.Time * Rate(f.Speed);
        double strength = 0.15 + 0.6 * f.Intensity;
        double global = Noise(t * 5.3) * 0.6 + Noise(t * 13.1, 1) * 0.4;
        double dip = Smooth(0.0, 0.18, Noise(t * 0.9, 2)); // now and then the flame almost goes out
        for (int i = 0; i < leds.Length; i++)
        {
            double local = Noise(t * 9 + i * 0.7, 3);
            double level = 1 - strength * (0.7 * global + 0.3 * local);
            level = Math.Clamp(level * (0.55 + 0.45 * dip), 0, 1);
            // Mostly the warm middle of the palette; dips go darker and redder, never pale
            var c = Effects.Gradient(f.Palette, 0.3 + 0.55 * level, wrap: false);
            leds[i] = c.Scale(f.Brightness * (0.3 + 0.7 * level));
        }
    }
}

/// <summary>A storm: dim drifting clouds (first colour) and bursts of lightning (last colour) with afterglow.</summary>
public sealed class LightningEffect : ILightingEffect
{
    public string Id => "lightning";
    public EffectCategory Category => EffectCategory.Nature;
    public string Name => "Lightning";
    public string Description => "Dark storm clouds with sudden multi-flash strikes. First colour is the sky, last colour the bolt.";
    public string IntensityMeaning => "How often it strikes";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double slot = 2.6 / Rate(f.Speed);
        double chance = 0.15 + 0.8 * f.Intensity;
        var sky = f.Palette[0];
        var bolt = f.Palette[^1];
        int n = leds.Length;
        for (int i = 0; i < n; i++)
        {
            double cloud = 0.3 + 0.5 * Noise(i * 0.15 + f.Time * 0.2, f.Time * 0.05);
            leds[i] = sky.Scale(cloud * f.Brightness);
        }
        long now = (long)Math.Floor(f.Time / slot);
        for (long s = now - 1; s <= now; s++)
        {
            int si = (int)s;
            if (Rand(si, 1) >= chance) continue;
            double start = s * slot + Rand(si, 2) * slot * 0.6;
            int flashes = 1 + (int)(Rand(si, 3) * 3.5);
            double center = Rand(si, 4), width = 0.25 + 0.75 * Rand(si, 5);
            double light = 0;
            for (int k = 0; k < flashes; k++)
            {
                double tk = start + k * (0.07 + 0.08 * Rand(si, 10 + k));
                double age = f.Time - tk;
                // a sharp flash, then a slower afterglow lighting up the clouds
                if (age >= 0) light = Math.Max(light, (k == 0 ? 1 : 0.75) * (0.7 * Math.Exp(-age / 0.12) + 0.3 * Math.Exp(-age / 0.6)));
            }
            if (light < 0.01) continue;
            for (int i = 0; i < n; i++)
            {
                double x = n == 1 ? 0.5 : (double)i / (n - 1);
                double reach = Smooth(width, width * 0.6, Math.Abs(x - center) * 2);
                leds[i] = Max(leds[i], bolt.Scale(light * (0.25 + 0.75 * reach) * f.Brightness));
            }
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    /// <summary>
    /// Strips storm exactly as before. Elsewhere the clouds drift in 2-D and each strike is a jagged
    /// bolt running down the canvas at its own spot, lighting the sky around it.
    /// </summary>
    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length || IsLinear(points)) { Render(frame, leds); return; }
        var f = frame;
        double slot = 2.6 / Rate(f.Speed);
        double chance = 0.15 + 0.8 * f.Intensity;
        var sky = f.Palette[0];
        var bolt = f.Palette[^1];
        int n = leds.Length;
        for (int i = 0; i < n; i++)
        {
            double cloud = 0.3 + 0.5 * Noise(points[i].X * 6 + f.Time * 0.2, points[i].Y * 4 + f.Time * 0.05);
            leds[i] = sky.Scale(cloud * f.Brightness);
        }
        long now = (long)Math.Floor(f.Time / slot);
        for (long s = now - 1; s <= now; s++)
        {
            int si = (int)s;
            if (Rand(si, 1) >= chance) continue;
            double start = s * slot + Rand(si, 2) * slot * 0.6;
            int flashes = 1 + (int)(Rand(si, 3) * 3.5);
            double center = 0.1 + 0.8 * Rand(si, 4), width = 0.25 + 0.75 * Rand(si, 5);
            double light = 0;
            for (int k = 0; k < flashes; k++)
            {
                double tk = start + k * (0.07 + 0.08 * Rand(si, 10 + k));
                double age = f.Time - tk;
                if (age >= 0) light = Math.Max(light, (k == 0 ? 1 : 0.75) * (0.7 * Math.Exp(-age / 0.12) + 0.3 * Math.Exp(-age / 0.6)));
            }
            if (light < 0.01) continue;
            for (int i = 0; i < n; i++)
            {
                double x = points[i].X;
                double reach = Smooth(width, width * 0.6, Math.Abs(x - center) * 2);
                double jag = center + 0.05 * (Noise(points[i].Y * 10, si) * 2 - 1); // the bolt zig-zags as it falls
                double core = Glow(x - jag, 0.03);
                double level = Math.Min(1, 0.8 * (0.25 + 0.75 * reach) + core);
                leds[i] = Max(leds[i], bolt.Scale(light * level * f.Brightness));
            }
        }
    }
}

/// <summary>Raindrops falling from the end of the strip to the start, each with a fading trail.</summary>
public sealed class RainEffect : ILightingEffect
{
    public string Id => "rain";
    public EffectCategory Category => EffectCategory.Nature;
    public string Name => "Rain";
    public string Description => "Drops fall down the key columns (or along a strip) with fading trails and splash at the bottom. First colour is the background, the rest are drops.";
    public string IntensityMeaning => "Rain density";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        var background = f.Palette.Count > 1 ? f.Palette[0].Scale(0.08 * f.Brightness) : Rgb.Black;
        leds.Fill(background);
        int drops = 2 + (int)(f.Intensity * 14);
        double rate = Rate(f.Speed);
        double tail = Math.Max(2, n * 0.18);
        for (int k = 0; k < drops; k++)
        {
            double period = (1.2 + Rand(k, 1)) / rate;
            double u = f.Time / period + Rand(k, 2);
            int cycle = (int)Math.Floor(u);
            double fall = (u - cycle) / 0.7; // falls during 70 % of its cycle
            if (fall >= 1) continue;
            double head = (n - 1 + tail) * (1 - fall) - tail * 0.5;
            var color = f.Palette.Count > 1 ? f.Palette[1 + (int)(Hash(k, cycle) % (uint)(f.Palette.Count - 1))] : f.Palette[0];
            for (int i = Math.Max(0, (int)head); i < n && i <= head + tail; i++)
            {
                double d = i - head;
                double b = d < 0 ? 0 : Math.Exp(-d / (tail * 0.35));
                leds[i] = Max(leds[i], color.Scale(b * f.Brightness));
            }
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    /// <summary>Key columns, one per 19.05 mm of canvas at real size.</summary>
    const double ColumnsPerUnit = LightingCanvas.MmPerUnit / LedLayout.KeyPitchMm;
    const double Tail = 0.35;      // trail length, in zone heights
    const int StreamsPerColumn = 2;

    /// <summary>
    /// Strips rain exactly as before. On keyboards, fans and grids drops fall down each column of
    /// keys from the top of the device and splash at the bottom row.
    /// </summary>
    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length || IsLinear(points)) { Render(frame, leds); return; }
        var f = frame;
        var background = f.Palette.Count > 1 ? f.Palette[0].Scale(0.08 * f.Brightness) : Rgb.Black;
        double rate = Rate(f.Speed), density = 0.15 + 0.55 * f.Intensity;
        for (int i = 0; i < leds.Length; i++)
        {
            int col = Floor(points[i].X * ColumnsPerUnit);
            double y = points[i].V; // 0 top .. 1 bottom
            var c = background;
            for (int dc = -1; dc <= 1; dc++)
                for (int k = 0; k < StreamsPerColumn; k++)
                    c = Max(c, Drop(f, col + dc, k, y, dc != 0, rate, density));
            leds[i] = c;
        }
    }

    /// <summary>One stream's light at height y of its column, or of a neighbouring column (splash only).</summary>
    static Rgb Drop(in EffectFrame f, int col, int k, double y, bool neighbour, double rate, double density)
    {
        double period = (1.2 + Rand(col, k, 1)) / rate;
        double u = f.Time / period + Rand(col, k, 2);
        int cycle = Floor(u);
        double phase = u - cycle;
        if (Rand(col, cycle, 3 + 16 * k) >= density) return Rgb.Black;
        int colors = f.Palette.Count;
        var color = colors > 1 ? f.Palette[1 + (int)(Hash(col, k, cycle) % (uint)(colors - 1))] : f.Palette[0];
        double light = 0;
        if (phase < 0.7 && !neighbour)
        {
            double head = -Tail * 0.5 + (1 + Tail * 0.5) * (phase / 0.7);
            double d = head - y; // the trail is above the head
            if (d >= 0 && d <= Tail) light = Math.Exp(-d / (Tail * 0.35));
        }
        else if (phase >= 0.7 && phase < 0.85)
        {
            double age = (phase - 0.7) / 0.15;
            double low = Smooth(0.7, 1, y); // the bottom row
            light = (1 - age) * low * (neighbour ? 0.6 * Smooth(0, 0.4, age) : 0.8);
        }
        return light > 0 ? color.Scale(light * f.Brightness) : Rgb.Black;
    }
}

/// <summary>Gentle overlapping waves with bright crests, inspired by sea surface light.</summary>
public sealed class OceanEffect : ILightingEffect
{
    public string Id => "ocean";
    public EffectCategory Category => EffectCategory.Nature;
    public string Name => "Ocean";
    public string Description => "Layered waves rolling along the strip, with light catching the crests. Palette runs from deep water to foam.";
    public string IntensityMeaning => "Wave height";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double t = f.Time * Rate(f.Speed);
        for (int i = 0; i < leds.Length; i++)
        {
            double x = i * 0.12;
            double v = 0.5
                + 0.22 * Math.Sin(x * 1.3 + t * 0.9)
                + 0.15 * Math.Sin(x * 2.7 - t * 1.4 + 1.7)
                + 0.10 * Math.Sin(x * 5.1 + t * 2.3 + 4.1);
            v = 0.5 + (v - 0.5) * (0.6 + 0.8 * f.Intensity);
            double crest = Smooth(0.78, 0.95, v) * 0.6;
            var c = Effects.Gradient(f.Palette, Math.Clamp(v - crest * 0.2, 0, 1), wrap: false);
            leds[i] = Add(c, f.Palette[^1].Scale(crest)).Scale(f.Brightness);
        }
    }
}

/// <summary>Slow curtains of light drifting and folding, like the northern lights.</summary>
public sealed class AuroraEffect : ILightingEffect
{
    public string Id => "aurora";
    public EffectCategory Category => EffectCategory.Ambient;
    public string Name => "Aurora";
    public string Description => "Soft curtains of colour drifting and folding, like the northern lights.";
    public string IntensityMeaning => "Curtain contrast";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double t = f.Time * Rate(f.Speed) * 0.35;
        for (int i = 0; i < leds.Length; i++)
        {
            double hue = Fbm(i * 0.06 + t * 0.4, t * 0.3);
            double curtain = Fbm(i * 0.12 - t * 0.7, t * 0.5, 9);
            double light = 1 - f.Intensity * 0.85 * (1 - Smooth(0.25, 0.75, curtain));
            leds[i] = Effects.Gradient(f.Palette, hue, wrap: true).Scale(light * f.Brightness);
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double t = f.Time * Rate(f.Speed) * 0.35;
        for (int i = 0; i < leds.Length; i++)
        {
            double x = points[i].X, y = points[i].Y;
            double hue = Fbm(x * 3 + t * 0.4, y * 1.2 + t * 0.3);
            double curtain = Fbm(x * 7 - t * 0.7, y * 0.9 + t * 0.5, 9);
            double light = 1 - f.Intensity * 0.85 * (1 - Smooth(0.25, 0.75, curtain));
            leds[i] = Effects.Gradient(f.Palette, hue, wrap: true).Scale(light * f.Brightness);
        }
    }
}

/// <summary>Stars that fade in and out at random, each in a palette colour.</summary>
public sealed class TwinkleEffect : ILightingEffect
{
    public string Id => "twinkle";
    public EffectCategory Category => EffectCategory.Ambient;
    public string Name => "Twinkle";
    public string Description => "Stars fade in and out at random, each in a palette colour.";
    public string IntensityMeaning => "How many stars";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double rate = Rate(f.Speed);
        double density = 0.1 + 0.8 * f.Intensity;
        for (int i = 0; i < leds.Length; i++) leds[i] = Star(f, i, rate, density);
    }

    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    /// <summary>
    /// Strips twinkle exactly as before. Elsewhere each star is seeded by where its LED is, so two
    /// fans or a fan and the keyboard no longer twinkle in step.
    /// </summary>
    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length || IsLinear(points)) { Render(frame, leds); return; }
        var f = frame;
        double rate = Rate(f.Speed);
        double density = 0.1 + 0.8 * f.Intensity;
        for (int i = 0; i < leds.Length; i++) leds[i] = Star(f, Seed(points[i]), rate, density);
    }

    static Rgb Star(in EffectFrame f, int seed, double rate, double density)
    {
        double period = (1.6 + 2.4 * Rand(seed, 1)) / rate;
        double u = f.Time / period + Rand(seed, 2);
        int cycle = (int)Math.Floor(u);
        double phase = u - cycle;
        if (Rand(seed, cycle, 3) >= density) return Rgb.Black;
        double level = Math.Pow(Math.Sin(Math.PI * phase), 2);
        return Pick(f.Palette, Hash(seed, cycle)).Scale(level * f.Brightness);
    }
}

/// <summary>Night to day and back: the palette rises through the strip, bottom first.</summary>
public sealed class SunriseEffect : ILightingEffect
{
    public string Id => "sunrise";
    public EffectCategory Category => EffectCategory.Ambient;
    public string Name => "Sunrise";
    public string Description => "Slowly moves from night to day and back, light rising from the start of the strip. Palette: night → dawn → day.";
    public string IntensityMeaning => "Glow spread";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double cycle = f.Time * Effects.Hz(f.Speed) * 0.05; // minutes at low speed, seconds at high
        double u = cycle - Math.Floor(cycle);
        double day = u < 0.5 ? u * 2 : 2 - u * 2; // ping-pong 0 → 1 → 0
        day = day * day * (3 - 2 * day);
        int n = leds.Length;
        for (int i = 0; i < n; i++)
        {
            double y = n == 1 ? 0 : (double)i / (n - 1);
            double local = Math.Clamp(day * 1.35 - y * (0.15 + 0.35 * (1 - f.Intensity)), 0, 1);
            leds[i] = Effects.Gradient(f.Palette, local, wrap: false).Scale(f.Brightness * (0.15 + 0.85 * Math.Pow(local, 0.7)));
        }
    }
}

/// <summary>Blobs that drift, merge and split, like a lava lamp.</summary>
public sealed class LavaEffect : ILightingEffect
{
    public string Id => "lava";
    public EffectCategory Category => EffectCategory.Ambient;
    public string Name => "Lava lamp";
    public string Description => "Blobs drift, merge and split. First colour is the liquid, the rest are the blobs.";
    public string IntensityMeaning => "Number of blobs";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double t = f.Time * Rate(f.Speed) * 0.25;
        int blobs = 2 + (int)(f.Intensity * 5);
        int n = leds.Length;
        var liquid = f.Palette[0].Scale(0.25 * f.Brightness);
        for (int i = 0; i < n; i++)
        {
            double x = n == 1 ? 0.5 : (double)i / (n - 1);
            double field = 0;
            for (int k = 0; k < blobs; k++)
            {
                double c = 0.5 + 0.48 * Math.Sin(t * (0.6 + Rand(k, 1)) + Rand(k, 2) * 6.283);
                double r = 0.05 + 0.07 * Rand(k, 3);
                double d = x - c;
                field += r * r / (d * d + 0.0004);
            }
            double level = Smooth(0.7, 1.6, field);
            var blob = GradientFrom(f.Palette, f.Palette.Count > 1 ? 1 : 0, Math.Clamp(field / 6, 0, 1));
            leds[i] = Rgb.Lerp(liquid, blob.Scale(f.Brightness), level);
        }
    }
}
