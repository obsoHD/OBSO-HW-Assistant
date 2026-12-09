namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// Building blocks for effects: deterministic randomness, smooth noise, colour helpers. Everything
/// is a pure function, so effects stay stateless and allocation-free.
/// </summary>
public static class EffectKit
{
    /// <summary>Well-mixed 32-bit hash (lowbias32).</summary>
    public static uint Hash(uint x)
    {
        x ^= x >> 16; x *= 0x7feb352d;
        x ^= x >> 15; x *= 0x846ca68b;
        x ^= x >> 16;
        return x;
    }

    public static uint Hash(int a, int b) => Hash((uint)a * 0x9E3779B1u ^ Hash((uint)b + 0x632BE5ABu));
    public static uint Hash(int a, int b, int c) => Hash(Hash(a, b) ^ Hash((uint)c * 0x85EBCA77u));

    /// <summary>Pseudo-random number in [0, 1) for the given inputs. Same inputs, same number.</summary>
    public static double Rand(int a, int b = 0, int c = 0) => Hash(a, b, c) / 4294967296.0;

    /// <summary>Smooth 1D value noise in [0, 1]: random values at whole numbers, eased in between.</summary>
    public static double Noise(double x, int seed = 0)
    {
        double f = Math.Floor(x);
        int i = (int)f;
        double t = x - f;
        t = t * t * (3 - 2 * t);
        return Rand(i, seed) * (1 - t) + Rand(i + 1, seed) * t;
    }

    /// <summary>2D value noise in [0, 1] (bilinear, eased).</summary>
    public static double Noise(double x, double y, int seed = 0)
    {
        double fx = Math.Floor(x), fy = Math.Floor(y);
        int ix = (int)fx, iy = (int)fy;
        double tx = x - fx, ty = y - fy;
        tx = tx * tx * (3 - 2 * tx);
        ty = ty * ty * (3 - 2 * ty);
        double a = Rand(ix, iy, seed), b = Rand(ix + 1, iy, seed), c = Rand(ix, iy + 1, seed), d = Rand(ix + 1, iy + 1, seed);
        return (a * (1 - tx) + b * tx) * (1 - ty) + (c * (1 - tx) + d * tx) * ty;
    }

    /// <summary>Two octaves of 2D noise, for more organic movement.</summary>
    public static double Fbm(double x, double y, int seed = 0) =>
        (Noise(x, y, seed) * 2 + Noise(x * 2.1, y * 2.1, seed + 17)) / 3;

    /// <summary>Hue 0..1, saturation and value 0..1.</summary>
    public static Rgb Hsv(double h, double s, double v)
    {
        h = (h - Math.Floor(h)) * 6;
        int i = (int)h;
        double f = h - i, p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        var (r, g, b) = i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
        return new Rgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }

    /// <summary>Brightest-wins blend, so overlapping particles never darken each other.</summary>
    public static Rgb Max(Rgb a, Rgb b) => new(Math.Max(a.R, b.R), Math.Max(a.G, b.G), Math.Max(a.B, b.B));

    /// <summary>Saturating add.</summary>
    public static Rgb Add(Rgb a, Rgb b) => new((byte)Math.Min(255, a.R + b.R), (byte)Math.Min(255, a.G + b.G), (byte)Math.Min(255, a.B + b.B));

    /// <summary>Palette colour by index, wrapping.</summary>
    public static Rgb Pick(IReadOnlyList<Rgb> palette, uint n) => palette[(int)(n % (uint)palette.Count)];

    /// <summary>A soft glow of radius r around a point, 0..1.</summary>
    public static double Glow(double distance, double radius)
    {
        if (radius <= 0) return 0;
        double k = Math.Max(0, 1 - Math.Abs(distance) / radius);
        return k * k;
    }

    /// <summary>0 below a, 1 above b, smooth in between.</summary>
    public static double Smooth(double a, double b, double x)
    {
        double t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Gradient over palette[start..] only (no allocation), t 0..1.</summary>
    public static Rgb GradientFrom(IReadOnlyList<Rgb> palette, int start, double t)
    {
        int n = palette.Count - start;
        if (n <= 1) return palette[^1];
        double pos = Math.Clamp(t, 0, 1) * (n - 1);
        int i = Math.Min((int)pos, n - 2);
        return Rgb.Lerp(palette[start + i], palette[start + i + 1], pos - i);
    }

    /// <summary>Speed 0..1 as a gentle multiplier, 0.25x .. 4x.</summary>
    public static double Rate(double speed) => Math.Pow(16, Math.Clamp(speed, 0, 1)) / 4;
}
