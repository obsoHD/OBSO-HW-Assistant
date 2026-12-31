using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// A lighting theme: a palette plus an effect and its settings. Themes are plain data (JSON), never
/// code, so a downloaded theme can't run anything. See docs/themes.md for the file format.
/// </summary>
public sealed class LightingTheme
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; } = CurrentSchema;
    /// <summary>Lowercase letters, digits and dashes; also the file name.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>1..16 colours as #RRGGBB.</summary>
    public List<string> Palette { get; set; } = [];
    /// <summary>Effect id, see <see cref="Effects.All"/>.</summary>
    public string Effect { get; set; } = "static";
    public double Speed { get; set; } = 0.5;
    public double Brightness { get; set; } = 1.0;
    /// <summary>The effect's extra knob, 0..1 (density, flame height…). Optional, default 0.5.</summary>
    public double Intensity { get; set; } = 0.5;
    /// <summary>
    /// Direction of motion for canvas effects, in degrees: 0 = to the right, 90 = up. Optional,
    /// default 0 (not written when 0, so older files read and write back unchanged).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Direction { get; set; }
    /// <summary>Gallery group, one of <see cref="ThemeFile.Categories"/>. Optional.</summary>
    public string? Category { get; set; }
    /// <summary>For the "sensor" effect: which reading drives the colour, e.g. "cpu.temp".</summary>
    public string? Sensor { get; set; }
    /// <summary>Sensor value shown as the first palette colour.</summary>
    public double SensorMin { get; set; } = 35;
    /// <summary>Sensor value shown as the last palette colour.</summary>
    public double SensorMax { get; set; } = 85;

    /// <summary>
    /// Optional per-part overrides, so not every device looks identical: e.g. a red keyboard with
    /// gold fans. Keys are <see cref="ThemeFile.PartKeys"/>; anything a part leaves out comes from the theme.
    /// </summary>
    public Dictionary<string, ThemePart>? Parts { get; set; }

    /// <summary>
    /// Optional stack of effects drawn bottom to top and blended per LED. Without layers the theme is
    /// its one effect (palette, effect, speed… above), exactly as before. A layer leaves out anything it
    /// takes from the theme. A theme can't have both layers and <see cref="Parts"/>: use layer masks.
    /// </summary>
    public List<ThemeLayer>? Layers { get; set; }

    /// <summary>The resolved layers, bottom first; empty when the theme has none. Valid after validation.</summary>
    [JsonIgnore] public IReadOnlyList<LayerLook> ResolvedLayers { get; private set; } = [];

    /// <summary>True when the theme looks the same frame to frame, so the engine can refresh it slowly.</summary>
    /// <remarks>False until the theme is validated, so an unvalidated theme is never under-refreshed.</remarks>
    [JsonIgnore] public bool IsStill { get; private set; }

    /// <summary>The parsed palette. Valid after <see cref="ThemeFile.Parse(byte[])"/>.</summary>
    [JsonIgnore] public IReadOnlyList<Rgb> Colors { get; private set; } = [Rgb.Black];

    /// <summary>What the whole theme looks like when no part overrides it.</summary>
    [JsonIgnore] public ThemeLook Look { get; private set; } = ThemeLook.Off;

    // Never changed in place: the engine thread may be reading it, so a re-validate swaps in a new one.
    Dictionary<DeviceKind, ThemeLook> _looks = [];

    internal void SetColors(IReadOnlyList<Rgb> colors) => Colors = colors;

    internal void SetLayers(IReadOnlyList<LayerLook> layers, bool still)
    {
        ResolvedLayers = layers;
        IsStill = still;
    }

    internal void SetLooks(ThemeLook main, Dictionary<DeviceKind, ThemeLook> byKind)
    {
        Look = main;
        Volatile.Write(ref _looks, new Dictionary<DeviceKind, ThemeLook>(byKind));
    }

    /// <summary>The look for one kind of device: its part override if the theme has one, else the main look. No allocation.</summary>
    public ThemeLook LookFor(DeviceKind kind) => Volatile.Read(ref _looks).TryGetValue(kind, out var l) ? l : Look;

    /// <summary>Maps a raw sensor reading to 0..1 using SensorMin/SensorMax.</summary>
    public double? Normalize(double? reading) =>
        reading is { } v && SensorMax > SensorMin ? Math.Clamp((v - SensorMin) / (SensorMax - SensorMin), 0, 1) : null;
}

/// <summary>A per-part override inside a theme. Every field is optional.</summary>
public sealed class ThemePart
{
    public List<string>? Palette { get; set; }
    public string? Effect { get; set; }
    public double? Speed { get; set; }
    public double? Brightness { get; set; }
    public double? Intensity { get; set; }
    public double? Direction { get; set; }
}

/// <summary>How a layer is combined with what is below it.</summary>
public enum BlendMode
{
    /// <summary>Covers what is below (by opacity and mask).</summary>
    Normal,
    /// <summary>Adds light; channels saturate at full.</summary>
    Add,
    /// <summary>Darkens: white keeps what is below, black turns it off.</summary>
    Multiply,
    /// <summary>Lightens softly: the inverse of multiplying the inverses.</summary>
    Screen,
    /// <summary>Brightest channel wins.</summary>
    Max,
}

/// <summary>
/// One layer of a theme. Every field is optional; what a layer leaves out comes from the theme. The
/// mask limits it to some LEDs: "all" (the default), device kinds ("keyboard", "fans"…, see
/// <see cref="ThemeFile.PartKeys"/>), device ids from the device database ("razer-blackwidow-v4"),
/// key names ("w", "f1", "num-enter") or key groups (see <see cref="LayerMasks.Groups"/>).
/// </summary>
public sealed class ThemeLayer
{
    public string? Effect { get; set; }
    public List<string>? Palette { get; set; }
    public double? Speed { get; set; }
    public double? Intensity { get; set; }
    public double? Direction { get; set; }
    /// <summary>0..1, default 1.</summary>
    public double Opacity { get; set; } = 1;
    /// <summary>normal (default), add, multiply, screen or max.</summary>
    public string Blend { get; set; } = "normal";
    public List<string>? Mask { get; set; }
}

/// <summary>A resolved layer, ready to render. <see cref="Mask"/> is empty for "all".</summary>
public sealed record LayerLook(ThemeLook Look, double Opacity, BlendMode Blend, IReadOnlyList<string> Mask);

/// <summary>A resolved, ready-to-render look: effect, colours and knobs. Immutable.</summary>
public sealed record ThemeLook(ILightingEffect Effect, IReadOnlyList<Rgb> Colors, double Speed, double Brightness, double Intensity, double Direction = 0)
{
    public static readonly ThemeLook Off = new(new StaticEffect(), [Rgb.Black], 0, 0, 0);

    /// <summary>Effects that look the same frame to frame, so they can be refreshed slowly.</summary>
    public bool IsStill => Effect.IsStill;
}

public sealed class ThemeException(string message) : Exception(message);

/// <summary>
/// Reads and validates theme files. Everything from outside (an imported file, a download) goes
/// through <see cref="Parse(byte[])"/>, which rejects anything that isn't a well-formed, size-limited theme.
/// </summary>
public static partial class ThemeFile
{
    /// <summary>Largest theme file accepted, in bytes. Real themes are well under 2 KB.</summary>
    public const int MaxBytes = 64 * 1024;
    public const int MaxColors = 16;
    public const int MaxLayers = 8;
    public const int MaxMaskEntries = 64;

    /// <summary>Sensor keys a theme may name. Hosts map these to real readings.</summary>
    public static readonly IReadOnlyList<string> SensorKeys = ["cpu.temp", "cpu.load", "cpu.power", "gpu.temp", "gpu.load", "fan.max"];

    /// <summary>Gallery groups, in display order.</summary>
    /// <summary>Theme parts and the kinds of device each one covers.</summary>
    public static readonly IReadOnlyDictionary<string, DeviceKind[]> PartKeys = new Dictionary<string, DeviceKind[]>
    {
        ["keyboard"] = [DeviceKind.Keyboard],
        ["mouse"] = [DeviceKind.Mouse],
        ["headset"] = [DeviceKind.Headset],
        ["fans"] = [DeviceKind.FanHub],
        ["motherboard"] = [DeviceKind.Motherboard],
        ["gpu"] = [DeviceKind.Gpu],
        ["memory"] = [DeviceKind.Memory],
        ["strips"] = [DeviceKind.LedStrip],
        ["cooler"] = [DeviceKind.Cooler],
        ["mousepad"] = [DeviceKind.Mousepad],
        ["monitor"] = [DeviceKind.Monitor],
        ["speakers"] = [DeviceKind.Speaker],
    };

    public static readonly IReadOnlyList<string> Categories = ["signature", "nature", "ambient", "party", "neon", "seasonal", "sensor"];

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        MaxDepth = 8,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip, // newer files may carry extra fields
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,47}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^@?[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex MaskPattern();

    /// <summary>Blend mode names as written in theme files.</summary>
    public static readonly IReadOnlyDictionary<string, BlendMode> BlendModes = new Dictionary<string, BlendMode>
    {
        ["normal"] = BlendMode.Normal,
        ["add"] = BlendMode.Add,
        ["multiply"] = BlendMode.Multiply,
        ["screen"] = BlendMode.Screen,
        ["max"] = BlendMode.Max,
    };

    /// <summary>True when <paramref name="id"/> is a legal theme id (also used for file names).</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    public static LightingTheme Parse(byte[] utf8)
    {
        if (utf8.Length > MaxBytes) throw new ThemeException($"Theme file is too large ({utf8.Length / 1024} KB, limit {MaxBytes / 1024} KB).");
        LightingTheme? t;
        try { t = JsonSerializer.Deserialize<LightingTheme>(utf8, Options); }
        catch (JsonException e) { throw new ThemeException($"Not a valid theme file: {e.Message}"); }
        if (t is null) throw new ThemeException("Theme file is empty.");
        Validate(t);
        return t;
    }

    public static LightingTheme Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    public static string Serialize(LightingTheme t) => JsonSerializer.Serialize(t, Options);

    /// <summary>Checks every field and fills <see cref="LightingTheme.Colors"/>. Throws <see cref="ThemeException"/>.</summary>
    public static void Validate(LightingTheme t)
    {
        if (t.Schema != LightingTheme.CurrentSchema)
            throw new ThemeException($"Theme schema {t.Schema} isn't supported (this version reads schema {LightingTheme.CurrentSchema}).");
        if (!IdPattern().IsMatch(t.Id ?? ""))
            throw new ThemeException("Theme id must be 2-48 characters: lowercase letters, digits and dashes.");
        t.Name = CleanText(t.Name, 60, "name", required: true);
        t.Author = CleanText(t.Author, 60, "author", required: false);
        t.Description = CleanText(t.Description, 240, "description", required: false);

        if (t.Palette is not { Count: > 0 } || t.Palette.Count > MaxColors)
            throw new ThemeException($"Theme palette needs 1 to {MaxColors} colours.");
        var colors = new List<Rgb>(t.Palette.Count);
        foreach (var p in t.Palette)
        {
            if (!Rgb.TryParse(p, out var c)) throw new ThemeException($"'{p}' isn't a #RRGGBB colour.");
            colors.Add(c);
        }
        t.Palette = colors.Select(c => c.ToString()).ToList();
        t.SetColors(colors);

        if (Effects.Find(t.Effect) is not { } effect)
            throw new ThemeException($"Unknown effect '{t.Effect}'. Known: {string.Join(", ", Effects.All.Select(e => e.Id))}.");
        t.Effect = effect.Id;
        if (!double.IsFinite(t.Speed) || !double.IsFinite(t.Brightness) || !double.IsFinite(t.Intensity) || !double.IsFinite(t.SensorMin) || !double.IsFinite(t.SensorMax)
            || !double.IsFinite(t.Direction))
            throw new ThemeException("Theme numbers must be finite.");
        t.Direction = NormalizeDegrees(t.Direction);
        t.Speed = Math.Clamp(t.Speed, 0, 1);
        t.Brightness = Math.Clamp(t.Brightness, 0, 1);
        t.Intensity = Math.Clamp(t.Intensity, 0, 1);
        t.Category = string.IsNullOrWhiteSpace(t.Category) ? null : t.Category.Trim().ToLowerInvariant();
        if (t.Category is not null && !Categories.Contains(t.Category))
            throw new ThemeException($"Unknown category '{t.Category}'. Known: {string.Join(", ", Categories)}.");

        var main = new ThemeLook(effect, colors, t.Speed, t.Brightness, t.Intensity, t.Direction);
        var byKind = new Dictionary<DeviceKind, ThemeLook>();
        bool anySensor = t.Effect == "sensor";
        if (t.Parts is { Count: > 0 })
        {
            if (t.Parts.Count > PartKeys.Count) throw new ThemeException("Too many theme parts.");
            var cleaned = new Dictionary<string, ThemePart>();
            var seen = new HashSet<string>(); // keys are compared after lowercasing: "GPU" and "gpu" collide
            foreach (var (rawKey, part) in t.Parts)
            {
                var key = (rawKey ?? "").Trim().ToLowerInvariant();
                if (!PartKeys.TryGetValue(key, out var kinds))
                    throw new ThemeException($"Unknown theme part '{rawKey}'. Known: {string.Join(", ", PartKeys.Keys)}.");
                if (!seen.Add(key)) throw new ThemeException($"Theme part '{key}' is given more than once.");
                if (part is null) continue;
                var look = ResolvePart(key, part, main);
                anySensor |= look.Effect is SensorEffect;
                cleaned[key] = part;
                foreach (var k in kinds) byKind[k] = look;
            }
            t.Parts = cleaned.Count > 0 ? cleaned : null;
        }
        else t.Parts = null;
        t.SetLooks(main, byKind);

        var layers = new List<LayerLook>();
        if (t.Layers is { Count: > 0 })
        {
            if (t.Parts is not null) throw new ThemeException("A theme with layers can't also have parts: give the layers masks instead.");
            if (t.Layers.Count > MaxLayers) throw new ThemeException($"A theme can have at most {MaxLayers} layers.");
            for (int i = 0; i < t.Layers.Count; i++)
            {
                var layer = t.Layers[i] ?? throw new ThemeException($"Layer {i + 1} is empty.");
                var look = ResolveLayer(i + 1, layer, main);
                anySensor |= look.Look.Effect is SensorEffect;
                layers.Add(look);
            }
        }
        else t.Layers = null;
        t.SetLayers(layers, layers.Count > 0 ? layers.All(l => l.Look.IsStill) : main.IsStill && t.Parts is null);

        if (anySensor)
        {
            if (t.Sensor is null || !SensorKeys.Contains(t.Sensor))
                throw new ThemeException($"The sensor effect needs \"sensor\" set to one of: {string.Join(", ", SensorKeys)}.");
            if (t.SensorMax <= t.SensorMin) throw new ThemeException("sensorMax must be greater than sensorMin.");
        }
        else t.Sensor = null;
    }

    static ThemeLook ResolvePart(string key, ThemePart p, ThemeLook main)
    {
        IReadOnlyList<Rgb> colors = main.Colors;
        if (p.Palette is not null)
        {
            if (p.Palette.Count is 0 or > MaxColors) throw new ThemeException($"Part '{key}' palette needs 1 to {MaxColors} colours.");
            var list = new List<Rgb>(p.Palette.Count);
            foreach (var c in p.Palette)
                list.Add(Rgb.TryParse(c, out var rgb) ? rgb : throw new ThemeException($"Part '{key}': '{c}' isn't a #RRGGBB colour."));
            p.Palette = list.Select(c => c.ToString()).ToList();
            colors = list;
        }
        var effect = main.Effect;
        if (p.Effect is not null)
        {
            effect = Effects.Find(p.Effect) ?? throw new ThemeException($"Part '{key}': unknown effect '{p.Effect}'.");
            p.Effect = effect.Id;
        }
        double Knob(double? v, double fallback, string name)
        {
            if (v is null) return fallback;
            if (!double.IsFinite(v.Value)) throw new ThemeException($"Part '{key}': {name} must be finite.");
            return Math.Clamp(v.Value, 0, 1);
        }
        p.Speed = p.Speed is null ? null : Knob(p.Speed, 0, "speed");
        p.Brightness = p.Brightness is null ? null : Knob(p.Brightness, 0, "brightness");
        p.Intensity = p.Intensity is null ? null : Knob(p.Intensity, 0, "intensity");
        if (p.Direction is { } dir && !double.IsFinite(dir)) throw new ThemeException($"Part '{key}': direction must be finite.");
        p.Direction = p.Direction is { } d ? NormalizeDegrees(d) : null;
        return new ThemeLook(effect, colors, p.Speed ?? main.Speed, p.Brightness ?? main.Brightness, p.Intensity ?? main.Intensity, p.Direction ?? main.Direction);
    }

    static LayerLook ResolveLayer(int n, ThemeLayer layer, ThemeLook main)
    {
        string where = $"Layer {n}";
        IReadOnlyList<Rgb> colors = main.Colors;
        if (layer.Palette is not null)
        {
            if (layer.Palette.Count is 0 or > MaxColors) throw new ThemeException($"{where} palette needs 1 to {MaxColors} colours.");
            var list = new List<Rgb>(layer.Palette.Count);
            foreach (var c in layer.Palette)
                list.Add(Rgb.TryParse(c, out var rgb) ? rgb : throw new ThemeException($"{where}: '{c}' isn't a #RRGGBB colour."));
            layer.Palette = list.Select(c => c.ToString()).ToList();
            colors = list;
        }
        var effect = main.Effect;
        if (layer.Effect is not null)
        {
            effect = Effects.Find(layer.Effect) ?? throw new ThemeException($"{where}: unknown effect '{layer.Effect}'.");
            layer.Effect = effect.Id;
        }
        double? Knob(double? v, string name)
        {
            if (v is null) return null;
            if (!double.IsFinite(v.Value)) throw new ThemeException($"{where}: {name} must be finite.");
            return v.Value;
        }
        layer.Speed = Knob(layer.Speed, "speed") is { } sp ? Math.Clamp(sp, 0, 1) : null;
        layer.Intensity = Knob(layer.Intensity, "intensity") is { } it ? Math.Clamp(it, 0, 1) : null;
        layer.Direction = Knob(layer.Direction, "direction") is { } dir ? NormalizeDegrees(dir) : null;
        layer.Opacity = Math.Clamp(Knob(layer.Opacity, "opacity")!.Value, 0, 1);
        var blendName = (layer.Blend ?? "normal").Trim().ToLowerInvariant();
        if (!BlendModes.TryGetValue(blendName, out var blend))
            throw new ThemeException($"{where}: unknown blend '{layer.Blend}'. Known: {string.Join(", ", BlendModes.Keys)}.");
        layer.Blend = blendName;

        var mask = new List<string>();
        if (layer.Mask is not null)
        {
            if (layer.Mask.Count > MaxMaskEntries) throw new ThemeException($"{where}: a mask can list at most {MaxMaskEntries} entries.");
            bool all = false;
            foreach (var raw in layer.Mask)
            {
                var m = (raw ?? "").Trim().ToLowerInvariant();
                if (!MaskPattern().IsMatch(m)) throw new ThemeException($"{where}: mask entry '{raw}' isn't a device, key or @group name.");
                if (m.StartsWith('@') && !LayerMasks.Groups.ContainsKey(m))
                    throw new ThemeException($"{where}: unknown key group '{m}'. Known: {string.Join(", ", LayerMasks.Groups.Keys)}.");
                if (m == "all") all = true;
                else if (!mask.Contains(m)) mask.Add(m);
            }
            if (all) mask.Clear();
            layer.Mask = mask.Count > 0 ? [.. mask] : null;
        }
        var look = new ThemeLook(effect, colors, layer.Speed ?? main.Speed, 1, layer.Intensity ?? main.Intensity, layer.Direction ?? main.Direction);
        return new LayerLook(look, layer.Opacity, blend, mask);
    }

    static double NormalizeDegrees(double d)
    {
        d %= 360;
        return d < 0 ? d + 360 : d;
    }

    static string CleanText(string? s, int max, string field, bool required)
    {
        s = (s ?? "").Trim();
        if (required && s.Length == 0) throw new ThemeException($"Theme {field} is required.");
        if (s.Length > max) throw new ThemeException($"Theme {field} is longer than {max} characters.");
        if (FindForbiddenChar(s) is { } bad) throw new ThemeException($"Theme {field} contains {Describe(bad)}, which isn't allowed.");
        return s;
    }

    /// <summary>
    /// The first character not allowed in display text: control characters and invisible formatting
    /// characters (bidi overrides and isolates, soft hyphen, zero-width space...). U+200D, the zero-width
    /// joiner that emoji sequences need, is allowed.
    /// </summary>
    public static char? FindForbiddenChar(string s)
    {
        foreach (var c in s)
            if (c != '\u200D' && (char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) return c;
        return null;
    }

    public static string Describe(char c) => $"the character U+{(int)c:X4}";
}
