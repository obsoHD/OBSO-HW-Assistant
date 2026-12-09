using static Obso.HwAssistant.Sdk.Lighting.EffectKit;

namespace Obso.HwAssistant.Sdk.Lighting;

// Moving canvas effects. Each draws at the LEDs' canvas positions; the 1-D drawing (strip previews)
// lays the strip out as a line, or as a ring for effects that turn around a centre.

/// <summary>A colour wheel around the middle of the canvas that turns, with an optional radar-like trail.</summary>
public sealed class SweepEffect : ILightingEffect
{
    public string Id => "sweep";
    public string Name => "Spectrum sweep";
    public string Description => "The palette wheels around the middle of your setup like a radar beam.";
    public string IntensityMeaning => "Beam trail (0 = plain colour wheel)";
    public EffectCategory Category => EffectCategory.Motion;
    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double rot = Rotation(f);
        for (int i = 0; i < leds.Length; i++) leds[i] = At(f, (double)i / Math.Max(1, leds.Length), rot);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double rot = Rotation(f);
        for (int i = 0; i < leds.Length; i++)
        {
            double dx = points[i].X - 0.5, dy = points[i].Y - 0.5;
            double angle = Math.Atan2(dx, -dy) / (2 * Math.PI); // turns, 0 = up, clockwise
            leds[i] = At(f, angle, rot);
        }
    }

    static double Rotation(in EffectFrame f) => Frac(f.Time * Effects.Hz(f.Speed) * 0.5);

    static Rgb At(in EffectFrame f, double angle, double rot)
    {
        double a = Frac(angle - rot); // just behind the beam ≈ 1, about to be swept ≈ 0
        double light = 1 - Math.Clamp(f.Intensity, 0, 1) * 0.92 * (1 - a * a);
        return Effects.Gradient(f.Palette, a, wrap: true).Scale(light * f.Brightness);
    }
}

/// <summary>A rainbow around each device's centre: rings that flow outward, or spiral arms.</summary>
public sealed class RainbowSpiralEffect : ILightingEffect
{
    public string Id => "rainbow-spiral";
    public string Name => "Rainbow spiral";
    public string Description => "A rainbow spinning out from the centre of each device: rings at zero intensity, spiral arms as you raise it. Ignores the palette.";
    public string IntensityMeaning => "Spiral arms (0 = rings)";
    public EffectCategory Category => EffectCategory.Motion;
    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        double shift = Shift(f);
        int arms = Arms(f);
        for (int i = 0; i < n; i++)
        {
            double x = n == 1 ? 0 : 2.0 * i / (n - 1) - 1;
            leds[i] = Hsv(Math.Abs(x) * 1.2 + arms * (x < 0 ? 0.75 : 0.25) - shift, 1, f.Brightness);
        }
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double shift = Shift(f);
        int arms = Arms(f);
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Hsv(points[i].Radius * 1.2 + arms * points[i].Angle - shift, 1, f.Brightness);
    }

    static double Shift(in EffectFrame f) => Frac(f.Time * Effects.Hz(f.Speed) * 0.5);
    // A whole number of arms, so the colour meets itself again all the way round.
    static int Arms(in EffectFrame f) => (int)Math.Round(Math.Clamp(f.Intensity, 0, 1) * 3);
}

/// <summary>Curved arms of palette colour turning around each device's centre, like a pinwheel.</summary>
public sealed class SwirlEffect : ILightingEffect
{
    public string Id => "swirl";
    public string Name => "Swirl";
    public string Description => "Curved arms of colour turn around the centre of each device. Made for fans.";
    public string IntensityMeaning => "Number of arms";
    public EffectCategory Category => EffectCategory.Motion;
    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double rot = Rotation(f);
        int arms = Arms(f);
        for (int i = 0; i < leds.Length; i++) leds[i] = At(f, (double)i / Math.Max(1, leds.Length), 0.8, rot, arms);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double rot = Rotation(f);
        int arms = Arms(f);
        for (int i = 0; i < leds.Length; i++) leds[i] = At(f, points[i].Angle, points[i].Radius, rot, arms);
    }

    static double Rotation(in EffectFrame f) => Frac(f.Time * Effects.Hz(f.Speed) * 0.3);
    static int Arms(in EffectFrame f) => 2 + (int)(Math.Clamp(f.Intensity, 0, 1) * 4.99);

    static Rgb At(in EffectFrame f, double angle, double radius, double rot, int arms)
    {
        double u = angle + 0.35 * radius - rot; // arms curve as they go out
        double shape = 0.5 + 0.5 * Math.Cos(2 * Math.PI * arms * u);
        double light = 0.12 + 0.88 * shape * shape;
        return Effects.Gradient(f.Palette, u, wrap: true).Scale(light * f.Brightness);
    }
}

/// <summary>Rings that burst from the middle of the canvas at a steady beat and roll outward.</summary>
public sealed class ShockwaveEffect : ILightingEffect
{
    public string Id => "shockwave";
    public string Name => "Shockwave";
    public string Description => "Rings of light burst from the middle of your setup and roll outward across every device.";
    public string IntensityMeaning => "Ring thickness";
    public EffectCategory Category => EffectCategory.Motion;
    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    const double Life = 2.5;      // a ring lives this many ring intervals
    const double Reach = 0.85;    // radius it reaches, canvas units

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        leds.Fill(Rgb.Black);
        double u = f.Time * Effects.Hz(f.Speed) * 3, width = Width(f);
        int now = Floor(u);
        for (int born = now - 2; born <= now; born++)
        {
            double age = u - born;
            if (age < 0 || age > Life) continue;
            double radius = age / Life * Reach, fade = Math.Pow(1 - age / Life, 1.2);
            var c = Pick(f.Palette, (uint)born);
            for (int i = 0; i < n; i++)
            {
                double d = n == 1 ? 0 : Math.Abs((double)i / (n - 1) - 0.5);
                double g = Glow(d - radius, width);
                if (g > 0) leds[i] = Max(leds[i], c.Scale(g * fade * f.Brightness));
            }
        }
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        leds.Fill(Rgb.Black);
        double u = f.Time * Effects.Hz(f.Speed) * 3, width = Width(f);
        int now = Floor(u);
        for (int born = now - 2; born <= now; born++)
        {
            double age = u - born;
            if (age < 0 || age > Life) continue;
            double radius = age / Life * Reach, fade = Math.Pow(1 - age / Life, 1.2);
            var c = Pick(f.Palette, (uint)born);
            for (int i = 0; i < leds.Length; i++)
            {
                double dx = points[i].X - 0.5, dy = points[i].Y - 0.5;
                double g = Glow(Math.Sqrt(dx * dx + dy * dy) - radius, width);
                if (g > 0) leds[i] = Max(leds[i], c.Scale(g * fade * f.Brightness));
            }
        }
    }

    static double Width(in EffectFrame f) => 0.015 + 0.06 * Math.Clamp(f.Intensity, 0, 1);
}

/// <summary>Each palette colour in turn sweeps across the canvas and paints over the one before.</summary>
public sealed class WipeEffect : ILightingEffect
{
    public string Id => "wipe";
    public string Name => "Colour wipe";
    public string Description => "Each palette colour in turn sweeps across your devices, painting over the one before.";
    public string IntensityMeaning => "Edge softness";
    public EffectCategory Category => EffectCategory.Motion;
    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        var (from, to, front, soft) = State(f);
        for (int i = 0; i < n; i++)
            leds[i] = At(from, to, front, soft, n == 1 ? 0.5 : (double)i / (n - 1)).Scale(f.Brightness);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        var (from, to, front, soft) = State(f);
        for (int i = 0; i < leds.Length; i++)
            leds[i] = At(from, to, front, soft, LightingCanvas.Along(points[i], f.Direction)).Scale(f.Brightness);
    }

    static Rgb At(Rgb from, Rgb to, double front, double soft, double x) =>
        Rgb.Lerp(to, from, Smooth(front - soft, front + soft, x)); // behind the front is painted

    static (Rgb From, Rgb To, double Front, double Soft) State(in EffectFrame f)
    {
        double u = f.Time * Effects.Hz(f.Speed) * 0.5;
        int k = Floor(u);
        double phase = u - k;
        double soft = 0.02 + 0.3 * Math.Clamp(f.Intensity, 0, 1);
        int n = f.Palette.Count;
        Rgb from, to;
        if (n == 1)
        {
            // One colour: paint it in, then wipe it back out to black.
            bool even = (k & 1) == 0;
            from = even ? Rgb.Black : f.Palette[0];
            to = even ? f.Palette[0] : Rgb.Black;
        }
        else
        {
            from = f.Palette[((k % n) + n) % n];
            to = f.Palette[(((k + 1) % n) + n) % n];
        }
        // The front crosses the whole canvas (corners included) in the first 75 % of the turn, then holds.
        double front = -0.25 - soft + (1.5 + 2 * soft) * Smooth(0, 0.75, phase);
        return (from, to, front, soft);
    }
}

/// <summary>Stars on three layers drifting past in one direction, nearer layers faster and brighter.</summary>
public sealed class StarfieldEffect : ILightingEffect
{
    public string Id => "starfield";
    public string Name => "Starfield";
    public string Description => "Stars drift past at three depths; near ones move faster and shine brighter.";
    public string IntensityMeaning => "How many stars";
    public EffectCategory Category => EffectCategory.Motion;
    public EffectSpace Space => EffectSpace.Canvas;

    // Far to near: drift speed (canvas units per second at 1x), brightness, star cell size.
    const int Layers = 3;
    static double LayerSpeed(int l) => l switch { 0 => 0.03, 1 => 0.07, _ => 0.15 };
    static double LayerLight(int l) => l switch { 0 => 0.35, 1 => 0.65, _ => 1 };
    static double LayerCell(int l) => l switch { 0 => 0.03, 1 => 0.04, _ => 0.05 };

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        for (int i = 0; i < leds.Length; i++) leds[i] = At(f, i * LedLayout.StripPitchMm / LightingCanvas.MmPerUnit, 0.5);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        for (int i = 0; i < leds.Length; i++)
            leds[i] = At(f, LightingCanvas.Along(points[i], f.Direction), LightingCanvas.Across(points[i], f.Direction));
    }

    static Rgb At(in EffectFrame f, double a, double b)
    {
        double rate = Rate(f.Speed), density = 0.15 + 0.6 * Math.Clamp(f.Intensity, 0, 1);
        var best = Rgb.Black;
        for (int l = 0; l < Layers; l++)
        {
            double cell = LayerCell(l);
            // Stars sit still in a frame that slides along the direction of travel.
            double ax = (a - f.Time * rate * LayerSpeed(l)) / cell, by = b / cell;
            int ix = Floor(ax), iy = Floor(by), seed = 101 * l + 7;
            for (int cx = ix - 1; cx <= ix + 1; cx++)
                for (int cy = iy - 1; cy <= iy + 1; cy++)
                {
                    if (Rand(cx, cy, seed) >= density) continue;
                    double sx = cx + 0.15 + 0.7 * Rand(cx, cy, seed + 1), sy = cy + 0.15 + 0.7 * Rand(cx, cy, seed + 2);
                    double dx = ax - sx, dy = by - sy;
                    double g = Glow(Math.Sqrt(dx * dx + dy * dy), 0.7);
                    if (g <= 0) continue;
                    double twinkle = 0.75 + 0.25 * Math.Sin(f.Time * (1.5 + 3 * Rand(cx, cy, seed + 3)) + 6.283 * Rand(cx, cy, seed + 4));
                    best = Max(best, Pick(f.Palette, Hash(cx, cy, seed)).Scale(g * LayerLight(l) * twinkle * f.Brightness));
                }
        }
        return best;
    }
}

/// <summary>Streams falling down the key columns with bright heads and flickering trails.</summary>
public sealed class MatrixEffect : ILightingEffect
{
    public string Id => "matrix";
    public string Name => "Digital rain";
    public string Description => "Streams of code fall down the key columns: bright heads, flickering trails. Palette runs from the tail to the head.";
    public string IntensityMeaning => "Stream density";
    public EffectCategory Category => EffectCategory.Motion;
    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false, "Tail to head colours");

    /// <summary>Columns per canvas unit: one key column (19.05 mm) at real size.</summary>
    const double ColumnsPerUnit = LightingCanvas.MmPerUnit / LedLayout.KeyPitchMm;

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        for (int i = 0; i < n; i++) leds[i] = At(f, 0, n == 1 ? 0.5 : 1 - (double)i / (n - 1), i);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        for (int i = 0; i < leds.Length; i++)
        {
            ref readonly var p = ref points[i];
            // Strips fall from their last LED to their first; everything else down its own columns.
            leds[i] = p.Shape is LayoutShape.Strip or LayoutShape.Point
                ? At(f, 0, 1 - p.T, p.Index)
                : At(f, Floor(p.X * ColumnsPerUnit), p.V, Seed(p));
        }
    }

    /// <summary>One LED of a stream: column picks the stream, y is 0 at the top of the zone and 1 at the bottom, seed drives the flicker.</summary>
    static Rgb At(in EffectFrame f, int column, double y, int seed)
    {
        double rate = (0.35 + 0.5 * Rand(column, 1)) * Rate(f.Speed); // zone heights per second
        double trail = 0.35 + 0.45 * Rand(column, 2);
        double total = 1 + trail + 0.2 + Rand(column, 3); // fall, trail leaving, then a gap
        double u = f.Time * rate + Rand(column, 4) * total;
        int cycle = Floor(u / total);
        double head = u - cycle * total;
        if (Rand(column, cycle, 5) >= 0.3 + 0.65 * Math.Clamp(f.Intensity, 0, 1)) return Rgb.Black;
        double d = head - y;
        if (d < 0 || d > trail) return Rgb.Black;
        double k = 1 - d / trail; // 1 at the head
        double flicker = k > 0.92 ? 1 : 0.65 + 0.35 * Rand(seed, Floor(f.Time * 14));
        return Effects.Gradient(f.Palette, k, wrap: false).Scale(Math.Pow(k, 1.6) * flicker * f.Brightness);
    }
}
