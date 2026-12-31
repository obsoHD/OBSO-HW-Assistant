using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class PcSceneTests
{
    static SceneDevice Device(DeviceKind kind, params (string Name, int Leds)[] zones) =>
        new(kind, new DeviceGeometry([.. zones.Select(z => LedLayout.Default(kind, z.Leds))]), null, [.. zones.Select(z => z.Name)]);

    static bool Inside(SceneRect outer, SceneRect r) =>
        r.X >= outer.X && r.Y >= outer.Y && r.Right <= outer.Right && r.Bottom <= outer.Bottom;

    [Fact]
    public void Every_zone_gets_a_place_in_device_and_zone_order_with_one_spot_per_led()
    {
        var keys = PreviewRigs.CompactKeyboard();
        var kb = LedLayout.FromKeys(keys);
        SceneDevice[] devices =
        [
            Device(DeviceKind.Gpu, ("Card", 1)),
            Device(DeviceKind.Motherboard, ("ARGB header 1", 60), ("ARGB header 2", 30), ("Board and 12 V headers", 7)),
            new(DeviceKind.Keyboard, new DeviceGeometry([kb]), keys, ["keys"]),
            Device(DeviceKind.Mouse, ("Mouse", 11)),
            Device(DeviceKind.FanHub, ("QX fan 1", 34)),
            Device(DeviceKind.Memory, ("Sticks", 10)),
            Device(DeviceKind.Headset, ("Cups", 2)),
            Device(DeviceKind.LedStrip, ("Strip", 40)),
            Device(DeviceKind.Other, ("Lamp", 3)),
            Device(DeviceKind.Cooler, ("Pump", 24), ("Logo", 1)),
            Device(DeviceKind.Mousepad, ("Edge", 15)),
            Device(DeviceKind.Monitor, ("Backlight", 40)),
            Device(DeviceKind.Speaker, ("Left", 8), ("Right", 8)),
        ];
        var picture = PcScene.Arrange(devices);
        var scene = picture.Zones;
        Assert.Equal(devices.SelectMany((d, i) => Enumerable.Range(0, d.Geometry.Zones.Count).Select(z => (i, z))), scene.Select(s => (s.Device, s.Zone)));
        var all = new SceneRect(0, 0, picture.Width, PcScene.Height);
        foreach (var z in scene)
        {
            var layout = devices[z.Device].Geometry.Zones[z.Zone];
            Assert.Equal(layout.Count, z.Leds.Length);
            Assert.True(Inside(all, z.Bounds), $"{z.Slot} is outside the picture");
            for (int i = 0; i < z.Leds.Length; i++)
            {
                Assert.Equal(layout.Leds[i].Present, z.Leds[i].W > 0); // a cell without a key isn't drawn
                if (z.Leds[i].W > 0) Assert.True(z.Leds[i].X > 0 && z.Leds[i].X < picture.Width && z.Leds[i].Y is > 0 and < PcScene.Height);
            }
        }
    }

    [Fact]
    public void Parts_go_where_they_sit_in_a_pc()
    {
        var picture = PcScene.Arrange([
            Device(DeviceKind.Motherboard, ("ARGB header 1", 60), ("ARGB header 2", 60), ("Board and 12 V headers", 4)),
            Device(DeviceKind.Gpu, ("Card", 1)), Device(DeviceKind.FanHub, ("QX fan 1", 34), ("LS strip", 20)), Device(DeviceKind.Mouse, ("Mouse", 11))]);
        var scene = picture.Zones;
        Assert.Equal([SceneSlot.Cooler, SceneSlot.CaseStrip, SceneSlot.Board, SceneSlot.Gpu, SceneSlot.Fan, SceneSlot.CaseStrip, SceneSlot.Mouse], scene.Select(s => s.Slot));
        foreach (var part in scene.Where(s => s.Slot != SceneSlot.Mouse)) Assert.True(Inside(picture.Case, part.Bounds), $"{part.Slot} is outside the case");
        Assert.True(scene[^1].Bounds.Y > picture.Case.Bottom); // in front of it, on the desk
    }

    static bool Overlap(SceneRect a, SceneRect b) =>
        a.X < b.Right - 0.01 && b.X < a.Right - 0.01 && a.Y < b.Bottom - 0.01 && b.Y < a.Bottom - 0.01;

    static void AssertApart(IReadOnlyList<SceneRect> rects, string what)
    {
        for (int i = 0; i < rects.Count; i++)
            for (int j = 0; j < i; j++)
                Assert.False(Overlap(rects[i], rects[j]), $"{what} {j} and {i} of {rects.Count} overlap");
    }

    [Fact]
    public void Any_number_of_fans_fits_in_the_case_without_overlapping()
    {
        for (int count = 1; count <= 40; count++)
        {
            var picture = PcScene.Arrange([Device(DeviceKind.FanHub, [.. Enumerable.Range(1, count).Select(i => ($"QX fan {i}", 34))])]);
            Assert.Equal(count, picture.Zones.Count);
            Assert.Equal(Math.Min(count, PcScene.FacingFans), picture.Zones.Count(z => z.Slot == SceneSlot.Fan));
            Assert.All(picture.Zones, z => Assert.True(Inside(picture.Case, z.Bounds)));
            AssertApart([.. picture.Zones.Select(z => z.Bounds)], "fans");
        }
    }

    [Theory]
    [InlineData(DeviceKind.Gpu)]
    [InlineData(DeviceKind.Memory)]
    [InlineData(DeviceKind.LedStrip)]
    [InlineData(DeviceKind.Keyboard)]
    [InlineData(DeviceKind.Mouse)]
    [InlineData(DeviceKind.Mousepad)]
    [InlineData(DeviceKind.Headset)]
    [InlineData(DeviceKind.Monitor)]
    [InlineData(DeviceKind.Speaker)]
    [InlineData(DeviceKind.Other)]
    public void Several_devices_of_one_kind_get_a_place_each(DeviceKind kind)
    {
        for (int count = 1; count <= 8; count++)
        {
            var picture = PcScene.Arrange([.. Enumerable.Range(0, count).Select(_ => Device(kind, ("a", 8), ("b", 3)))]);
            Assert.Equal(2 * count, picture.Zones.Count);
            Assert.All(picture.Zones, z => Assert.True(Inside(new(0, 0, picture.Width, PcScene.Height), z.Bounds)));
            AssertApart(kind == DeviceKind.LedStrip || kind == DeviceKind.Memory
                ? [.. picture.Zones.Select(z => z.Bounds)] : [.. picture.Zones.DistinctBy(z => z.Device).Select(z => z.Body)], kind.ToString());
        }
    }

    [Fact]
    public void Every_kind_of_device_has_a_place_of_its_own()
    {
        foreach (var kind in Enum.GetValues<DeviceKind>().Where(k => k != DeviceKind.Other))
            Assert.NotEqual(SceneSlot.Shelf, PcScene.Arrange([Device(kind, ("x", 4))]).Zones.Single().Slot);
    }

    [Fact]
    public void Random_pcs_always_get_a_complete_picture()
    {
        var random = new Random(7);
        var kinds = Enum.GetValues<DeviceKind>();
        string[] names = ["ARGB header 1", "Board and 12 V headers", "RGB LED 1 header", "QX fan 1", "LS adapter", "Pump", "Channel 1", ""];
        ConnectedPart?[] parts = [null, new(ConnectedKind.Cooler), new(ConnectedKind.Strip), new(ConnectedKind.Nothing), new(ConnectedKind.Fans, 3), new(ConnectedKind.Fans, 12)];
        for (int run = 0; run < 500; run++)
        {
            var devices = Enumerable.Range(0, random.Next(0, 14)).Select(_ =>
            {
                var d = Device(kinds[random.Next(kinds.Length)], [.. Enumerable.Range(0, random.Next(0, 6)).Select(_ => (names[random.Next(names.Length)], random.Next(0, 70)))]);
                return d with { Connected = [.. d.ZoneNames!.Select(_ => parts[random.Next(parts.Length)])] };
            }).ToList();
            var picture = PcScene.Arrange(devices);
            for (int d = 0; d < devices.Count; d++)
                for (int z = 0; z < devices[d].Geometry.Zones.Count; z++)
                {
                    var own = picture.Zones.Where(p => p.Device == d && p.Zone == z).ToList();
                    int n = devices[d].Geometry.Zones[z].Count;
                    if (own.Count == 0) { Assert.Equal(ConnectedKind.Nothing, devices[d].Connected![z]!.Value.Kind); continue; }
                    // Every LED exactly once, in order; further fans only repeat it
                    Assert.Equal(Enumerable.Range(0, n), own.Where(p => !p.Echo).SelectMany(p => Enumerable.Range(p.First, p.Leds.Length)));
                }
            foreach (var p in picture.Zones)
            {
                Assert.True(Inside(new(0, 0, picture.Width, PcScene.Height), p.Bounds) && p.Bounds.W > 0 && p.Bounds.H > 0, $"{p.Slot} in run {run}");
                Assert.All(p.Leds, l => Assert.True(double.IsFinite(l.X) && double.IsFinite(l.Y) && l.W > 0 && l.H > 0));
            }
        }
    }

    [Fact]
    public void What_the_user_says_is_connected_wins()
    {
        SceneDevice board = Device(DeviceKind.Motherboard, ("ARGB header 1", 60), ("ARGB header 2", 40), ("ARGB header 3", 40), ("Board and 12 V headers", 7));
        var scene = PcScene.Arrange([board with { Connected = [new(ConnectedKind.Fans, 3), null, new(ConnectedKind.Nothing), new(ConnectedKind.Nothing)] }]).Zones;
        // Three fans of 20 LEDs, the next header is then the likely cooler, nothing on the third, and the board's own LEDs can't be unplugged
        Assert.Equal([SceneSlot.Fan, SceneSlot.Fan, SceneSlot.Fan, SceneSlot.Cooler, SceneSlot.Board], scene.Select(z => z.Slot));
        Assert.Equal([(0, 20), (20, 20), (40, 20)], scene.Take(3).Select(z => (z.First, z.Leds.Length)));

        var second = PcScene.Arrange([board with { Connected = [null, new(ConnectedKind.Cooler), null, null] }]).Zones;
        Assert.Equal([SceneSlot.CaseStrip, SceneSlot.Cooler, SceneSlot.CaseStrip, SceneSlot.Board], second.Select(z => z.Slot));
    }

    [Fact]
    public void A_header_with_one_colour_lights_all_its_fans()
    {
        var scene = PcScene.Arrange([Device(DeviceKind.Motherboard, ("RGB LED 1 header", 1)) with { Connected = [new(ConnectedKind.Fans, 3)] }]).Zones;
        Assert.Equal([false, true, true], scene.Select(z => z.Echo));
        Assert.All(scene, z => Assert.Single(z.Leds));
    }

    [Fact]
    public void A_known_cooler_keeps_the_headers_from_being_taken_for_one()
    {
        var scene = PcScene.Arrange([Device(DeviceKind.Motherboard, ("ARGB header 1", 60)), Device(DeviceKind.Cooler, ("Pump", 24), ("Fan 1", 8), ("Fan 2", 8))]).Zones;
        Assert.Equal([SceneSlot.CaseStrip, SceneSlot.Cooler, SceneSlot.Fan, SceneSlot.Fan], scene.Select(z => z.Slot));
    }

    [Theory]
    [InlineData("cooler", ConnectedKind.Cooler, 1)]
    [InlineData(" Fans:12 ", ConnectedKind.Fans, 12)]
    [InlineData("strip", ConnectedKind.Strip, 1)]
    [InlineData("nothing", ConnectedKind.Nothing, 1)]
    public void Connected_parts_are_read_and_written(string text, ConnectedKind kind, int fans)
    {
        var part = ConnectedPart.Parse(text);
        Assert.Equal(new ConnectedPart(kind, fans), part);
        Assert.Equal(text.Trim().ToLowerInvariant(), part.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fans")]
    [InlineData("fans:0")]
    [InlineData("fans:13")]
    [InlineData("fans:-1")]
    [InlineData("fans:99999999999")]
    [InlineData("toaster")]
    public void Unknown_connected_parts_fall_back_to_the_guess(string? text) => Assert.Null(ConnectedPart.Parse(text));

    [Theory]
    [InlineData(DeviceKind.Motherboard, "ARGB header 1", true)]
    [InlineData(DeviceKind.Motherboard, "Addressable header", true)]
    [InlineData(DeviceKind.Motherboard, "Board and 12 V headers", false)]
    [InlineData(DeviceKind.Motherboard, "PCH", false)]
    [InlineData(DeviceKind.FanHub, "QX fan 1", false)]
    [InlineData(DeviceKind.FanHub, "LS adapter", true)]
    [InlineData(DeviceKind.FanHub, "Channel 1", true)]
    [InlineData(DeviceKind.Gpu, "Card", false)]
    public void Only_zones_that_light_something_plugged_in_can_be_chosen(DeviceKind kind, string zone, bool can) =>
        Assert.Equal(can, PcScene.CanChoose(kind, zone));

    [Fact]
    public void Two_keyboards_share_the_desk_and_empty_zones_are_harmless()
    {
        var scene = PcScene.Arrange([Device(DeviceKind.Keyboard, ("a", 22)), Device(DeviceKind.Keyboard, ("b", 22)), Device(DeviceKind.Gpu, ("none", 0)), Device(DeviceKind.FanHub)]).Zones;
        Assert.Equal(3, scene.Count);
        Assert.True(scene[0].Bounds.Right <= scene[1].Bounds.X);
        Assert.Empty(scene[2].Leds);
        Assert.Empty(PcScene.Arrange([]).Zones);
    }

    [Fact]
    public void An_ambient_sprite_is_a_faint_wash_without_a_lit_body()
    {
        var pixels = new int[40 * 40];
        new LedRaster(40, 40, [new LedSprite(20, 20, 4, 4, 1, 14, Ambient: true)]).Draw([new Rgb(255, 255, 255)], pixels);
        int centre = pixels[20 * 40 + 20] & 0xFF, near = pixels[20 * 40 + 27] & 0xFF;
        Assert.InRange(centre, 20, 80);
        Assert.InRange(near, 1, centre);
        Assert.Equal(0, pixels[0]);
    }
}
