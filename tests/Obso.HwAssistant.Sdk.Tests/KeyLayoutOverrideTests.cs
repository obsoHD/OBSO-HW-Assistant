using System.Text;
using Obso.HwAssistant.Sdk.IO;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public sealed class KeyLayoutOverrideTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "obso-layouts-" + Guid.NewGuid().ToString("N"));
    string Folder => Path.Combine(_root, "ObsoHwAssistant", KeyLayoutOverrides.FolderName);

    public KeyLayoutOverrideTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* temp cleanup is best effort */ }
    }

    static KeyLayout Shipped() => KeyLayoutFile.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", "layouts", "razer-blackwidow-v4.json")));

    /// <summary>The shipped layout with esc and grave swapped, as a calibration would produce.</summary>
    static KeyLayout Calibrated()
    {
        var s = new KeyCalibration(Shipped());
        s.RecordNotAKey();          // (0,0)
        s.RecordKey("grave");       // (0,1): esc's cell
        return s.BuildLayout(new DateOnly(2026, 12, 9));
    }

    static byte[] Bytes(KeyLayout l) => Encoding.UTF8.GetBytes(KeyLayoutOverrides.Serialize(l));

    [Fact]
    public void A_valid_override_wins_over_the_shipped_layout()
    {
        var chosen = KeyLayoutOverrides.Choose(Shipped(), Bytes(Calibrated()));
        Assert.True(chosen.IsOverride);
        Assert.Null(chosen.Problem);
        Assert.Equal((0, 1), chosen.Layout!.Keys.Where(k => k.Key == "grave").Select(k => (k.Row, k.Col)).Single());
    }

    [Fact]
    public void No_override_means_the_shipped_layout()
    {
        var shipped = Shipped();
        var chosen = KeyLayoutOverrides.Choose(shipped, null);
        Assert.Same(shipped, chosen.Layout);
        Assert.False(chosen.IsOverride);
        Assert.Null(chosen.Problem);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{ \"schema\": 1, \"id\": \"razer-blackwidow-v4\" }")]
    [InlineData("{ \"schema\": 1, \"id\": \"razer-blackwidow-v4\", \"name\": \"x\", \"matrix\": { \"rows\": 7, \"cols\": 23 }, \"keys\": [ { \"key\": \"a\", \"row\": 0, \"col\": 0, \"x\": 0, \"y\": 0 } ], \"extra\": 1 }")]
    public void An_invalid_override_falls_back_with_a_reason(string json)
    {
        var shipped = Shipped();
        var chosen = KeyLayoutOverrides.Choose(shipped, Encoding.UTF8.GetBytes(json));
        Assert.Same(shipped, chosen.Layout);
        Assert.False(chosen.IsOverride);
        Assert.NotNull(chosen.Problem);
    }

    [Fact]
    public void An_override_for_another_layout_or_matrix_size_is_not_used()
    {
        var shipped = Shipped();
        var other = Calibrated();
        other.Id = "some-other-board";
        Assert.False(KeyLayoutOverrides.Choose(shipped, Bytes(other)).IsOverride);

        var bigger = Calibrated();
        bigger.Matrix.Rows = 8;
        var chosen = KeyLayoutOverrides.Choose(shipped, Bytes(bigger));
        Assert.False(chosen.IsOverride);
        Assert.Contains("8x23", chosen.Problem);
    }

    [Fact]
    public void An_oversized_override_is_rejected_by_the_strict_parser()
    {
        var padded = KeyLayoutOverrides.Serialize(Calibrated()).TrimEnd();
        padded = padded[..^1] + new string(' ', KeyLayoutFile.MaxBytes) + "}";
        Assert.False(KeyLayoutOverrides.Choose(Shipped(), Encoding.UTF8.GetBytes(padded)).IsOverride);
    }

    [Fact]
    public void Save_load_and_reset_round_trip_through_the_folder()
    {
        var shipped = Shipped();
        Assert.False(KeyLayoutOverrides.Load(_root, Folder, shipped).IsOverride); // nothing saved yet

        KeyLayoutOverrides.Save(_root, Folder, Calibrated());
        Assert.True(File.Exists(Path.Combine(Folder, "razer-blackwidow-v4.json")));
        var loaded = KeyLayoutOverrides.Load(_root, Folder, shipped);
        Assert.True(loaded.IsOverride);
        Assert.Equal((0, 1), loaded.Layout!.Keys.Where(k => k.Key == "grave").Select(k => (k.Row, k.Col)).Single());

        Assert.True(KeyLayoutOverrides.Delete(_root, Folder, shipped.Id));
        Assert.False(KeyLayoutOverrides.Load(_root, Folder, shipped).IsOverride);
        Assert.False(KeyLayoutOverrides.Delete(_root, Folder, shipped.Id));
    }

    [Fact]
    public void A_broken_file_on_disk_falls_back_to_the_shipped_layout()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "razer-blackwidow-v4.json"), "{ \"schema\": 1, // comment\n }");
        var chosen = KeyLayoutOverrides.Load(_root, Folder, Shipped());
        Assert.False(chosen.IsOverride);
        Assert.NotNull(chosen.Layout);
        Assert.NotNull(chosen.Problem);
    }

    [Fact]
    public void A_file_larger_than_the_limit_is_not_read()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, "razer-blackwidow-v4.json"), new byte[KeyLayoutFile.MaxBytes + 1]);
        Assert.Throws<SafeFileException>(() => KeyLayoutOverrides.Read(_root, Folder, "razer-blackwidow-v4"));
        var chosen = KeyLayoutOverrides.Load(_root, Folder, Shipped());
        Assert.False(chosen.IsOverride);
        Assert.Contains("couldn't be read", chosen.Problem);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("UPPER")]
    public void Illegal_ids_never_become_paths(string id) =>
        Assert.Throws<KeyLayoutException>(() => KeyLayoutOverrides.PathFor(Folder, id));

    [Fact]
    public void Serialized_layouts_parse_strictly_and_leave_out_empty_fields()
    {
        var json = KeyLayoutOverrides.Serialize(Calibrated());
        Assert.DoesNotContain("null", json);
        var back = KeyLayoutFile.Parse(json);
        Assert.Equal(Calibrated().Keys.Count, back.Keys.Count);
    }
}
