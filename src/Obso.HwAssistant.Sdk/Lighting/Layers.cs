using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// Turns a layer's mask (device kinds, device ids, key names, key groups) into per-LED weights for
/// one device. Runs when the theme or the devices change, never per frame.
/// </summary>
public static class LayerMasks
{
    /// <summary>Weights meaning "this layer doesn't touch this zone": the engine skips the layer there.</summary>
    public static readonly byte[] None = [];

    static readonly HashSet<string> Wasd = ["w", "a", "s", "d"];
    static readonly HashSet<string> Arrows = ["up", "down", "left", "right"];
    static readonly HashSet<string> FRow = ["f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9", "f10", "f11", "f12"];
    static readonly HashSet<string> Numbers = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"];

    /// <summary>Named key groups a mask can use, written with a leading @.</summary>
    public static readonly IReadOnlyDictionary<string, Func<string, bool>> Groups = new Dictionary<string, Func<string, bool>>(StringComparer.Ordinal)
    {
        ["@wasd"] = Wasd.Contains,
        ["@arrows"] = Arrows.Contains,
        ["@frow"] = FRow.Contains,
        ["@numbers"] = Numbers.Contains,
        ["@numpad"] = k => k.StartsWith("num", StringComparison.Ordinal),
        ["@macros"] = k => k.Length >= 2 && k[0] == 'm' && k.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0,
        ["@underglow"] = k => k.StartsWith("underglow", StringComparison.Ordinal),
    };

    /// <summary>
    /// Weights for one zone: null = every LED (the mask is empty, or names the whole device),
    /// <see cref="None"/> = no LED, else 255 for each LED the mask covers and 0 for the rest.
    /// </summary>
    public static byte[]? For(IReadOnlyList<string> mask, DeviceKind kind, string? deviceId, ReadOnlySpan<LedPoint> zone)
    {
        ArgumentNullException.ThrowIfNull(mask);
        if (mask.Count == 0) return null;
        List<Func<string, bool>>? keyTests = null;
        foreach (var m in mask)
        {
            if (m == "all") return null;
            if (deviceId is not null && string.Equals(m, deviceId, StringComparison.OrdinalIgnoreCase)) return null;
            if (ThemeFile.PartKeys.TryGetValue(m, out var kinds) && Array.IndexOf(kinds, kind) >= 0) return null;
            if (Groups.TryGetValue(m, out var test)) (keyTests ??= []).Add(test);
            else if (KeyLayoutFile.IsValidKey(m)) { var name = m; (keyTests ??= []).Add(k => k == name); }
        }
        if (keyTests is null) return None;
        var weights = new byte[zone.Length];
        bool any = false;
        for (int i = 0; i < zone.Length; i++)
        {
            if (zone[i].Key is not { } key) continue;
            foreach (var test in keyTests)
                if (test(key)) { weights[i] = 255; any = true; break; }
        }
        return any ? weights : None;
    }
}

/// <summary>Per-LED blending of one layer onto what is below it. Allocation-free.</summary>
public static class Compositor
{
    /// <summary>Blends one colour: <paramref name="alpha"/> 0 keeps <paramref name="below"/>, 1 applies the mode fully.</summary>
    public static Rgb Blend(Rgb below, Rgb layer, double alpha, BlendMode mode)
    {
        if (alpha <= 0) return below;
        var full = mode switch
        {
            BlendMode.Add => EffectKit.Add(below, layer),
            BlendMode.Multiply => new Rgb(Mul(below.R, layer.R), Mul(below.G, layer.G), Mul(below.B, layer.B)),
            BlendMode.Screen => new Rgb(Screen(below.R, layer.R), Screen(below.G, layer.G), Screen(below.B, layer.B)),
            BlendMode.Max => EffectKit.Max(below, layer),
            _ => layer,
        };
        return alpha >= 1 ? full : Rgb.Lerp(below, full, alpha);
    }

    /// <summary>
    /// Blends <paramref name="layer"/> onto <paramref name="below"/> in place, scaled by
    /// <paramref name="opacity"/> and, if <paramref name="weights"/> is not empty, by each LED's weight (0..255).
    /// </summary>
    public static void Blend(Span<Rgb> below, ReadOnlySpan<Rgb> layer, ReadOnlySpan<byte> weights, double opacity, BlendMode mode)
    {
        int n = Math.Min(below.Length, layer.Length);
        opacity = Math.Clamp(double.IsNaN(opacity) ? 0 : opacity, 0, 1);
        if (opacity <= 0) return;
        bool masked = !weights.IsEmpty;
        for (int i = 0; i < n; i++)
        {
            double a = masked ? (i < weights.Length ? weights[i] / 255.0 : 0) * opacity : opacity;
            below[i] = Blend(below[i], layer[i], a, mode);
        }
    }

    static byte Mul(byte a, byte b) => (byte)((a * b + 127) / 255);
    static byte Screen(byte a, byte b) => (byte)(255 - ((255 - a) * (255 - b) + 127) / 255);
}
