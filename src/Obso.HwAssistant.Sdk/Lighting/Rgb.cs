using System.Globalization;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>One LED colour, 8 bits per channel.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static readonly Rgb Black = new(0, 0, 0);

    /// <summary>Parses <c>#RRGGBB</c> (the leading # is optional).</summary>
    public static bool TryParse(string? text, out Rgb color)
    {
        color = Black;
        if (text is null) return false;
        var s = text.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return false;
        color = new Rgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    public static Rgb Parse(string text) =>
        TryParse(text, out var c) ? c : throw new FormatException($"Not a #RRGGBB colour: '{text}'");

    /// <summary>Linear blend: t = 0 gives a, t = 1 gives b.</summary>
    public static Rgb Lerp(Rgb a, Rgb b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new Rgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    /// <summary>Scales brightness by k (0..1).</summary>
    public Rgb Scale(double k)
    {
        k = Math.Clamp(k, 0, 1);
        return new Rgb((byte)Math.Round(R * k), (byte)Math.Round(G * k), (byte)Math.Round(B * k));
    }

    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}
