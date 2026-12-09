using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class CanvasTests
{
    [Fact]
    public void Strip_ring_and_matrix_providers_place_leds_as_expected()
    {
        var strip = LedLayout.Strip(4, 10);
        Assert.Equal([5f, 15f, 25f, 35f], strip.Leds.Select(s => s.X));
        Assert.Equal(40, strip.Width);

        var ring = LedLayout.Ring(4, 100);
        Assert.Equal(LayoutShape.Ring, ring.Shape);
        Assert.Equal(50, ring.Leds[0].X, 3); // top
        Assert.True(ring.Leds[0].Y < 50);
        Assert.True(ring.Leds[1].X > 50); // then clockwise: right

        var grid = LedLayout.Matrix(2, 3, 10);
        Assert.Equal(6, grid.Count);
        Assert.Equal(new LedSpot(25, 15), grid.Leds[5]); // row 1, col 2

        Assert.Equal(LayoutShape.Point, LedLayout.Strip(1).Shape);
        Assert.Equal(0, LedLayout.Strip(0).Count);
    }

    [Fact]
    public void Bake_centres_the_device_on_its_placement_at_real_scale()
    {
        var g = new DeviceGeometry([LedLayout.Strip(3, 100)]); // 300 mm wide
        var p = LightingCanvas.Bake(g, new Placement(0.5, 0.5))[0];
        Assert.Equal(0.4f, p[0].X, 4);
        Assert.Equal(0.5f, p[1].X, 4);
        Assert.Equal(0.6f, p[2].X, 4);
        Assert.All(p, q => Assert.Equal(0.5f, q.Y, 4));
        Assert.Equal([0f, 0.5f, 1f], p.Select(q => q.T));
        Assert.Equal([0, 1, 2], p.Select(q => q.Index));
    }

    [Fact]
    public void Bake_applies_scale_and_clockwise_rotation()
    {
        var g = new DeviceGeometry([LedLayout.Strip(3, 100)]);
        var half = LightingCanvas.Bake(g, new Placement(0.5, 0.5, Scale: 0.5))[0];
        Assert.Equal(0.45f, half[0].X, 4);
        var turned = LightingCanvas.Bake(g, new Placement(0.5, 0.5, Rotation: 90))[0];
        // Turned a quarter clockwise: the first LED (left) is now at the top.
        Assert.Equal(0.5f, turned[0].X, 4);
        Assert.Equal(0.4f, turned[0].Y, 4);
        Assert.Equal(0.6f, turned[2].Y, 4);
    }

    [Fact]
    public void Leds_off_the_canvas_keep_their_spacing_instead_of_piling_on_the_edge()
    {
        var g = new DeviceGeometry([LedLayout.Strip(200)]); // 3.3 m
        var p = LightingCanvas.Bake(g, new Placement(0.5, 0.5))[0];
        Assert.True(p[0].X < -1 && p[^1].X > 2);
        for (int i = 1; i < p.Length; i++) Assert.Equal(0.0167, p[i].X - p[i - 1].X, 3);
        Assert.Equal(200, p.Select(q => q.X).Distinct().Count());
        var edge = LightingCanvas.Bake(new DeviceGeometry([LedLayout.Strip(3, 100)]), new Placement(0.95, 0.5))[0];
        Assert.Equal(1.05f, edge[2].X, 4);
    }

    [Fact]
    public void Ring_points_know_their_angle_and_radius()
    {
        var g = new DeviceGeometry([LedLayout.Ring(8)]);
        var p = LightingCanvas.Bake(g, new Placement(0.5, 0.5))[0];
        for (int i = 0; i < 8; i++) Assert.Equal(i / 8.0, p[i].Angle, 3);
        Assert.All(p, q => Assert.Equal(0.84, q.Radius, 2));
        Assert.All(p, q => Assert.Equal(LayoutShape.Ring, q.Shape));
    }

    [Fact]
    public void Zones_of_one_device_are_stacked_and_keep_their_own_uv()
    {
        var g = new DeviceGeometry([LedLayout.Ring(4), LedLayout.Ring(4)]);
        var z = LightingCanvas.Bake(g, new Placement(0.5, 0.5));
        Assert.True(z[1].Min(q => q.Y) > z[0].Max(q => q.Y));
        Assert.Equal(z[0].Select(q => q.V), z[1].Select(q => q.V));
    }

    [Fact]
    public void Auto_arrangement_puts_devices_where_a_desk_has_them()
    {
        var items = new CanvasItem[]
        {
            new(DeviceKind.FanHub, 120, 390),
            new(DeviceKind.Keyboard, 470, 160),
            new(DeviceKind.Mouse, 180, 17),
            new(DeviceKind.Gpu, 300, 17),
            new(DeviceKind.FanHub, 120, 120),
        };
        var p = LightingCanvas.AutoArrange(items);
        var kb = p[1];
        Assert.Equal(0.5, kb.X, 3);
        Assert.True(kb.Y > 0.7, "keyboard at the bottom");
        Assert.True(p[2].X > kb.X + 0.2 && p[2].Y > 0.6, "mouse to the right of the keyboard");
        Assert.True(p[0].X < 0.3 && p[0].Y < 0.5, "fans top-left");
        Assert.True(p[4].X > p[0].X, "a second hub sits next to the first");
        Assert.True(p[3].Y < kb.Y, "GPU above the keyboard");
        Assert.All(p, q => { Assert.InRange(q.X, 0, 1); Assert.InRange(q.Y, 0, 1); Assert.InRange(q.Scale, 0.01, 1); });
        // A huge device is shrunk to fit its area.
        Assert.True(LightingCanvas.AutoArrange([new(DeviceKind.LedStrip, 5000, 17)])[0].Scale < 0.2);
    }

    [Fact]
    public void Along_follows_the_direction()
    {
        var left = new LedPoint(0.1f, 0.5f, 0, 0, 0, 0, 0, 0, null, LayoutShape.Point);
        var top = new LedPoint(0.5f, 0.1f, 0, 0, 0, 0, 0, 0, null, LayoutShape.Point);
        Assert.Equal(0.1, LightingCanvas.Along(left, 0), 5);   // moving right: left side is the start
        Assert.Equal(0.9, LightingCanvas.Along(left, 180), 5); // moving left: left side is the end
        Assert.Equal(0.9, LightingCanvas.Along(top, 90), 5);   // moving up: the top is the end
        Assert.Equal(0.1, LightingCanvas.Across(top, 0), 5);
    }

    [Fact]
    public void Engine_places_attached_devices_and_follows_placement_changes()
    {
        using var engine = new LightingEngine();
        engine.Pause(false);
        var kb = new FakeDevice(DeviceKind.Keyboard, 6);
        var fans = new FakeDevice(DeviceKind.FanHub, 8, 8);
        engine.Attach(kb);
        engine.Attach(fans);
        Assert.Equal(LayoutShape.Ring, engine.PointsOf(fans, 1)![0].Shape);
        Assert.True(engine.PlacementOf(kb)!.Value.Y > engine.PlacementOf(fans)!.Value.Y);

        Assert.True(engine.SetPlacement(kb, new Placement(0.2, 0.2)));
        Assert.Equal(0.2, engine.PointsOf(kb, 0)!.Average(p => p.X), 3);
        Assert.True(engine.SetPlacement(kb, null));
        Assert.Equal(0.5, engine.PlacementOf(kb)!.Value.X, 3);

        // A geometry that doesn't fit the device's zones falls back to the default for the bad zone.
        Assert.True(engine.SetGeometry(fans, new DeviceGeometry([LedLayout.Strip(8), LedLayout.Strip(3)])));
        Assert.Equal(LayoutShape.Strip, engine.PointsOf(fans, 0)![0].Shape);
        Assert.Equal(8, engine.PointsOf(fans, 1)!.Length);
        Assert.Equal(LayoutShape.Ring, engine.PointsOf(fans, 1)![0].Shape);
        Assert.Null(engine.PointsOf(fans, 2));
    }
}
