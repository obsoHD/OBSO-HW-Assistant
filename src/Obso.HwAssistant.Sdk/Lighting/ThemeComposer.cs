namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>An effect with its knobs, as picked in the effect gallery.</summary>
/// <param name="EffectId">Effect id, see <see cref="Effects.All"/>.</param>
/// <param name="Palette">1..16 colours.</param>
/// <param name="Speed">0..1.</param>
/// <param name="Intensity">0..1.</param>
/// <param name="Direction">Degrees, 0 = right, 90 = up.</param>
/// <param name="Sensor">For the sensor effect: which reading (see <see cref="ThemeFile.SensorKeys"/>).</param>
/// <param name="SensorMin">Reading shown as the first colour.</param>
/// <param name="SensorMax">Reading shown as the last colour.</param>
public sealed record EffectChoice(
    string EffectId, IReadOnlyList<Rgb> Palette, double Speed = 0.5, double Intensity = 0.5, double Direction = 0,
    string? Sensor = null, double SensorMin = 35, double SensorMax = 85);

/// <summary>
/// Turns a gallery pick into a theme: the effect on every device, or the effect as a masked layer on
/// top of the theme that is showing now (a device, or a key group such as @wasd). Pure; the result is
/// validated like any theme file, so it can be saved and loaded back unchanged.
/// </summary>
public static class ThemeComposer
{
    /// <summary>Id of the theme the gallery writes to: one file, overwritten on each apply.</summary>
    public const string LiveId = "my-lighting";
    public const string LiveName = "My lighting";
    /// <summary>Author written into themes the gallery composes, so it never overwrites a theme it didn't write.</summary>
    public const string LiveAuthor = "OBSO effect gallery";

    /// <summary>
    /// The id to save the gallery's theme under: <see cref="LiveId"/>, unless a theme the gallery
    /// didn't write already has it; then my-lighting-2, -3… (the first one that is free or the gallery's).
    /// </summary>
    public static string PickLiveId(Func<string, LightingTheme?> find)
    {
        ArgumentNullException.ThrowIfNull(find);
        for (int n = 1; ; n++)
        {
            var id = n == 1 ? LiveId : $"{LiveId}-{n}";
            if (find(id) is not { } existing || existing.Author == LiveAuthor) return id;
        }
    }

    /// <summary>Key groups offered by "Apply to", in display order, with their names.</summary>
    public static IReadOnlyList<(string Mask, string Label)> KeyGroups { get; } =
    [
        ("@wasd", "WASD keys"), ("@arrows", "Arrow keys"), ("@frow", "F-keys"),
        ("@numbers", "Number row"), ("@numpad", "Numpad"), ("@underglow", "Underglow"),
    ];

    /// <summary>A key group's name ("@wasd" → "WASD keys"), else the mask entry itself.</summary>
    public static string GroupLabel(string mask)
    {
        foreach (var (m, label) in KeyGroups)
            if (m == mask) return label;
        return mask;
    }

    /// <summary>A theme that is just this effect on every device. Validated.</summary>
    public static LightingTheme Everywhere(EffectChoice choice, string id = "preview", string name = "Preview", double brightness = 1)
    {
        ArgumentNullException.ThrowIfNull(choice);
        var t = new LightingTheme
        {
            Id = id, Name = name, Effect = choice.EffectId,
            Palette = Hex(choice.Palette), Speed = choice.Speed, Intensity = choice.Intensity,
            Direction = choice.Direction, Brightness = brightness,
        };
        SetSensor(t, choice, null);
        if (IsSensor(choice.EffectId)) t.Category = "sensor";
        t.Description = $"{EffectName(choice.EffectId)} on every device.";
        ThemeFile.Validate(t);
        return t;
    }

    /// <summary>
    /// The theme to show after applying <paramref name="choice"/>:
    /// <list type="bullet">
    /// <item>no mask (or "all"): the effect alone on every device, keeping the current brightness;</item>
    /// <item>a mask: <paramref name="current"/> as the bottom layer(s), with the effect as a new layer
    /// limited to the mask on top. A layer that already has exactly this mask is replaced, so
    /// applying again edits it instead of stacking copies. Per-part overrides of the current theme
    /// become masked layers (parts and layers can't be mixed). Past <see cref="ThemeFile.MaxLayers"/>
    /// the oldest layer above the bottom one is dropped.</item>
    /// </list>
    /// <paramref name="label"/> names mask entries for the description (device ids → device names).
    /// </summary>
    /// <exception cref="ThemeException">The result isn't a valid theme (e.g. an unknown key group).</exception>
    public static LightingTheme Apply(LightingTheme? current, EffectChoice choice, IReadOnlyList<string>? mask,
        string id = LiveId, string name = LiveName, Func<string, string>? label = null)
    {
        ArgumentNullException.ThrowIfNull(choice);
        var target = NormalizeMask(mask);
        double brightness = current?.Brightness ?? 1;
        if (target.Count == 0)
        {
            var plain = Everywhere(choice, id, name, brightness);
            plain.Author = LiveAuthor;
            return plain;
        }

        // A deep copy of what shows now (or darkness), so the caller's theme is never changed.
        var t = current is null
            ? new LightingTheme { Id = id, Name = name, Palette = ["#000000"], Effect = "static", Brightness = 1 }
            : ThemeFile.Parse(ThemeFile.Serialize(current));
        List<ThemeLayer> layers = t.Layers is { Count: > 0 } existing ? existing
            : t.Parts is { Count: > 0 } parts ? PartsToLayers(parts)
            : [new ThemeLayer()];
        t.Parts = null;

        for (int i = layers.Count - 1; i >= 1; i--)
            if (SameMask(layers[i].Mask, target)) layers.RemoveAt(i);
        layers.Add(new ThemeLayer
        {
            Effect = choice.EffectId, Palette = Hex(choice.Palette), Speed = choice.Speed,
            Intensity = choice.Intensity, Direction = choice.Direction, Mask = [.. target],
        });
        while (layers.Count > ThemeFile.MaxLayers) layers.RemoveAt(1);
        t.Layers = layers;

        t.Id = id;
        t.Name = name;
        t.Author = LiveAuthor;
        t.Category = null;
        SetSensor(t, choice, current);
        if (t.Sensor is null && layers.Any(l => IsSensor(l.Effect ?? t.Effect))) t.Sensor = "cpu.temp";
        t.Description = Describe(t, label ?? GroupLabel);
        ThemeFile.Validate(t);
        return t;
    }

    /// <summary>Lower-cased, trimmed, each once; empty when it names everything ("all").</summary>
    public static List<string> NormalizeMask(IReadOnlyList<string>? mask)
    {
        var result = new List<string>();
        if (mask is null) return result;
        foreach (var raw in mask)
        {
            var m = (raw ?? "").Trim().ToLowerInvariant();
            if (m.Length == 0) continue;
            if (m == "all") return [];
            if (!result.Contains(m)) result.Add(m);
        }
        return result;
    }

    static bool SameMask(List<string>? a, List<string> b) =>
        a is not null && a.Count == b.Count && a.All(b.Contains);

    static List<ThemeLayer> PartsToLayers(Dictionary<string, ThemePart> parts)
    {
        // Part brightness has no layer equivalent; everything else carries over.
        var layers = new List<ThemeLayer> { new() };
        foreach (var (key, p) in parts.OrderBy(p => p.Key, StringComparer.Ordinal))
            layers.Add(new ThemeLayer { Effect = p.Effect, Palette = p.Palette, Speed = p.Speed, Intensity = p.Intensity, Direction = p.Direction, Mask = [key] });
        return layers;
    }

    static void SetSensor(LightingTheme t, EffectChoice choice, LightingTheme? current)
    {
        if (!IsSensor(choice.EffectId)) return;
        t.Sensor = choice.Sensor ?? current?.Sensor ?? "cpu.temp";
        t.SensorMin = choice.SensorMin;
        t.SensorMax = choice.SensorMax > choice.SensorMin ? choice.SensorMax : choice.SensorMin + 1;
    }

    static bool IsSensor(string? effectId) => Effects.Find(effectId) is SensorEffect;

    static string EffectName(string? id) => Effects.Find(id)?.Name ?? id ?? "?";

    static string Describe(LightingTheme t, Func<string, string> label)
    {
        var layers = t.Layers!;
        var text = layers[0].Mask is null ? $"{EffectName(layers[0].Effect ?? t.Effect)} everywhere" : "";
        foreach (var l in layers.Skip(layers[0].Mask is null ? 1 : 0))
        {
            var where = l.Mask is { Count: > 0 } m ? string.Join(", ", m.Select(label)) : "every device";
            var part = $"{EffectName(l.Effect ?? t.Effect)} on {where}";
            text = text.Length == 0 ? part : $"{text}, {part}";
        }
        text = char.ToUpperInvariant(text[0]) + text[1..] + ".";
        return text.Length <= 240 ? text : text[..237] + "...";
    }

    static List<string> Hex(IReadOnlyList<Rgb> palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        return palette.Count == 0 ? ["#000000"] : [.. palette.Take(ThemeFile.MaxColors).Select(c => c.ToString())];
    }
}
