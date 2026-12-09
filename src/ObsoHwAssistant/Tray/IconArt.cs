using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Tray;

/// <summary>
/// Tray icon: dark rounded tile in two parts —
///   top    : CPU temperature (white; amber ≥75 °C, red ≥85 °C), or the mode letter without data
///   bottom : three-step level bar, 1 = Silent, 2 = Quiet, 3 = Power, lit in the mode colour
/// Small sizes (≤20 px) use a pixel-exact layout so the number stays crisp.
/// </summary>
public static class IconArt
{
    public static readonly Color[] ModeColors =
    [
        Color.FromArgb(92, 168, 255),   // Silent - sky blue
        Color.FromArgb(64, 214, 140),   // Quiet  - mint
        Color.FromArgb(255, 150, 64),   // Power  - warm orange
    ];
    static readonly Color Tile = Color.FromArgb(30, 33, 39);
    static readonly Color BarOff = Color.FromArgb(78, 82, 92);
    static readonly string FontName = new InstalledFontCollection().Families.Any(f => f.Name == "Bahnschrift") ? "Bahnschrift" : "Segoe UI";

    public static Color TextColor(CpuModeKind? mode, double? temp) => temp switch
    {
        null => mode is { } m ? ModeColors[(int)m] : Color.FromArgb(181, 140, 255),
        >= 85 => Color.FromArgb(255, 90, 90),
        >= 75 => Color.FromArgb(255, 200, 80),
        _ => Color.White,
    };

    /// <summary>mode = null (CPU control off) draws no level bar.</summary>
    public static Bitmap Render(int size, CpuModeKind? mode, double? temp)
    {
        var text = temp is { } t ? Math.Round(t).ToString("0", System.Globalization.CultureInfo.InvariantCulture)
            : mode is { } m0 ? "SQP"[(int)m0].ToString() : "O";
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        float s = size;
        bool small = size <= 20;
        using (var tile = Rounded(0, 0, s, s, small ? 3 : s * 0.22f))
        using (var bg = new SolidBrush(Tile))
            g.FillPath(bg, tile);

        // Level bar
        int idx = mode is { } mm ? (int)mm : -1;
        if (idx < 0) { /* no CPU control: no bar */ }
        else if (small)
        {
            g.SmoothingMode = SmoothingMode.None;
            int barH = 2, barY = size - barH - 1, gap = 1;
            int segW = (size - 2 - 2 * gap) / 3;
            int x0 = (size - (3 * segW + 2 * gap)) / 2;
            for (int i = 0; i < 3; i++)
                using (var b = new SolidBrush(i <= idx ? ModeColors[idx] : BarOff))
                    g.FillRectangle(b, x0 + i * (segW + gap), barY, segW, barH);
            g.SmoothingMode = SmoothingMode.AntiAlias;
        }
        else
        {
            float pad = s * 0.16f, gap = s * 0.06f, barH = Math.Max(2, s * 0.15f);
            float barY = s - pad * 0.8f - barH, segW = (s - 2 * pad - 2 * gap) / 3;
            for (int i = 0; i < 3; i++)
                using (var seg = Rounded(pad + i * (segW + gap), barY, segW, barH, Math.Min(barH, segW) * 0.45f))
                using (var b = new SolidBrush(i <= idx ? ModeColors[idx] : BarOff))
                    g.FillPath(b, seg);
        }

        // Number
        g.TextRenderingHint = small ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.AntiAlias;
        float fontPx = small ? (text.Length >= 3 ? s * 0.56f : s * 0.80f) : (text.Length >= 3 ? s * 0.46f : s * 0.60f);
        using var font = new Font(FontName, fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var brush = new SolidBrush(TextColor(mode, temp));
        var area = small ? new RectangleF(-2, 0.5f, s + 4, s - 4) : new RectangleF(-s * 0.1f, -s * 0.04f, s * 1.2f, s * 0.74f);
        g.DrawString(text, font, brush, area, fmt);
        return bmp;
    }

    static GraphicsPath Rounded(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        float d = 2 * r;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
