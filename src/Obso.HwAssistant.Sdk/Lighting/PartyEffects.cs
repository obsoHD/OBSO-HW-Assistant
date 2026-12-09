using static Obso.HwAssistant.Sdk.Lighting.EffectKit;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// A disco floor: the strip is split into tiles that jump to a new palette colour on every beat,
/// with a soft attack and decay so it pulses rather than strobes.
/// </summary>
public sealed class DiscoEffect : ILightingEffect
{
    public string Id => "disco";
    public EffectCategory Category => EffectCategory.Party;
    public string Name => "Disco";
    public string Description => "A disco floor: tiles jump to a new colour on every beat and pulse with it.";
    public string IntensityMeaning => "Tile size";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double bpm = 70 + 110 * f.Speed; // 70 .. 180
        double beats = f.Time * bpm / 60;
        int beat = (int)Math.Floor(beats);
        double phase = beats - beat;
        double pulse = 0.45 + 0.55 * Math.Exp(-phase * 3.2); // kick on the beat, then decay
        int tile = 1 + (int)(f.Intensity * 7);
        for (int i = 0; i < leds.Length; i++)
        {
            int t = i / tile;
            uint h = Hash(t, beat);
            var c = Pick(f.Palette, h);
            double on = (h >> 8 & 7) == 0 ? 0.15 : 1; // a few tiles stay dark each beat
            leds[i] = c.Scale(pulse * on * f.Brightness);
        }
    }
}

/// <summary>Kernels that pop: a sudden bright flash that leaps up the strip and falls back.</summary>
public sealed class PopcornEffect : ILightingEffect
{
    public string Id => "popcorn";
    public EffectCategory Category => EffectCategory.Party;
    public string Name => "Popcorn";
    public string Description => "Kernels pop from the bottom with a flash, fly up and fall back down.";
    public string IntensityMeaning => "How much is popping";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        // Warm "pan" glow at the start of the strip
        for (int i = 0; i < n; i++)
            leds[i] = f.Palette[0].Scale(0.12 * f.Brightness * Math.Max(0, 1 - i / Math.Max(1.0, n * 0.25)));
        double rate = Rate(f.Speed);
        double slot = 0.35 / rate / (0.3 + 1.7 * f.Intensity);
        double flight = 1.3 / rate;
        int now = (int)Math.Floor(f.Time / slot);
        int back = (int)Math.Ceiling(flight / slot) + 1;
        for (int s = now - back; s <= now; s++)
        {
            double age = f.Time - (s * slot + Rand(s, 1) * slot);
            double life = flight * (0.6 + 0.4 * Rand(s, 2));
            if (age < 0 || age > life) continue;
            double u = age / life;
            double height = (0.35 + 0.65 * Rand(s, 3)) * 4 * u * (1 - u); // parabola: up, then down
            double pos = height * (n - 1);
            var c = f.Palette.Count > 1 ? f.Palette[1 + (int)(Hash(s, 4) % (uint)(f.Palette.Count - 1))] : f.Palette[0];
            double flash = 1 + 1.5 * Math.Exp(-age / 0.05); // the "pop"
            for (int i = 0; i < n; i++)
            {
                double g = Glow(i - pos, 1.1 + n * 0.015) * Math.Min(1, flash);
                if (g > 0) leds[i] = Max(leds[i], (flash > 1.6 ? Rgb.Lerp(c, new Rgb(255, 255, 255), 0.6) : c).Scale(g * f.Brightness));
            }
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    /// <summary>
    /// Strips pop exactly as before. On a keyboard, fan or grid kernels pop from the bottom edge at
    /// their own spot, arc up and drift sideways as they fall back.
    /// </summary>
    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length || IsLinear(points)) { Render(frame, leds); return; }
        var f = frame;
        int n = leds.Length;
        var (x0, y0, w, h) = Bounds(points);
        double bottom = y0 + h, radius = Math.Max(0.012, 0.05 * Math.Max(w, h));
        for (int i = 0; i < n; i++)
        {
            double rise = (bottom - points[i].Y) / h; // 0 bottom .. 1 top
            leds[i] = f.Palette[0].Scale(0.12 * f.Brightness * Math.Max(0, 1 - rise / 0.25));
        }
        double rate = Rate(f.Speed);
        double slot = 0.35 / rate / (0.3 + 1.7 * f.Intensity);
        double flight = 1.3 / rate;
        int now = Floor(f.Time / slot);
        int back = (int)Math.Ceiling(flight / slot) + 1;
        var white = new Rgb(255, 255, 255);
        for (int s = now - back; s <= now; s++)
        {
            double age = f.Time - (s * slot + Rand(s, 1) * slot);
            double life = flight * (0.6 + 0.4 * Rand(s, 2));
            if (age < 0 || age > life) continue;
            double u = age / life;
            double height = (0.35 + 0.65 * Rand(s, 3)) * 4 * u * (1 - u);
            double px = x0 + w * (0.08 + 0.84 * Rand(s, 5) + 0.08 * (Rand(s, 6) - 0.5) * u);
            double py = bottom - height * h * 0.95;
            var c = f.Palette.Count > 1 ? f.Palette[1 + (int)(Hash(s, 4) % (uint)(f.Palette.Count - 1))] : f.Palette[0];
            double flash = 1 + 1.5 * Math.Exp(-age / 0.05);
            var col = flash > 1.6 ? Rgb.Lerp(c, white, 0.6) : c;
            for (int i = 0; i < n; i++)
            {
                double dx = points[i].X - px, dy = points[i].Y - py;
                double g = Glow(Math.Sqrt(dx * dx + dy * dy), radius) * Math.Min(1, flash);
                if (g > 0) leds[i] = Max(leds[i], col.Scale(g * f.Brightness));
            }
        }
    }
}

/// <summary>Rockets launch, burst into a spray of sparks that spread and fade.</summary>
public sealed class FireworksEffect : ILightingEffect
{
    public string Id => "fireworks";
    public EffectCategory Category => EffectCategory.Party;
    public string Name => "Fireworks";
    public string Description => "Rockets climb, burst into sparks that spread out, flicker and fade.";
    public string IntensityMeaning => "Rockets per minute";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        leds.Fill(Rgb.Black);
        double rate = Rate(f.Speed);
        double slot = 1.8 / rate / (0.4 + 1.6 * f.Intensity);
        double climb = 0.6 / rate, burst = 1.6 / rate;
        int now = (int)Math.Floor(f.Time / slot);
        int back = (int)Math.Ceiling((climb + burst) / slot) + 1;
        for (int s = now - back; s <= now; s++)
        {
            double age = f.Time - (s * slot + Rand(s, 1) * slot * 0.8);
            if (age < 0 || age > climb + burst) continue;
            double target = (0.45 + 0.5 * Rand(s, 2)) * (n - 1);
            var c = Pick(f.Palette, Hash(s, 3));
            if (age < climb)
            {
                double p = target * Math.Sin(age / climb * Math.PI / 2); // slows near the top
                for (int i = 0; i < n; i++)
                {
                    double g = Glow(i - p, 1.2);
                    if (g > 0) leds[i] = Max(leds[i], new Rgb(255, 200, 120).Scale(g * 0.7 * f.Brightness));
                }
                continue;
            }
            double b = (age - climb) / burst;
            double spread = (1 - Math.Pow(1 - b, 3)) * n * 0.3;
            double fade = Math.Pow(1 - b, 1.5);
            for (int i = 0; i < n; i++)
            {
                double d = Math.Abs(i - target);
                if (d > spread + 1) continue;
                double core = Glow(d, spread + 1);
                double sparkle = Rand(i, (int)(f.Time * 20), s) > 0.35 ? 1 : 0.25;
                var col = b < 0.08 ? Rgb.Lerp(new Rgb(255, 255, 255), c, b / 0.08) : c;
                leds[i] = Max(leds[i], col.Scale(Math.Max(core, 0.35) * sparkle * fade * f.Brightness));
            }
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false);

    /// <summary>
    /// Strips work exactly as before. On a keyboard, fan or grid each rocket climbs from the bottom
    /// edge and bursts into a ring of sparks that spreads, sags under gravity and fades.
    /// </summary>
    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length || IsLinear(points)) { Render(frame, leds); return; }
        var f = frame;
        int n = leds.Length;
        leds.Fill(Rgb.Black);
        var (x0, y0, w, h) = Bounds(points);
        double size = Math.Max(w, h), bottom = y0 + h;
        double rocketRadius = Math.Max(0.012, size * 0.04), shell = Math.Max(0.012, size * 0.05);
        double rate = Rate(f.Speed);
        double slot = 1.8 / rate / (0.4 + 1.6 * f.Intensity);
        double climb = 0.6 / rate, burst = 1.6 / rate;
        int now = Floor(f.Time / slot);
        int back = (int)Math.Ceiling((climb + burst) / slot) + 1;
        int sparkleTick = Floor(f.Time * 20);
        var white = new Rgb(255, 255, 255);
        var trailColor = new Rgb(255, 200, 120);
        for (int s = now - back; s <= now; s++)
        {
            double age = f.Time - (s * slot + Rand(s, 1) * slot * 0.8);
            if (age < 0 || age > climb + burst) continue;
            double tx = x0 + w * (0.15 + 0.7 * Rand(s, 5));
            double ty = y0 + h * (0.55 - 0.45 * Rand(s, 2)); // bursts in the upper half
            var c = Pick(f.Palette, Hash(s, 3));
            if (age < climb)
            {
                double py = bottom - (bottom - ty) * Math.Sin(age / climb * Math.PI / 2); // slows near the top
                for (int i = 0; i < n; i++)
                {
                    double dx = points[i].X - tx, dy = points[i].Y - py;
                    double g = Glow(Math.Sqrt(dx * dx + dy * dy), rocketRadius);
                    if (g > 0) leds[i] = Max(leds[i], trailColor.Scale(g * 0.7 * f.Brightness));
                }
                continue;
            }
            double b = (age - climb) / burst;
            double spread = (1 - Math.Pow(1 - b, 3)) * size * 0.35;
            double fade = Math.Pow(1 - b, 1.5);
            double cy = ty + size * 0.15 * b * b; // sparks sag as they fall
            var col = b < 0.08 ? Rgb.Lerp(white, c, b / 0.08) : c;
            for (int i = 0; i < n; i++)
            {
                double dx = points[i].X - tx, dy = points[i].Y - cy;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d > spread + shell) continue;
                double ring = Math.Max(Glow(d - spread, shell), 0.3);
                double sparkle = Rand(points[i].Index, sparkleTick, s) > 0.35 ? 1 : 0.25;
                leds[i] = Max(leds[i], col.Scale(ring * sparkle * fade * f.Brightness));
            }
        }
    }
}

/// <summary>Emergency lights: the two halves double-flash in alternating colours.</summary>
public sealed class PoliceEffect : ILightingEffect
{
    public string Id => "police";
    public EffectCategory Category => EffectCategory.Party;
    public string Name => "Emergency lights";
    public string Description => "The two halves double-flash in alternating colours. Uses the first two palette colours.";
    public string IntensityMeaning => "Flash sharpness";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        var a = f.Palette[0];
        var b = f.Palette.Count > 1 ? f.Palette[1] : f.Palette[0];
        double u = f.Time * (0.6 + 1.4 * f.Speed);
        double phase = u - Math.Floor(u);
        int side = phase < 0.5 ? 0 : 1;
        double local = (phase % 0.5) * 2; // 0..1 within this side's turn
        double soft = 0.15 * (1 - f.Intensity);
        double on = Flash(local, 0.05, 0.2, soft) + Flash(local, 0.3, 0.45, soft);
        for (int i = 0; i < n; i++)
        {
            int half = i < n / 2.0 ? 0 : 1;
            leds[i] = half == side ? (side == 0 ? a : b).Scale(Math.Min(1, on) * f.Brightness) : Rgb.Black;
        }
    }

    static double Flash(double x, double start, double end, double soft) =>
        soft <= 0 ? (x >= start && x < end ? 1 : 0) : Smooth(start - soft, start, x) * (1 - Smooth(end, end + soft, x));
}

/// <summary>A heart beating: a strong beat, a softer echo, then a rest.</summary>
public sealed class HeartbeatEffect : ILightingEffect
{
    public string Id => "heartbeat";
    public EffectCategory Category => EffectCategory.Party;
    public string Name => "Heartbeat";
    public string Description => "Lub-dub: a strong pulse, a softer echo, a rest. Spreads out from the middle.";
    public string IntensityMeaning => "Pulse spread";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        double bpm = 45 + 115 * f.Speed;
        double u = f.Time * bpm / 60;
        int beat = (int)Math.Floor(u);
        double p = u - beat;
        double level = Math.Exp(-Math.Pow((p - 0.08) / 0.05, 2)) + 0.6 * Math.Exp(-Math.Pow((p - 0.3) / 0.06, 2));
        var c = Pick(f.Palette, (uint)beat);
        double spread = 0.3 + 0.7 * f.Intensity;
        for (int i = 0; i < n; i++)
        {
            double fromMid = n == 1 ? 0 : Math.Abs(i - (n - 1) / 2.0) / ((n - 1) / 2.0);
            double reach = Smooth(level * spread + 0.15, level * spread - 0.15, fromMid);
            leds[i] = c.Scale(Math.Min(1, level) * (0.25 + 0.75 * reach) * f.Brightness + 0.04 * f.Brightness);
        }
    }
}
