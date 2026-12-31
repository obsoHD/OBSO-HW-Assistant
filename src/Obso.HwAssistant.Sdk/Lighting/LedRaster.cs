namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// How one LED looks on screen, in pixels: a lit rounded rectangle (a key cap, or a dot when the
/// corner is half the size) with a soft halo around it.
/// </summary>
/// <param name="X">Centre, pixels from the left.</param>
/// <param name="Y">Centre, pixels from the top.</param>
/// <param name="Width">Lit body width in pixels; 0 = not drawn.</param>
/// <param name="Height">Lit body height in pixels.</param>
/// <param name="Corner">Corner radius in pixels.</param>
/// <param name="Glow">How far the halo reaches beyond the body, in pixels.</param>
/// <param name="Ambient">Only a faint wash of light (on a wall or desk), without a lit body.</param>
public readonly record struct LedSprite(float X, float Y, float Width, float Height, float Corner, float Glow, bool Ambient = false);

/// <summary>
/// Turns LED colours into pixels for an on-screen preview: premultiplied BGRA (WPF's Pbgra32), light
/// added on a transparent background, so the drawing below (dark key caps, fan frames) shows through
/// where an LED is off. What each LED covers is worked out once, in the constructor; a frame is a
/// clear and one pass over those pixels, allocates nothing and gives the same bytes for the same colours.
/// </summary>
public sealed class LedRaster
{
    const double BodyLevel = 0.92; // a lit cap is slightly darker than its LED, like real keycaps
    const double GlowLevel = 0.34;
    const double AmbientLevel = 0.2;

    readonly int[] _start;  // per LED: first entry; _start[n] = end
    readonly int[] _offset; // pixel index
    readonly byte[] _cover; // 0..255

    public LedRaster(int width, int height, IReadOnlyList<LedSprite> sprites)
    {
        ArgumentNullException.ThrowIfNull(sprites);
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        Width = width;
        Height = height;
        _start = new int[sprites.Count + 1];
        var offsets = new List<int>();
        var cover = new List<byte>();
        for (int i = 0; i < sprites.Count; i++)
        {
            _start[i] = offsets.Count;
            var s = sprites[i];
            if (!(s.Width > 0 && s.Height > 0) || !float.IsFinite(s.X) || !float.IsFinite(s.Y)) continue;
            double hw = s.Width / 2.0, hh = s.Height / 2.0;
            double r = Math.Clamp(s.Corner, 0, Math.Min(hw, hh));
            double glow = Math.Max(0, float.IsFinite(s.Glow) ? s.Glow : 0);
            int x0 = Math.Max(0, (int)Math.Floor(s.X - hw - glow)), x1 = Math.Min(width - 1, (int)Math.Ceiling(s.X + hw + glow));
            int y0 = Math.Max(0, (int)Math.Floor(s.Y - hh - glow)), y1 = Math.Min(height - 1, (int)Math.Ceiling(s.Y + hh + glow));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    // Signed distance from the pixel centre to the rounded rectangle (negative inside).
                    double qx = Math.Abs(x + 0.5 - s.X) - (hw - r), qy = Math.Abs(y + 0.5 - s.Y) - (hh - r);
                    double outside = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0));
                    double d = outside + Math.Min(Math.Max(qx, qy), 0) - r;
                    double body = Math.Clamp(0.5 - d, 0, 1);
                    double halo = glow > 0 && d > 0 && d < glow ? (1 - d / glow) * (1 - d / glow) : 0;
                    double c = s.Ambient ? (d <= 0 ? 1 : halo) * AmbientLevel : body * BodyLevel + (1 - body) * halo * GlowLevel;
                    byte b = (byte)Math.Round(Math.Clamp(c, 0, 1) * 255);
                    if (b == 0) continue;
                    offsets.Add(y * width + x);
                    cover.Add(b);
                }
        }
        _start[sprites.Count] = offsets.Count;
        _offset = [.. offsets];
        _cover = [.. cover];
    }

    public int Width { get; }
    public int Height { get; }
    /// <summary>Number of LEDs (sprites).</summary>
    public int Count => _start.Length - 1;
    /// <summary>Pixel writes per frame with every LED lit: the cost of a frame.</summary>
    public int Coverage => _offset.Length;

    /// <summary>
    /// Clears <paramref name="pixels"/> (Width × Height, row-major, Pbgra32) and draws every LED in
    /// <paramref name="colors"/> (one per sprite; extra colours are ignored, missing ones are off).
    /// Overlapping halos add up and saturate.
    /// </summary>
    public void Draw(ReadOnlySpan<Rgb> colors, Span<int> pixels)
    {
        if (pixels.Length < Width * Height) throw new ArgumentException("Pixel buffer is smaller than the raster.", nameof(pixels));
        pixels[..(Width * Height)].Clear();
        int n = Math.Min(colors.Length, Count);
        for (int i = 0; i < n; i++)
        {
            var c = colors[i];
            if (c.R == 0 && c.G == 0 && c.B == 0) continue;
            int cr = c.R, cg = c.G, cb = c.B;
            for (int k = _start[i], end = _start[i + 1]; k < end; k++)
            {
                int cov = _cover[k] + 1; // 1..256, so full cover keeps the colour exactly
                ref int p = ref pixels[_offset[k]];
                int b = (p & 0xFF) + (cb * cov >> 8);
                int g = ((p >> 8) & 0xFF) + (cg * cov >> 8);
                int r = ((p >> 16) & 0xFF) + (cr * cov >> 8);
                if (b > 255) b = 255;
                if (g > 255) g = 255;
                if (r > 255) r = 255;
                int a = Math.Max(r, Math.Max(g, b));
                p = b | g << 8 | r << 16 | a << 24;
            }
        }
    }
}
