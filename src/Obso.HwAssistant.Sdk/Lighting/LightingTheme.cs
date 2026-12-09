using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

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
    /// <summary>Gallery group, one of <see cref="ThemeFile.Categories"/>. Optional.</summary>
    public string? Category { get; set; }
    /// <summary>For the "sensor" effect: which reading drives the colour, e.g. "cpu.temp".</summary>
    public string? Sensor { get; set; }
    /// <summary>Sensor value shown as the first palette colour.</summary>
    public double SensorMin { get; set; } = 35;
    /// <summary>Sensor value shown as the last palette colour.</summary>
    public double SensorMax { get; set; } = 85;

    /// <summary>The parsed palette. Valid after <see cref="ThemeFile.Parse(byte[])"/>.</summary>
    [JsonIgnore] public IReadOnlyList<Rgb> Colors { get; private set; } = [Rgb.Black];

    internal void SetColors(IReadOnlyList<Rgb> colors) => Colors = colors;

    /// <summary>Maps a raw sensor reading to 0..1 using SensorMin/SensorMax.</summary>
    public double? Normalize(double? reading) =>
        reading is { } v && SensorMax > SensorMin ? Math.Clamp((v - SensorMin) / (SensorMax - SensorMin), 0, 1) : null;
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

    /// <summary>Sensor keys a theme may name. Hosts map these to real readings.</summary>
    public static readonly IReadOnlyList<string> SensorKeys = ["cpu.temp", "cpu.load", "cpu.power", "gpu.temp", "gpu.load", "fan.max"];

    /// <summary>Gallery groups, in display order.</summary>
    public static readonly IReadOnlyList<string> Categories = ["signature", "nature", "ambient", "party", "neon", "seasonal", "sensor"];

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        MaxDepth = 8,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip, // newer files may carry extra fields
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,47}$")]
    private static partial Regex IdPattern();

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
        if (!double.IsFinite(t.Speed) || !double.IsFinite(t.Brightness) || !double.IsFinite(t.Intensity) || !double.IsFinite(t.SensorMin) || !double.IsFinite(t.SensorMax))
            throw new ThemeException("Theme numbers must be finite.");
        t.Speed = Math.Clamp(t.Speed, 0, 1);
        t.Brightness = Math.Clamp(t.Brightness, 0, 1);
        t.Intensity = Math.Clamp(t.Intensity, 0, 1);
        t.Category = string.IsNullOrWhiteSpace(t.Category) ? null : t.Category.Trim().ToLowerInvariant();
        if (t.Category is not null && !Categories.Contains(t.Category))
            throw new ThemeException($"Unknown category '{t.Category}'. Known: {string.Join(", ", Categories)}.");

        if (t.Effect == "sensor")
        {
            if (t.Sensor is null || !SensorKeys.Contains(t.Sensor))
                throw new ThemeException($"The sensor effect needs \"sensor\" set to one of: {string.Join(", ", SensorKeys)}.");
            if (t.SensorMax <= t.SensorMin) throw new ThemeException("sensorMax must be greater than sensorMin.");
        }
        else t.Sensor = null;
    }

    static string CleanText(string? s, int max, string field, bool required)
    {
        s = (s ?? "").Trim();
        if (required && s.Length == 0) throw new ThemeException($"Theme {field} is required.");
        if (s.Length > max) throw new ThemeException($"Theme {field} is longer than {max} characters.");
        if (s.Any(char.IsControl)) throw new ThemeException($"Theme {field} contains control characters.");
        return s;
    }
}
