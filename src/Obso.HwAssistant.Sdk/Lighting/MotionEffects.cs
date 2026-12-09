using static Obso.HwAssistant.Sdk.Lighting.EffectKit;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>Full-spectrum rainbow moving along the strip, ignores the palette.</summary>
public sealed class RainbowEffect : ILightingEffect
{
    public string Id => "rainbow";
    public EffectCategory Category => EffectCategory.Motion;
    public string Name => "Rainbow";
    public string Description => "The full spectrum flowing across every device. Ignores the palette.";
    public string IntensityMeaning => "Colour saturation";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double shift = f.Time * Effects.Hz(f.Speed) * 0.5;
        double sat = 0.4 + 0.6 * f.Intensity;
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Hsv((double)i / Math.Max(1, leds.Length) - shift, sat, f.Brightness);
    }

    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double shift = f.Time * Effects.Hz(f.Speed) * 0.5;
        double sat = 0.4 + 0.6 * f.Intensity;
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Hsv(LightingCanvas.Along(points[i], f.Direction) / WaveEffect.Wavelength - shift, sat, f.Brightness);
    }
}

/// <summary>Comets racing along the strip with long fading tails.</summary>
public sealed class CometEffect : ILightingEffect
{
    public string Id => "comet";
    public EffectCategory Category => EffectCategory.Motion;
    public string Name => "Comet";
    public string Description => "Bright heads racing across your devices with long fading tails, one palette colour each.";
    public string IntensityMeaning => "Number of comets";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        leds.Fill(Rgb.Black);
        int comets = 1 + (int)(f.Intensity * 3.99);
        double tail = Math.Max(3, n * 0.35);
        double span = n + tail;
        double pos0 = f.Time * Rate(f.Speed) * Math.Max(8, n) * 0.4;
        for (int k = 0; k < comets; k++)
        {
            double head = (pos0 + k * span / comets) % span;
            int lap = (int)((pos0 + k * span / comets) / span);
            var c = Pick(f.Palette, (uint)(k + lap));
            for (int i = 0; i < n; i++)
            {
                double d = head - i;
                if (d < 0 || d > tail) continue;
                double b = Math.Pow(1 - d / tail, 2.2) * (0.85 + 0.15 * Rand(i, lap, k)); // sparkly tail
                leds[i] = Max(leds[i], c.Scale(b * f.Brightness));
            }
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        leds.Fill(Rgb.Black);
        int comets = 1 + (int)(f.Intensity * 3.99);
        const double tail = 0.35, span = 1.2 + tail; // heads travel from -0.1 to 1.1 + tail across the canvas
        double lane = 0.5 / comets + 0.08; // half-height of a comet's path, across its direction
        double pos0 = f.Time * Rate(f.Speed) * 0.4;
        for (int k = 0; k < comets; k++)
        {
            double travelled = pos0 + k * span / comets;
            int lap = (int)Math.Floor(travelled / span);
            double head = travelled - lap * span - 0.1;
            double centre = (k + 0.2 + 0.6 * Rand(k, lap, 7)) / comets; // each lap takes a slightly different path
            var c = Pick(f.Palette, (uint)(k + lap));
            for (int i = 0; i < leds.Length; i++)
            {
                double d = head - LightingCanvas.Along(points[i], f.Direction);
                if (d < 0 || d > tail) continue;
                double side = Glow(LightingCanvas.Across(points[i], f.Direction) - centre, lane);
                if (side <= 0) continue;
                double b = Math.Pow(1 - d / tail, 2.2) * side * (0.85 + 0.15 * Rand(points[i].Index, lap, k));
                leds[i] = Max(leds[i], c.Scale(b * f.Brightness));
            }
        }
    }
}

/// <summary>A light sweeping back and forth with a fading trail.</summary>
public sealed class ScannerEffect : ILightingEffect
{
    public string Id => "scanner";
    public EffectCategory Category => EffectCategory.Motion;
    public string Name => "Scanner";
    public string Description => "A bar of light sweeps back and forth across your devices, leaving a fading trail.";
    public string IntensityMeaning => "Trail length";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        double u = f.Time * Effects.Hz(f.Speed) * 0.6;
        double width = 1.2 + n * 0.04;
        double trail = 1 + f.Intensity * n * 0.45;
        for (int i = 0; i < n; i++)
        {
            // Light now plus the trail left behind: look back along the path over the last few moments.
            double best = 0;
            for (int s = 0; s < 6; s++)
            {
                double back = s * trail / 6 / Math.Max(1, n * 2); // fraction of a full back-and-forth
                double p = Bounce(u - back) * (n - 1);
                double k = Glow(i - p, width) * Math.Pow(1 - s / 6.0, 1.6);
                best = Math.Max(best, k);
            }
            // Trail fades through the palette: first colour at the tail, last colour at the head
            leds[i] = Effects.Gradient(f.Palette, best, wrap: false).Scale(best * f.Brightness);
        }
    }

    static double Bounce(double u)
    {
        double x = u - Math.Floor(u);
        x = x < 0.5 ? x * 2 : 2 - x * 2;
        return x * x * (3 - 2 * x);
    }

    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double u = f.Time * Effects.Hz(f.Speed) * 0.6;
        const double width = 0.07;
        double trail = 0.05 + f.Intensity * 0.6; // fraction of a full back-and-forth
        for (int i = 0; i < leds.Length; i++)
        {
            double x = LightingCanvas.Along(points[i], f.Direction);
            double best = 0;
            for (int s = 0; s < 6; s++)
            {
                double p = Bounce(u - s * trail / 6 / 2) * 1.1 - 0.05;
                best = Math.Max(best, Glow(x - p, width) * Math.Pow(1 - s / 6.0, 1.6));
            }
            leds[i] = Effects.Gradient(f.Palette, best, wrap: false).Scale(best * f.Brightness);
        }
    }
}

/// <summary>Rings spreading from random points, like drops on a pond.</summary>
public sealed class RippleEffect : ILightingEffect
{
    public string Id => "ripple";
    public EffectCategory Category => EffectCategory.Motion;
    public string Name => "Ripple";
    public string Description => "Rings of light spread out from random points, like drops on a pond.";
    public string IntensityMeaning => "How many drops";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        var bg = f.Palette.Count > 1 ? f.Palette[0].Scale(0.1 * f.Brightness) : Rgb.Black;
        leds.Fill(bg);
        double slot = 1.4 / Rate(f.Speed) / (0.5 + 1.5 * f.Intensity);
        double life = 1.6 / Rate(f.Speed);
        int now = (int)Math.Floor(f.Time / slot);
        int back = (int)Math.Ceiling(life / slot);
        for (int s = now - back; s <= now; s++)
        {
            double age = f.Time - (s * slot + Rand(s, 1) * slot);
            if (age < 0 || age > life) continue;
            double origin = Rand(s, 2) * (n - 1);
            double radius = age / life * n * 0.6;
            double fade = 1 - age / life;
            var c = f.Palette.Count > 1 ? f.Palette[1 + (int)(Hash(s, 3) % (uint)(f.Palette.Count - 1))] : f.Palette[0];
            for (int i = 0; i < n; i++)
            {
                double ring = Glow(Math.Abs(i - origin) - radius, 1.5 + n * 0.03);
                if (ring > 0) leds[i] = Max(leds[i], c.Scale(ring * fade * f.Brightness));
            }
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        var bg = f.Palette.Count > 1 ? f.Palette[0].Scale(0.1 * f.Brightness) : Rgb.Black;
        leds.Fill(bg);
        double slot = 1.4 / Rate(f.Speed) / (0.5 + 1.5 * f.Intensity);
        double life = 1.6 / Rate(f.Speed);
        int now = (int)Math.Floor(f.Time / slot);
        int back = (int)Math.Ceiling(life / slot);
        for (int s = now - back; s <= now; s++)
        {
            double age = f.Time - (s * slot + Rand(s, 1) * slot);
            if (age < 0 || age > life) continue;
            double ox = 0.1 + 0.8 * Rand(s, 2), oy = 0.1 + 0.8 * Rand(s, 4);
            double radius = age / life * 0.45;
            double fade = 1 - age / life;
            var c = f.Palette.Count > 1 ? f.Palette[1 + (int)(Hash(s, 3) % (uint)(f.Palette.Count - 1))] : f.Palette[0];
            for (int i = 0; i < leds.Length; i++)
            {
                double dx = points[i].X - ox, dy = points[i].Y - oy;
                double ring = Glow(Math.Sqrt(dx * dx + dy * dy) - radius, 0.04);
                if (ring > 0) leds[i] = Max(leds[i], c.Scale(ring * fade * f.Brightness));
            }
        }
    }
}

/// <summary>Interfering sine fields, the classic demo-scene plasma.</summary>
public sealed class PlasmaEffect : ILightingEffect
{
    public string Id => "plasma";
    public EffectCategory Category => EffectCategory.Ambient;
    public string Name => "Plasma";
    public string Description => "Psychedelic, smoothly swirling colour field through the palette.";
    public string IntensityMeaning => "Pattern scale";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double t = f.Time * Rate(f.Speed);
        double scale = 0.08 + 0.4 * f.Intensity;
        for (int i = 0; i < leds.Length; i++)
        {
            double x = i * scale;
            double v = Math.Sin(x + t) + Math.Sin(x * 0.5 - t * 1.3) + Math.Sin(Math.Sqrt(x * x + 4) * 1.7 + t * 0.7);
            leds[i] = Effects.Gradient(f.Palette, v / 6 + 0.5 + t * 0.05, wrap: true).Scale(f.Brightness);
        }
    }

    public EffectSpace Space => EffectSpace.Canvas;

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double t = f.Time * Rate(f.Speed);
        double scale = 6 + 30 * f.Intensity;
        for (int i = 0; i < leds.Length; i++)
        {
            double x = points[i].X * scale, y = points[i].Y * scale;
            double v = Math.Sin(x + t) + Math.Sin(y * 0.8 - t * 1.3) + Math.Sin((x + y) * 0.6 + t * 0.7)
                + Math.Sin(Math.Sqrt(x * x + y * y + 1) * 0.9 - t);
            leds[i] = Effects.Gradient(f.Palette, v / 8 + 0.5 + t * 0.05, wrap: true).Scale(f.Brightness);
        }
    }
}

/// <summary>Balls bouncing under gravity, losing a little height on every bounce, then relaunching.</summary>
public sealed class BounceEffect : ILightingEffect
{
    public string Id => "bounce";
    public EffectCategory Category => EffectCategory.Motion;
    public string Name => "Bouncing balls";
    public string Description => "Balls drop, bounce and settle, then launch again. One palette colour each.";
    public string IntensityMeaning => "Number of balls";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        int n = leds.Length;
        leds.Fill(Rgb.Black);
        int balls = 1 + (int)(f.Intensity * 4.99);
        for (int k = 0; k < balls; k++)
        {
            double period = (3 + 2 * Rand(k, 1)) / Rate(f.Speed);
            double u = f.Time + Rand(k, 2) * period;
            double local = u % period / period; // 0..1 through one launch
            double h = BounceHeight(local);
            double p = h * (n - 1);
            var c = Pick(f.Palette, (uint)k);
            for (int i = 0; i < n; i++)
            {
                double g = Glow(i - p, 1.4 + n * 0.02);
                if (g > 0) leds[i] = Max(leds[i], c.Scale(g * f.Brightness));
            }
        }
    }

    /// <summary>Height 0..1 of a ball dropped from the top that loses 40 % of its bounce height each time.</summary>
    static double BounceHeight(double u)
    {
        // Bounce j lasts sqrt(0.6^j) relative to the first fall; normalise so all bounces fill [0,1).
        const double r = 0.7745966692; // sqrt(0.6)
        double total = 1 + 2 * r / (1 - r); // first half-arc + all full arcs
        double t = u * total;
        if (t < 1) return 1 - t * t; // initial drop
        t -= 1;
        double dur = 2 * r, peak = 0.6;
        while (t > dur && dur > 0.01) { t -= dur; dur *= r; peak *= 0.6; }
        double x = t / dur * 2 - 1; // -1..1 across this arc
        return Math.Max(0, peak * (1 - x * x));
    }
}
