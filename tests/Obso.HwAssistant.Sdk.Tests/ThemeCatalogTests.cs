using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class ThemeCatalogTests
{
    const string ThemeJson = """{ "schema": 1, "id": "test-theme", "name": "Test", "palette": ["#FF0000"], "effect": "static" }""";

    static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    static JsonObject Entry(byte[]? data = null, string id = "test-theme")
    {
        data ??= Encoding.UTF8.GetBytes(ThemeJson);
        return new JsonObject
        {
            ["id"] = id, ["name"] = "Test", ["author"] = "me", ["description"] = "d", ["category"] = "nature", ["effect"] = "static",
            ["file"] = $"themes/{id}.json", ["sha256"] = Sha(data), ["size"] = data.Length,
        };
    }

    static byte[] Index(params JsonObject[] entries)
    {
        var arr = new JsonArray();
        foreach (var e in entries) arr.Add(e);
        return Encoding.UTF8.GetBytes(new JsonObject { ["schema"] = 1, ["themes"] = arr }.ToJsonString());
    }

    static byte[] Index(Action<JsonObject> edit)
    {
        var e = Entry();
        edit(e);
        return Index(e);
    }

    [Fact]
    public void Parses_a_valid_index()
    {
        var list = ThemeCatalog.Parse(Index(Entry()));
        var e = Assert.Single(list);
        Assert.Equal("test-theme", e.Id);
        Assert.Equal("themes/test-theme.json", e.File);
        Assert.Equal("nature", e.Category);
    }

    [Fact]
    public void Empty_theme_list_is_fine() => Assert.Empty(ThemeCatalog.Parse(Encoding.UTF8.GetBytes("""{ "schema": 1, "themes": [] }""")));

    [Theory]
    [InlineData("""{ "schema": 2, "themes": [] }""")]
    [InlineData("""{ "themes": [] }""")]
    [InlineData("""{ "schema": 1 }""")]
    [InlineData("""{ "schema": 1, "themes": [ null ] }""")]
    [InlineData("""{ "schema": "1", "themes": [] }""")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("")]
    public void Rejects_malformed_index(string json) =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Rejects_index_over_size_limit() =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(new byte[ThemeCatalog.MaxIndexBytes + 1]));

    [Fact]
    public void Rejects_more_than_500_entries()
    {
        var arr = new JsonArray();
        for (int i = 0; i < ThemeCatalog.MaxEntries + 1; i++) arr.Add(Entry(id: $"theme-{i}"));
        var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["schema"] = 1, ["themes"] = arr }.ToJsonString());
        Assert.True(bytes.Length < ThemeCatalog.MaxIndexBytes, "test index must stay under the size limit so the count check is what fires");
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(bytes));
    }

    [Fact]
    public void Accepts_exactly_500_entries()
    {
        var arr = new JsonArray();
        for (int i = 0; i < ThemeCatalog.MaxEntries; i++) arr.Add(Entry(id: $"t-{i}"));
        Assert.Equal(500, ThemeCatalog.Parse(Encoding.UTF8.GetBytes(new JsonObject { ["schema"] = 1, ["themes"] = arr }.ToJsonString())).Count);
    }

    [Fact]
    public void Rejects_duplicate_ids() =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(Entry(), Entry())));

    [Theory]
    [InlineData("../evil")]
    [InlineData("Upper")]
    [InlineData("a")]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("-leading")]
    public void Rejects_bad_ids(string id) =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => { e["id"] = id; e["file"] = $"themes/{id}.json"; })));

    [Theory]
    [InlineData("themes/../test-theme.json")]
    [InlineData("../themes/test-theme.json")]
    [InlineData("/themes/test-theme.json")]
    [InlineData("C:/themes/test-theme.json")]
    [InlineData("C:\\themes\\test-theme.json")]
    [InlineData("themes\\test-theme.json")]
    [InlineData("themes/test-theme.json/")]
    [InlineData("themes/other.json")]
    [InlineData("test-theme.json")]
    [InlineData("themes/sub/test-theme.json")]
    [InlineData("https://evil.example/test-theme.json")]
    [InlineData("//evil.example/themes/test-theme.json")]
    [InlineData("themes/test-theme.json?x=1")]
    [InlineData("themes/test-theme.json#x")]
    [InlineData("themes/Test-Theme.json")]
    [InlineData("")]
    public void Rejects_any_file_path_but_themes_slash_id(string file) =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["file"] = file)));

    [Fact]
    public void Rejects_missing_file_path() =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e.Remove("file"))));

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("ZZZZ6AB7A5C8F2C3B2E1D0F9E8D7C6B5A4938271605F4E3D2C1B0A99887766AA")]
    [InlineData("2A09DB4CAB5F5D80B190107A26D4A5014FF91F16A1577A19A22A5C075E77D68C")] // upper-case is not accepted
    [InlineData("2a09db4cab5f5d80b190107a26d4a5014ff91f16a1577a19a22a5c075e77d68c00")]
    public void Rejects_bad_hashes(string hash) =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["sha256"] = hash)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(64 * 1024 + 1)]
    [InlineData(int.MaxValue)]
    public void Rejects_bad_sizes(int size) =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["size"] = size)));

    [Fact]
    public void Rejects_size_that_overflows() =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Encoding.UTF8.GetBytes(
            """{ "schema": 1, "themes": [ { "id": "test-theme", "name": "T", "effect": "static", "file": "themes/test-theme.json", "sha256": "2a09db4cab5f5d80b190107a26d4a5014ff91f16a1577a19a22a5c075e77d68c", "size": 99999999999999999999 } ] }""")));

    [Fact]
    public void Rejects_unknown_category() =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["category"] = "malware")));

    [Fact]
    public void Rejects_empty_name() =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["name"] = "  ")));

    [Fact]
    public void Rejects_overlong_text()
    {
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["name"] = new string('x', 61))));
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["author"] = new string('x', 61))));
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["description"] = new string('x', 241))));
    }

    [Fact]
    public void Rejects_control_characters() =>
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["description"] = "line1\nline2")));

    [Theory]
    [InlineData("evil‮txt.exe")] // right-to-left override
    [InlineData("zero​width")]
    [InlineData("isolate⁦x")]
    public void Rejects_unicode_formatting_characters(string text)
    {
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["name"] = text)));
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["author"] = text)));
        Assert.Throws<CatalogException>(() => ThemeCatalog.Parse(Index(e => e["description"] = text)));
        Assert.Throws<ThemeException>(() => ThemeFile.Parse($$"""{ "schema": 1, "id": "ok-id", "name": "{{text}}", "palette": ["#000000"], "effect": "static" }"""));
    }

    [Fact]
    public void Allows_zero_width_joiner_but_names_the_bad_character()
    {
        var family = "\U0001F468\u200D\U0001F469";
        Assert.Equal(family, ThemeFile.Parse($$"""{ "schema": 1, "id": "ok-id", "name": "{{family}}", "palette": ["#000000"], "effect": "static" }""").Name);
        Assert.Contains("U+202E", Assert.Throws<ThemeException>(() => ThemeFile.Parse("{ \"schema\": 1, \"id\": \"ok-id\", \"name\": \"a\u202Eb\", \"palette\": [\"#000000\"], \"effect\": \"static\" }")).Message);
        Assert.Throws<ThemeException>(() => ThemeFile.Parse("{ \"schema\": 1, \"id\": \"ok-id\", \"name\": \"soft\u00ADhyphen\", \"palette\": [\"#000000\"], \"effect\": \"static\" }"));
        foreach (var c in new[] { '\u202A', '\u2066', '\u2069', '\u200E', '\u200F' })
            Assert.NotNull(ThemeFile.FindForbiddenChar($"x{c}"));
    }

    [Fact]
    public void Verify_accepts_a_matching_file()
    {
        var data = Encoding.UTF8.GetBytes(ThemeJson);
        var entry = ThemeCatalog.Parse(Index(Entry(data))).Single();
        Assert.Equal("test-theme", ThemeCatalog.Verify(entry, data).Id);
    }

    [Fact]
    public void Verify_rejects_a_changed_file()
    {
        var data = Encoding.UTF8.GetBytes(ThemeJson);
        var entry = ThemeCatalog.Parse(Index(Entry(data))).Single();
        var tampered = Encoding.UTF8.GetBytes(ThemeJson.Replace("#FF0000", "#00FF00")); // same length, different bytes
        Assert.Equal(data.Length, tampered.Length);
        var ex = Assert.Throws<CatalogException>(() => ThemeCatalog.Verify(entry, tampered));
        Assert.Contains("did not match the catalog", ex.Message);
    }

    [Fact]
    public void Verify_rejects_a_different_size()
    {
        var data = Encoding.UTF8.GetBytes(ThemeJson);
        var entry = ThemeCatalog.Parse(Index(Entry(data))).Single();
        Assert.Throws<CatalogException>(() => ThemeCatalog.Verify(entry, [.. data, (byte)' ']));
    }

    [Fact]
    public void Verify_rejects_a_file_over_64_KiB_even_if_the_hash_matches()
    {
        var big = new byte[ThemeFile.MaxBytes + 1];
        var entry = new CatalogEntry("test-theme", "T", "", "", "", "static", "themes/test-theme.json", Sha(big), big.Length);
        Assert.Throws<CatalogException>(() => ThemeCatalog.Verify(entry, big));
    }

    [Fact]
    public void Verify_rejects_a_file_that_is_not_a_valid_theme_even_if_the_hash_matches()
    {
        var junk = Encoding.UTF8.GetBytes("""{ "schema": 1, "id": "test-theme", "name": "T", "palette": ["#FF0000"], "effect": "run-script" }""");
        var entry = new CatalogEntry("test-theme", "T", "", "", "", "static", "themes/test-theme.json", Sha(junk), junk.Length);
        Assert.Throws<CatalogException>(() => ThemeCatalog.Verify(entry, junk));
    }

    [Fact]
    public void Verify_rejects_a_theme_whose_id_differs_from_the_entry()
    {
        var data = Encoding.UTF8.GetBytes(ThemeJson);
        var entry = new CatalogEntry("other-theme", "T", "", "", "", "static", "themes/other-theme.json", Sha(data), data.Length);
        Assert.Throws<CatalogException>(() => ThemeCatalog.Verify(entry, data));
    }

    // ---- the shipped catalog in this repo ----

    static string CatalogDir => Path.Combine(AppContext.BaseDirectory, "catalog");

    [Fact]
    public void Shipped_index_parses_and_matches_the_files()
    {
        var entries = ThemeCatalog.Parse(File.ReadAllBytes(Path.Combine(CatalogDir, "index.json")));
        Assert.NotEmpty(entries);
        Assert.Equal(entries.Count, entries.Select(e => e.Id).Distinct().Count());

        var builtIn = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "themes"), "*.json")
            .Select(f => ThemeFile.Parse(File.ReadAllBytes(f)).Id).ToHashSet();
        var onDisk = Directory.GetFiles(Path.Combine(CatalogDir, "themes"), "*.json").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(entries.Select(e => Path.GetFileName(e.File)).Order(), onDisk); // no unlisted files, no missing ones

        foreach (var e in entries)
        {
            Assert.DoesNotContain(e.Id, builtIn); // would be refused on install
            var data = File.ReadAllBytes(Path.Combine(CatalogDir, e.File.Replace('/', Path.DirectorySeparatorChar)));
            Assert.Equal(e.Size, data.Length);
            Assert.Equal(e.Sha256, Sha(data));
            var theme = ThemeCatalog.Verify(e, data); // parses with ThemeFile.Parse and checks the id
            Assert.Equal(e.Name, theme.Name);
            Assert.Equal(e.Effect, theme.Effect);
            Assert.Equal(e.Category, theme.Category ?? "");
        }
    }
}
