using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>One theme listed in the catalog index. Every field has been validated by <see cref="ThemeCatalog.Parse"/>.</summary>
public sealed record CatalogEntry(
    string Id, string Name, string Author, string Description, string Category, string Effect,
    string File, string Sha256, int Size);

/// <summary>The catalog index or a downloaded file was rejected. The message is safe to show to the user.</summary>
public sealed class CatalogException(string message) : Exception(message);

/// <summary>
/// The downloadable theme catalog: an index (<c>catalog/index.json</c>) listing themes with their
/// SHA-256 and size. This type is pure: it parses and verifies bytes, it never touches the network
/// or the disk. Nothing in the index can point anywhere but <c>themes/&lt;id&gt;.json</c> next to it.
/// </summary>
public static partial class ThemeCatalog
{
    public const int CurrentSchema = 1;
    /// <summary>Largest index accepted, in bytes.</summary>
    public const int MaxIndexBytes = 256 * 1024;
    /// <summary>Most entries an index may list.</summary>
    public const int MaxEntries = 500;

    const string NotSaved = "This theme did not match the catalog and was not saved.";

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 8,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex HashPattern();

    sealed class RawIndex
    {
        public int Schema { get; set; }
        public List<RawEntry?>? Themes { get; set; }
    }

    sealed class RawEntry
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Author { get; set; }
        public string? Description { get; set; }
        public string? Category { get; set; }
        public string? Effect { get; set; }
        public string? File { get; set; }
        public string? Sha256 { get; set; }
        [JsonNumberHandling(JsonNumberHandling.Strict)] public long Size { get; set; }
    }

    /// <summary>The only path an entry for <paramref name="id"/> may use.</summary>
    public static string FilePathFor(string id) => $"themes/{id}.json";

    /// <summary>Parses and strictly validates a catalog index. Throws <see cref="CatalogException"/>.</summary>
    public static IReadOnlyList<CatalogEntry> Parse(byte[] utf8)
    {
        if (utf8.Length > MaxIndexBytes) throw new CatalogException($"The catalog index is too large (limit {MaxIndexBytes / 1024} KB).");
        RawIndex? raw;
        try { raw = JsonSerializer.Deserialize<RawIndex>(utf8, Options); }
        catch (JsonException e) { throw new CatalogException($"The catalog index isn't valid: {e.Message}"); }
        if (raw is null) throw new CatalogException("The catalog index is empty.");
        if (raw.Schema != CurrentSchema)
            throw new CatalogException($"The catalog uses schema {raw.Schema}, which this version doesn't understand. Update the app to see it.");
        if (raw.Themes is null) throw new CatalogException("The catalog index has no theme list.");
        if (raw.Themes.Count > MaxEntries) throw new CatalogException($"The catalog lists more than {MaxEntries} themes.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<CatalogEntry>(raw.Themes.Count);
        foreach (var e in raw.Themes)
        {
            if (e is null) throw new CatalogException("The catalog has an empty entry.");
            var id = e.Id ?? "";
            if (!ThemeFile.IsValidId(id)) throw new CatalogException($"The catalog has an entry with an invalid id '{Shorten(id)}'.");
            if (!seen.Add(id)) throw new CatalogException($"The catalog lists '{id}' more than once.");
            // The path is never used as given: it must be exactly themes/<id>.json, so no "..", no
            // absolute path, no URL and no other host can get through.
            if (e.File != FilePathFor(id)) throw new CatalogException($"Catalog entry '{id}' has an unexpected file path.");
            if (e.Sha256 is null || !HashPattern().IsMatch(e.Sha256)) throw new CatalogException($"Catalog entry '{id}' has an invalid SHA-256.");
            if (e.Size is < 1 or > ThemeFile.MaxBytes) throw new CatalogException($"Catalog entry '{id}' has an invalid size.");
            var category = (e.Category ?? "").Trim().ToLowerInvariant();
            if (category.Length > 0 && !ThemeFile.Categories.Contains(category)) throw new CatalogException($"Catalog entry '{id}' has an unknown category.");
            entries.Add(new CatalogEntry(
                id,
                Text(e.Name, 60, id, "name", required: true),
                Text(e.Author, 60, id, "author", required: false),
                Text(e.Description, 240, id, "description", required: false),
                category,
                Text(e.Effect, 32, id, "effect", required: true),
                e.File, e.Sha256, (int)e.Size));
        }
        return entries;
    }

    /// <summary>
    /// Checks a downloaded theme file against its index entry: size limit, exact size, SHA-256, then the
    /// normal theme validation, and that the theme's own id is the entry's id. Returns the parsed theme.
    /// Throws <see cref="CatalogException"/>.
    /// </summary>
    public static LightingTheme Verify(CatalogEntry entry, byte[] data)
    {
        if (data.Length > ThemeFile.MaxBytes || data.Length != entry.Size) throw new CatalogException(NotSaved);
        var hash = Convert.ToHexStringLower(SHA256.HashData(data));
        if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(hash), System.Text.Encoding.ASCII.GetBytes(entry.Sha256)))
            throw new CatalogException(NotSaved);
        LightingTheme theme;
        try { theme = ThemeFile.Parse(data); }
        catch (ThemeException e) { throw new CatalogException($"{NotSaved} ({e.Message})"); }
        if (theme.Id != entry.Id) throw new CatalogException(NotSaved);
        return theme;
    }

    static string Text(string? s, int max, string id, string field, bool required)
    {
        s = (s ?? "").Trim();
        if (required && s.Length == 0) throw new CatalogException($"Catalog entry '{id}' has no {field}.");
        if (s.Length > max) throw new CatalogException($"Catalog entry '{id}': {field} is too long.");
        if (s.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) throw new CatalogException($"Catalog entry '{id}': {field} has control or formatting characters.");
        return s;
    }

    static string Shorten(string s) => s.Length <= 30 ? s : s[..30] + "…";
}
