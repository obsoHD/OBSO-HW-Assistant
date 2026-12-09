using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

sealed class FakeDevice(DeviceKind kind, params int[] zones) : ILightingDevice
{
    public string Name => $"Fake {kind}";
    public DeviceKind Kind => kind;
    public IReadOnlyList<LightingZone> Zones { get; } = zones.Select((n, i) => new LightingZone($"z{i}", n)).ToArray();
    public Rgb[][] Sent { get; } = zones.Select(n => new Rgb[n]).ToArray();
    public int Flushes;
    public bool Broken;
    public void SetZone(int zone, ReadOnlySpan<Rgb> leds) => leds.CopyTo(Sent[zone]);
    public void Flush() { if (Broken) throw new IOException("unplugged"); Flushes++; }
    public void Dispose() { }
}

public class EngineTests
{
    const string RedKeyboardGoldFans = """
        { "schema": 1, "id": "parts-test", "name": "Parts", "palette": ["#0000FF"], "effect": "static",
          "parts": { "keyboard": { "palette": ["#FF0000"] }, "fans": { "palette": ["#FFD700"], "brightness": 0.5 } } }
        """;

    [Fact]
    public void Each_part_gets_its_own_colours_and_the_rest_use_the_theme()
    {
        using var engine = new LightingEngine();
        var kb = new FakeDevice(DeviceKind.Keyboard, 5);
        var fans = new FakeDevice(DeviceKind.FanHub, 8, 8);
        var mouse = new FakeDevice(DeviceKind.Mouse, 3);
        engine.Pause(blackout: false); // drive frames by hand
        foreach (var d in new[] { kb, fans, mouse }) engine.Attach(d);
        engine.SetTheme(ThemeFile.Parse(RedKeyboardGoldFans));
        engine.RenderFrame(1);

        Assert.All(kb.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0), c));
        Assert.All(fans.Sent[1], c => Assert.Equal(new Rgb(128, 108, 0), c)); // gold at half brightness
        Assert.All(mouse.Sent[0], c => Assert.Equal(new Rgb(0, 0, 255), c));
    }

    [Fact]
    public void A_broken_device_is_dropped_and_reported_without_stopping_the_others()
    {
        using var engine = new LightingEngine();
        engine.Pause(false);
        var good = new FakeDevice(DeviceKind.Mouse, 3);
        var bad = new FakeDevice(DeviceKind.Keyboard, 3) { Broken = true };
        engine.Attach(good);
        engine.Attach(bad);
        ILightingDevice? reported = null;
        engine.DeviceFailed += (d, _) => reported = d;
        for (int i = 0; i < LightingEngine.MaxFailures; i++) engine.RenderFrame(i);
        Assert.Same(bad, reported);
        Assert.Equal([good], engine.Devices);
        Assert.Equal(LightingEngine.MaxFailures, good.Flushes);
    }

    [Fact]
    public void A_frame_allocates_nothing()
    {
        using var engine = new LightingEngine();
        engine.Pause(false);
        engine.Attach(new FakeDevice(DeviceKind.Keyboard, 126));
        engine.Attach(new FakeDevice(DeviceKind.FanHub, 34, 34, 34, 34, 34, 34));
        engine.SetTheme(ThemeFile.Parse("""{ "schema": 1, "id": "ff", "name": "F", "palette": ["#140300", "#FF8A1E"], "effect": "fire", "parts": { "fans": { "effect": "comet" } } }"""));
        engine.SetSensor(0.4);
        engine.RenderFrame(0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 300; i++) engine.RenderFrame(i / 30.0);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Pausing_with_blackout_turns_everything_off()
    {
        using var engine = new LightingEngine();
        var d = new FakeDevice(DeviceKind.LedStrip, 10);
        engine.SetTheme(ThemeFile.Parse("""{ "schema": 1, "id": "ww", "name": "W", "palette": ["#FFFFFF"], "effect": "static" }"""));
        engine.Attach(d);
        SpinWait.SpinUntil(() => d.Flushes > 0, 2000);
        Assert.Equal(new Rgb(255, 255, 255), d.Sent[0][0]);
        engine.Pause(blackout: true);
        Assert.True(SpinWait.SpinUntil(() => d.Sent[0].All(c => c == Rgb.Black), 2000));
    }

    [Fact]
    public void The_thread_animates_attached_devices()
    {
        using var engine = new LightingEngine { Fps = 60 };
        var d = new FakeDevice(DeviceKind.LedStrip, 10);
        engine.SetTheme(ThemeFile.Parse("""{ "schema": 1, "id": "rr", "name": "R", "palette": ["#FF0000"], "effect": "rainbow" }"""));
        engine.Attach(d);
        Assert.True(SpinWait.SpinUntil(() => d.Flushes >= 5, 3000));
        Assert.True(engine.Stats.Frames >= 5);
    }

    [Fact]
    public void Theme_parts_are_validated()
    {
        Assert.Throws<ThemeException>(() => ThemeFile.Parse("""{ "schema": 1, "id": "pp", "name": "P", "palette": ["#FFFFFF"], "parts": { "toaster": {} } }"""));
        Assert.Throws<ThemeException>(() => ThemeFile.Parse("""{ "schema": 1, "id": "pp", "name": "P", "palette": ["#FFFFFF"], "parts": { "gpu": { "effect": "nope" } } }"""));
        Assert.Throws<ThemeException>(() => ThemeFile.Parse("""{ "schema": 1, "id": "pp", "name": "P", "palette": ["#FFFFFF"], "parts": { "gpu": { "palette": ["red"] } } }"""));
        // a sensor part needs the theme's sensor
        Assert.Throws<ThemeException>(() => ThemeFile.Parse("""{ "schema": 1, "id": "pp", "name": "P", "palette": ["#FFFFFF"], "parts": { "gpu": { "effect": "sensor" } } }"""));
        var ok = ThemeFile.Parse("""{ "schema": 1, "id": "pp", "name": "P", "palette": ["#FFFFFF"], "sensor": "gpu.temp", "parts": { "GPU": { "effect": "sensor" } } }""");
        Assert.IsType<SensorEffect>(ok.LookFor(DeviceKind.Gpu).Effect);
        Assert.Equal("gpu.temp", ok.Sensor);
    }

    [Fact]
    public void Conflicting_rgb_software_is_detected_per_vendor()
    {
        var running = RgbConflicts.Running(["explorer", "SignalRgbService.exe", "ArmouryCrate", "Aac3572MbHal_x86"]);
        Assert.Equal(["SignalRGB", "ASUS Armoury Crate / Aura"], running.Select(a => a.Name));
        var razerKeyboard = new HardwareId(Bus.Usb, 0x1532, 0x0287);
        var asusAura = new HardwareId(Bus.Usb, 0x0B05, 0x1939);
        Assert.Equal(["SignalRGB"], RgbConflicts.For(razerKeyboard, running).Select(a => a.Name));
        Assert.Equal(2, RgbConflicts.For(asusAura, running).Count);
    }
}
