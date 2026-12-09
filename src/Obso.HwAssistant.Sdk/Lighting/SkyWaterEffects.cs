using static Obso.HwAssistant.Sdk.Lighting.EffectKit;

namespace Obso.HwAssistant.Sdk.Lighting;

// Nature canvas effects: meteors, a rain-struck pond and fireflies. The 1-D drawing (strip previews)
// lays the strip out as a line from left to right.

/// <summary>Short-lived diagonal streaks with white-hot heads, crossing the canvas at random lanes.</summary>
public sealed class MeteorEffect : ILightingEffect
{
    public string Id => "meteors";
    public string Name => "Meteor shower";
    public string Description => "Streaks of light shoot diagonally across your setup and burn out. First colour is the night sky.";
    public string IntensityMeaning => "Meteors at once";
    public EffectCategory Category => EffectCategory.Nature;
    public EffectSpace Space => EffectSpace.Canvas;

    /// <summary>Meteors fall: they travel this many degrees below the chosen direction.</summary>
    const double Tilt = 30;
    static readonly Rgb White = new(255, 255, 255);

    public void Render(in EffectFrame frame, Span<Rgb> leds) => Draw(frame, default, leds, positional: false);

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        Draw(frame, points, leds, positional: true);
    }

    static void Draw(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds, bool positional)
    {
        var f = frame;
        int n = leds.Length, colors = f.Palette.Count;
        leds.Fill(colors > 1 ? f.Palette[0].Scale(0.06 * f.Brightness) : Rgb.Black);
        double rate = Rate(f.Speed);
        double slot = 0.8 / rate / (0.4 + 1.6 * Math.Clamp(f.Intensity, 0, 1));
        double life = 0.9 / rate;
        double angle = f.Direction - Tilt;
        int now = Floor(f.Time / slot);
        int back = (int)Math.Ceiling(life / slot);
        for (int s = now - back; s <= now; s++)
        {
            double age = f.Time - (s * slot + Rand(s, 1) * slot);
            if (age < 0 || age > life) continue;
            double u = age / life;
            double head = -0.15 + 1.4 * u, lane = 0.05 + 0.9 * Rand(s, 2), length = 0.12 + 0.18 * Rand(s, 3);
            double fade = u > 0.7 ? 1 - (u - 0.7) / 0.3 : 1; // burns out near the end
            var c = colors > 1 ? f.Palette[1 + (int)(Hash(s, 4) % (uint)(colors - 1))] : f.Palette[0];
            for (int i = 0; i < n; i++)
            {
                double a = positional ? LightingCanvas.Along(points[i], angle) : n == 1 ? 0.5 : (double)i / (n - 1);
                double d = head - a;
                if (d < 0 || d > length) continue;
                double side = positional ? Glow(LightingCanvas.Across(points[i], angle) - lane, 0.03) : 1;
                if (side <= 0) continue;
                double k = 1 - d / length;
                leds[i] = Max(leds[i], Rgb.Lerp(c, White, 0.6 * k * k).Scale(k * k * side * fade * f.Brightness));
            }
        }
    }
}

/// <summary>Calm shimmering water; drops land and send out a few rings that add up where they cross.</summary>
public sealed class PondEffect : ILightingEffect
{
    public string Id => "pond";
    public string Name => "Pond";
    public string Description => "Raindrops land on calm water; their rings spread, cross and fade. First colour is the water.";
    public string IntensityMeaning => "How hard it rains";
    public EffectCategory Category => EffectCategory.Nature;
    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false, "Water, then the ring colours");

    const int Rings = 3;
    const double RingGap = 0.045, Spread = 0.4;
    static readonly Rgb White = new(255, 255, 255);

    public void Render(in EffectFrame frame, Span<Rgb> leds) => Draw(frame, default, leds, positional: false);

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        Draw(frame, points, leds, positional: true);
    }

    static void Draw(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds, bool positional)
    {
        var f = frame;
        int n = leds.Length, colors = f.Palette.Count;
        double rate = Rate(f.Speed), t = f.Time * rate;
        var water = f.Palette[0];
        for (int i = 0; i < n; i++)
        {
            var (x, y) = Position(points, i, n, positional);
            double shimmer = 0.22 + 0.12 * Noise(x * 9 + t * 0.3, y * 9 - t * 0.2, 11);
            leds[i] = water.Scale(shimmer * f.Brightness);
        }
        double slot = 0.9 / rate / (0.4 + 1.6 * Math.Clamp(f.Intensity, 0, 1));
        double life = 2.2 / rate;
        int now = Floor(f.Time / slot);
        int back = (int)Math.Ceiling(life / slot);
        for (int s = now - back; s <= now; s++)
        {
            double age = f.Time - (s * slot + Rand(s, 1) * slot);
            if (age < 0 || age > life) continue;
            double u = age / life, fade = Math.Pow(1 - u, 1.3);
            double ox = 0.1 + 0.8 * Rand(s, 2), oy = positional ? 0.1 + 0.8 * Rand(s, 3) : 0.5;
            double splash = Math.Exp(-age * rate / 0.15);
            var c = colors > 1 ? f.Palette[1 + (int)(Hash(s, 4) % (uint)(colors - 1))] : Rgb.Lerp(water, White, 0.45);
            for (int i = 0; i < n; i++)
            {
                var (x, y) = Position(points, i, n, positional);
                double dx = x - ox, dy = y - oy, d = Math.Sqrt(dx * dx + dy * dy);
                double g = Glow(d, 0.03) * splash;
                for (int r = 0; r < Rings; r++)
                {
                    double radius = u * Spread - r * RingGap;
                    if (radius > 0) g += Glow(d - radius, 0.022) * (1 - 0.32 * r) * fade;
                }
                if (g > 0.004) leds[i] = Add(leds[i], c.Scale(Math.Min(1, g) * 0.8 * f.Brightness));
            }
        }
    }

    static (double X, double Y) Position(ReadOnlySpan<LedPoint> points, int i, int n, bool positional) =>
        positional ? (points[i].X, points[i].Y) : (n == 1 ? 0.5 : (double)i / (n - 1), 0.5);
}

/// <summary>Soft lights that wander within their patch of the canvas and blink on and off.</summary>
public sealed class FirefliesEffect : ILightingEffect
{
    public string Id => "fireflies";
    public string Name => "Fireflies";
    public string Description => "Soft lights wander slowly and blink on and off, like fireflies at dusk.";
    public string IntensityMeaning => "How many fireflies";
    public EffectCategory Category => EffectCategory.Nature;
    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    /// <summary>Each firefly lives in its own square of the canvas this big, so they are spread evenly over every device.</summary>
    const double Cell = 0.07;

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        for (int i = 0; i < leds.Length; i++) leds[i] = At(f, i * LedLayout.StripPitchMm / LightingCanvas.MmPerUnit, 0, flat: true);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        for (int i = 0; i < leds.Length; i++) leds[i] = At(f, points[i].X, points[i].Y, flat: false);
    }

    static Rgb At(in EffectFrame f, double x, double y, bool flat)
    {
        double t = f.Time * Rate(f.Speed), density = 0.2 + 0.7 * Math.Clamp(f.Intensity, 0, 1);
        double ax = x / Cell, ay = flat ? 0.5 : y / Cell;
        int ix = Floor(ax), iy = Floor(ay);
        var best = Rgb.Black;
        for (int cx = ix - 1; cx <= ix + 1; cx++)
            for (int cy = flat ? iy : iy - 1; cy <= (flat ? iy : iy + 1); cy++)
            {
                if (Rand(cx, cy, 31) >= density) continue;
                double blinkRate = 0.35 * (0.7 + 0.6 * Rand(cx, cy, 34));
                double phase = Frac(t * blinkRate + Rand(cx, cy, 35));
                double on = Smooth(0, 0.12, phase) * (1 - Smooth(0.3, 0.55, phase)); // lit about 40 % of the time
                if (on <= 0) continue;
                // Wanders within its own square, so the 3 × 3 neighbourhood always finds it.
                double fx = cx + 0.5 + 0.45 * (Noise(t * 0.25 + 10 * Rand(cx, cy, 32), cx * 7 + cy) * 2 - 1);
                double fy = flat ? ay : cy + 0.5 + 0.45 * (Noise(t * 0.25 + 10 * Rand(cx, cy, 33), cx * 7 + cy + 3) * 2 - 1);
                double dx = ax - fx, dy = ay - fy;
                double g = Glow(Math.Sqrt(dx * dx + dy * dy), 0.75);
                if (g > 0) best = Max(best, Pick(f.Palette, Hash(cx, cy, 36)).Scale(g * on * f.Brightness));
            }
        return best;
    }
}
