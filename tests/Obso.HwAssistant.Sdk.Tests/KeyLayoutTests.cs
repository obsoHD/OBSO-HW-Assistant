using System.Text.Json.Nodes;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class KeyLayoutTests
{
    static string LayoutsDir => Path.Combine(AppContext.BaseDirectory, "devices", "layouts");
    static string DevicesDir => Path.Combine(AppContext.BaseDirectory, "devices");

    static KeyLayout BlackWidow() => KeyLayoutFile.Parse(File.ReadAllBytes(Path.Combine(LayoutsDir, "razer-blackwidow-v4.json")));

    const string Minimal = """
        { "schema": 1, "id": "tiny", "name": "Tiny", "matrix": { "rows": 2, "cols": 3 },
          "keys": [ { "key": "a", "row": 0, "col": 0, "x": 0, "y": 0 },
                    { "key": "b", "row": 0, "col": 2, "x": 1, "y": 0, "w": 2 },
                    { "key": "c", "row": 1, "col": 1, "x": 0, "y": 1 } ] }
        """;

    static string With(Action<JsonObject> change)
    {
        var o = JsonNode.Parse(Minimal)!.AsObject();
        change(o);
        return o.ToJsonString();
    }

    [Fact]
    public void Every_shipped_layout_is_valid_and_named_after_its_id()
    {
        var files = Directory.GetFiles(LayoutsDir, "*.json");
        Assert.NotEmpty(files);
        foreach (var f in files)
            Assert.Equal(Path.GetFileNameWithoutExtension(f), KeyLayoutFile.Parse(File.ReadAllBytes(f)).Id);
    }

    [Fact]
    public void Every_device_layout_exists_and_fits_its_matrix()
    {
        foreach (var f in Directory.GetFiles(DevicesDir, "*.json"))
        {
            var e = DeviceDatabase.Parse(File.ReadAllBytes(f));
            if (e.Layout is null) continue;
            var path = Path.Combine(LayoutsDir, e.Layout + ".json");
            Assert.True(File.Exists(path), $"{e.Id}: layout file {e.Layout}.json is missing");
            var l = KeyLayoutFile.Parse(File.ReadAllBytes(path));
            Assert.Equal(e.Param("rows"), l.Matrix.Rows);
            Assert.Equal(e.Param("rowLength"), l.Matrix.Cols);
        }
    }

    [Fact]
    public void The_blackwidow_layout_is_marked_unverified_and_has_a_full_size_board()
    {
        var l = BlackWidow();
        Assert.False(l.Verified);
        Assert.Contains("8 x 23", l.Notes); // the open row-count question is written down
        var names = l.Keys.Select(k => k.Key).ToHashSet();
        foreach (var k in new[] { "esc", "f12", "grave", "backspace", "tab", "caps", "enter", "lshift", "rshift", "space", "up", "num-enter", "num0", "pgdn" })
            Assert.Contains(k, names);
        Assert.Equal(18, l.Edge!.Count);
    }

    [Fact]
    public void Keyboard_layout_puts_keys_where_they_physically_are()
    {
        var layout = LedLayout.FromKeys(BlackWidow());
        Assert.Equal(LayoutShape.Keys, layout.Shape);
        Assert.Equal(7 * 23, layout.Count);
        LedSpot Spot(string key) => layout.Leds.Single(s => s.Key == key);
        Assert.True(Spot("q").X < Spot("w").X && Spot("w").X < Spot("e").X);
        Assert.True(Spot("esc").Y < Spot("grave").Y && Spot("grave").Y < Spot("tab").Y && Spot("tab").Y < Spot("lctrl").Y);
        Assert.True(Spot("a").X > Spot("q").X); // ASDF row is staggered right of QWERTY
        Assert.True(Spot("num7").X > Spot("pgdn").X); // numpad right of the nav cluster
        Assert.InRange(Spot("space").X - Spot("b").X, -5f, 5f); // space bar sits under the middle letters
        // A cell without a key or underglow is not present: it will stay black.
        Assert.False(layout.Leds[0].Present); // row 0, col 0: no key in our layout
        Assert.False(layout.Leds[22].Present); // column 22 is unused
    }

    [Fact]
    public void Underglow_goes_around_the_outside_of_the_keys()
    {
        var layout = LedLayout.FromKeys(BlackWidow());
        var keys = layout.Leds.Where(s => s.Present && !s.Key!.StartsWith("underglow", StringComparison.Ordinal)).ToList();
        var glow = layout.Leds.Where(s => s.Key?.StartsWith("underglow", StringComparison.Ordinal) == true).ToList();
        Assert.Equal(18, glow.Count);
        float minX = keys.Min(s => s.X), maxX = keys.Max(s => s.X), minY = keys.Min(s => s.Y), maxY = keys.Max(s => s.Y);
        Assert.All(glow, g => Assert.True(g.X < minX || g.X > maxX || g.Y < minY || g.Y > maxY, $"{g.Key} is inside the key area"));
        Assert.All(layout.Leds.Where(s => s.Present), s => Assert.InRange(s.X, 0, layout.Width));
        Assert.All(layout.Leds.Where(s => s.Present), s => Assert.InRange(s.Y, 0, layout.Height));
    }

    [Fact]
    public void Minimal_layout_parses()
    {
        var l = KeyLayoutFile.Parse(Minimal);
        Assert.Equal(3, l.Keys.Count);
        var layout = LedLayout.FromKeys(l);
        Assert.Equal([true, false, true, false, true, false], layout.Leds.Select(s => s.Present));
        Assert.Equal((float)(2 * 19.05), layout.Leds[2].X, 3); // key "b" spans x 1..3, centre 2u
    }

    public static TheoryData<string> BadLayouts() => new()
    {
        "",
        "null",
        "[]",
        Minimal.Replace("\"schema\": 1", "\"schema\": 2"),
        Minimal.Replace("\"id\": \"tiny\"", "\"id\": \"../tiny\""),
        Minimal.Replace("\"name\": \"Tiny\"", "\"name\": \"\""),
        Minimal.Replace("\"key\": \"b\"", "\"key\": \"a\""),           // duplicate key name
        Minimal.Replace("\"key\": \"b\"", "\"key\": \"B key\""),       // bad key name
        Minimal.Replace("\"row\": 1, \"col\": 1", "\"row\": 0, \"col\": 0"), // two keys on one cell
        Minimal.Replace("\"row\": 1, \"col\": 1", "\"row\": 2, \"col\": 1"), // outside the matrix
        Minimal.Replace("\"row\": 1, \"col\": 1", "\"row\": 1, \"col\": -1"),
        Minimal.Replace("\"w\": 2", "\"w\": 0"),
        Minimal.Replace("\"w\": 2", "\"w\": 99"),
        Minimal.Replace("\"x\": 1,", "\"x\": -1,"),
        Minimal.Replace("\"x\": 1,", "\"x\": \"1\","),                 // numbers must be numbers
        Minimal.Replace("\"rows\": 2", "\"rows\": 0"),
        Minimal.Replace("\"rows\": 2", "\"rows\": 33"),
        Minimal.Replace("\"name\": \"Tiny\",", "\"name\": \"Tiny\", \"script\": \"x\","), // unknown field
        Minimal.Replace("\"name\": \"Tiny\",", "\"name\": \"Tiny\", // comment\n"),
        Minimal.Replace("\"y\": 1 } ]", "\"y\": 1 }, ]"),              // trailing comma
        Minimal.Replace("\"name\": \"Tiny\"", "\"name\": \"Ti\\u202Eny\""), // bidi override
        With(o => o["keys"] = new JsonArray()),
        With(o => o["unit"] = 500),
        With(o => o["edge"] = new JsonArray(new JsonObject { ["row"] = 0, ["col"] = 0 })), // edge on a key's cell
        With(o => o["edge"] = new JsonArray(new JsonObject { ["row"] = 1, ["col"] = 0, ["key"] = "a" })), // name taken
        With(o => o["matrix"] = new JsonObject { ["rows"] = 32, ["cols"] = 64 }), // more than 1024 cells
    };

    [Theory]
    [MemberData(nameof(BadLayouts))]
    public void Rejects_bad_layouts(string json) =>
        Assert.Throws<KeyLayoutException>(() => KeyLayoutFile.Parse(json));

    [Fact]
    public void Rejects_oversized_files()
    {
        var big = new byte[KeyLayoutFile.MaxBytes + 1];
        Assert.Throws<KeyLayoutException>(() => KeyLayoutFile.Parse(big));
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("Razer")]
    [InlineData("a/b")]
    public void Device_entries_reject_bad_layout_names(string layout)
    {
        var json = $$"""
            { "schema": 1, "id": "kb-x", "vendor": "V", "product": "P", "kind": "keyboard", "protocol": "razer-hid",
              "match": { "usb": ["1532:0287"] }, "layout": "{{layout}}" }
            """;
        Assert.Throws<DeviceDatabaseException>(() => DeviceDatabase.Parse(json));
    }

    [Fact]
    public void Geometry_for_the_blackwidow_uses_its_key_layout_and_falls_back_to_a_grid()
    {
        var entry = DeviceDatabase.Parse(File.ReadAllBytes(Path.Combine(DevicesDir, "razer-blackwidow-v4.json")));
        LightingZone[] zones = [new("Keys and underglow", 161)];
        var withKeys = DeviceGeometry.For(entry, zones, BlackWidow());
        Assert.Equal(LayoutShape.Keys, withKeys.Zones[0].Shape);
        Assert.Equal("razer-blackwidow-v4", withKeys.Id);
        Assert.Equal(LayoutShape.Matrix, DeviceGeometry.For(entry, zones, null).Zones[0].Shape);
        // A layout that doesn't match the zone is not used.
        Assert.Equal(LayoutShape.Strip, DeviceGeometry.For(entry, [new("Odd", 50)], BlackWidow()).Zones[0].Shape);
    }
}
