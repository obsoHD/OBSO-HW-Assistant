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
        ];
        var scene = PcScene.Arrange(devices);
        Assert.Equal(devices.SelectMany((d, i) => Enumerable.Range(0, d.Geometry.Zones.Count).Select(z => (i, z))), scene.Select(s => (s.Device, s.Zone)));
        var all = new SceneRect(0, 0, PcScene.Width, PcScene.Height);
        foreach (var z in scene)
        {
            var layout = devices[z.Device].Geometry.Zones[z.Zone];
            Assert.Equal(layout.Count, z.Leds.Length);
            Assert.True(Inside(all, z.Bounds), $"{z.Slot} is outside the picture");
            for (int i = 0; i < z.Leds.Length; i++)
            {
                Assert.Equal(layout.Leds[i].Present, z.Leds[i].W > 0); // a cell without a key isn't drawn
                if (z.Leds[i].W > 0) Assert.True(z.Leds[i].X is > 0 and < PcScene.Width && z.Leds[i].Y is > 0 and < PcScene.Height);
            }
        }
    }

    [Fact]
    public void Parts_go_where_they_sit_in_a_pc()
    {
        var scene = PcScene.Arrange([
            Device(DeviceKind.Motherboard, ("ARGB header 1", 60), ("ARGB header 2", 60), ("Board and 12 V headers", 4)),
            Device(DeviceKind.Gpu, ("Card", 1)), Device(DeviceKind.FanHub, ("QX fan 1", 34), ("LS strip", 20)), Device(DeviceKind.Mouse, ("Mouse", 11))]);
        Assert.Equal([SceneSlot.Cooler, SceneSlot.CaseStrip, SceneSlot.Board, SceneSlot.Gpu, SceneSlot.Fan, SceneSlot.CaseStrip, SceneSlot.Mouse], scene.Select(s => s.Slot));
        foreach (var part in scene.Where(s => s.Slot != SceneSlot.Mouse)) Assert.True(Inside(PcScene.Case, part.Bounds), $"{part.Slot} is outside the case");
        Assert.True(scene[^1].Bounds.Y > PcScene.Case.Bottom); // in front of it, on the desk
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(9)]
    public void Fans_do_not_overlap_and_stay_in_the_case(int count)
    {
        var scene = PcScene.Arrange([Device(DeviceKind.FanHub, [.. Enumerable.Range(1, count).Select(i => ($"QX fan {i}", 34))])]);
        Assert.Equal(Math.Min(count, PcScene.FacingFans), scene.Count(s => s.Slot == SceneSlot.Fan));
        for (int i = 0; i < count; i++)
        {
            var a = scene[i].Bounds;
            Assert.True(Inside(PcScene.Case, a));
            for (int j = 0; j < i; j++)
            {
                var b = scene[j].Bounds;
                Assert.False(a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom, $"fans {j} and {i} overlap");
            }
        }
    }

    [Fact]
    public void Two_keyboards_share_the_desk_and_empty_zones_are_harmless()
    {
        var scene = PcScene.Arrange([Device(DeviceKind.Keyboard, ("a", 22)), Device(DeviceKind.Keyboard, ("b", 22)), Device(DeviceKind.Gpu, ("none", 0)), Device(DeviceKind.FanHub)]);
        Assert.Equal(3, scene.Count);
        Assert.True(scene[0].Bounds.Right <= scene[1].Bounds.X);
        Assert.Empty(scene[2].Leds);
        Assert.Empty(PcScene.Arrange([]));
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
