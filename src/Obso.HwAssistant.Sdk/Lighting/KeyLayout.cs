using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// A keyboard's key geometry (<c>devices/layouts/&lt;id&gt;.json</c>): where each key is, in key
/// units, and which LED matrix cell lights it. Plain data, read through <see cref="KeyLayoutFile.Parse(byte[])"/>.
/// </summary>
public sealed class KeyLayout
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; } = CurrentSchema;
    /// <summary>Lowercase letters, digits and dashes; also the file name.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>
    /// True only when every key's matrix cell was checked on real hardware. Unverified layouts still
    /// work; a wrong cell just lights the wrong key.
    /// </summary>
    public bool Verified { get; set; }
    public string Notes { get; set; } = "";
    /// <summary>Where the facts came from.</summary>
    public string? Source { get; set; }
    /// <summary>Millimetres per key unit (1u), usually 19.05.</summary>
    public double Unit { get; set; } = LedLayout.KeyPitchMm;
    public MatrixSize Matrix { get; set; } = new();
    public List<KeySpec> Keys { get; set; } = [];
    /// <summary>Underglow LEDs, in order around the outline (clockwise from the bottom-left corner). Optional.</summary>
    public List<EdgeSpec>? Edge { get; set; }
}

/// <summary>Size of the LED matrix the keyboard's driver sends, row-major.</summary>
public sealed class MatrixSize
{
    public int Rows { get; set; }
    public int Cols { get; set; }
}

/// <summary>One key: its name, its matrix cell and its rectangle in key units (x right, y down).</summary>
public sealed class KeySpec
{
    /// <summary>Stable lowercase name, e.g. "esc", "f1", "w", "num-enter". Layer masks use it.</summary>
    public string Key { get; set; } = "";
    /// <summary>What is printed on the key, for the UI. Optional.</summary>
    public string? Label { get; set; }
    public int Row { get; set; }
    public int Col { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; } = 1;
    public double H { get; set; } = 1;
}

/// <summary>One underglow LED: its matrix cell and an optional name (default "underglow-N").</summary>
public sealed class EdgeSpec
{
    public string? Key { get; set; }
    public int Row { get; set; }
    public int Col { get; set; }
}

public sealed class KeyLayoutException(string message) : Exception(message);

/// <summary>Strict reader for key-geometry files: unknown fields, comments and oversized files are rejected.</summary>
public static partial class KeyLayoutFile
{
    public const int MaxBytes = 128 * 1024;
    public const int MaxCells = 1024;
    public const int MaxKeys = 512;
    public const int MaxEdge = 256;
    /// <summary>Largest key coordinate, in key units.</summary>
    public const double MaxCoordinate = 64;

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 8,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,63}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex KeyPattern();

    /// <summary>True when <paramref name="id"/> is a legal layout id (also the file name without .json).</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>True when <paramref name="key"/> is a legal key name.</summary>
    public static bool IsValidKey(string? key) => key is not null && KeyPattern().IsMatch(key);

    public static KeyLayout Parse(byte[] utf8)
    {
        ArgumentNullException.ThrowIfNull(utf8);
        if (utf8.Length > MaxBytes) throw new KeyLayoutException($"Layout file is too large ({utf8.Length / 1024} KB, limit {MaxBytes / 1024} KB).");
        KeyLayout? l;
        try { l = JsonSerializer.Deserialize<KeyLayout>(utf8, Options); }
        catch (JsonException e) { throw new KeyLayoutException($"Not a valid layout file: {e.Message}"); }
        if (l is null) throw new KeyLayoutException("Layout file is empty.");
        Validate(l);
        return l;
    }

    public static KeyLayout Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    public static void Validate(KeyLayout l)
    {
        ArgumentNullException.ThrowIfNull(l);
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        void Fail(string m) => throw new KeyLayoutException($"{(l.Id is { Length: > 0 } id && IdPattern().IsMatch(id) ? id : "layout")}: {m}");

        if (l.Schema != KeyLayout.CurrentSchema) Fail($"schema {l.Schema} isn't supported.");
        if (!IdPattern().IsMatch(l.Id ?? "")) Fail("id must be 2-64 characters: lowercase letters, digits and dashes.");
        l.Name = (l.Name ?? "").Trim();
        l.Notes = (l.Notes ?? "").Trim();
        if (l.Name.Length is 0 or > 80) Fail("name is required (at most 80 characters).");
        if (l.Notes.Length > 2000 || l.Source is { Length: > 300 }) Fail("text is too long.");
        if (ThemeFile.FindForbiddenChar(l.Name + l.Notes + (l.Source ?? "")) is { } bad) Fail($"text contains {ThemeFile.Describe(bad)}.");
        if (!double.IsFinite(l.Unit) || l.Unit is < 5 or > 40) Fail("unit must be 5-40 mm.");
        if (l.Matrix is not { } m || m.Rows is < 1 or > 32 || m.Cols is < 1 or > 64 || m.Rows * m.Cols > MaxCells)
            Fail($"matrix needs 1-32 rows and 1-64 columns, at most {MaxCells} cells.");
        if (l.Keys is not { Count: > 0 } || l.Keys.Count > MaxKeys) Fail($"needs 1 to {MaxKeys} keys.");
        if (l.Edge is { Count: > MaxEdge }) Fail($"at most {MaxEdge} edge LEDs.");

        var cells = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Cell(int row, int col, string what)
        {
            if (row < 0 || row >= m.Rows || col < 0 || col >= m.Cols) Fail($"{what} is outside the {m.Rows}x{m.Cols} matrix (row {row}, col {col}).");
            if (!cells.Add(row * m.Cols + col)) Fail($"{what} uses matrix cell (row {row}, col {col}) twice.");
        }
        foreach (var k in l.Keys)
        {
            if (k is null) Fail("a key is empty.");
            if (!KeyPattern().IsMatch(k.Key ?? "")) Fail($"key name '{k.Key}' must be 1-32 characters: lowercase letters, digits and dashes.");
            if (!names.Add(k.Key!)) Fail($"key '{k.Key}' is listed twice.");
            if (k.Label is { } label && (label.Length > 16 || ThemeFile.FindForbiddenChar(label) is not null)) Fail($"key '{k.Key}' has a bad label.");
            Cell(k.Row, k.Col, $"key '{k.Key}'");
            if (!double.IsFinite(k.X) || !double.IsFinite(k.Y) || k.X < 0 || k.Y < 0 || k.X > MaxCoordinate || k.Y > MaxCoordinate)
                Fail($"key '{k.Key}' position must be 0-{MaxCoordinate} key units.");
            if (!double.IsFinite(k.W) || !double.IsFinite(k.H) || k.W is <= 0 or > 16 || k.H is <= 0 or > 16)
                Fail($"key '{k.Key}' size must be above 0 and at most 16 key units.");
        }
        foreach (var e in l.Edge ?? [])
        {
            if (e is null) Fail("an edge LED is empty.");
            if (e.Key is not null)
            {
                if (!KeyPattern().IsMatch(e.Key)) Fail($"edge name '{e.Key}' must be 1-32 characters: lowercase letters, digits and dashes.");
                if (!names.Add(e.Key)) Fail($"name '{e.Key}' is listed twice.");
            }
            Cell(e.Row, e.Col, "an edge LED");
        }
        if (l.Edge is { Count: 0 }) l.Edge = null;
    }

}
