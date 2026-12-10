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

/// <summary>A device that stops itself for safety, like the LINK hub's cooling guard.</summary>
sealed class TrippingDevice : ILightingDevice, ISafetyTrip
{
    public string Name => "Tripping";
    public DeviceKind Kind => DeviceKind.FanHub;
    public IReadOnlyList<LightingZone> Zones { get; } = [new("z0", 4)];
    public string? TripReason { get; set; }
    public bool Broken;
    public void SetZone(int zone, ReadOnlySpan<Rgb> leds) { }
    public void Flush() { if (TripReason is { } r) throw new IOException(r); if (Broken) throw new IOException("busy"); }
    public void Dispose() { }
}

/// <summary>A device that falls back to its own lighting unless written to, like the LINK hub.</summary>
sealed class KeepAliveDevice(TimeSpan interval) : ILightingDevice, IKeepAlive, ISafetyTrip
{
    public string Name => "Keep-alive";
    public DeviceKind Kind => DeviceKind.FanHub;
    public IReadOnlyList<LightingZone> Zones { get; } = [new("z0", 4)];
    public TimeSpan KeepAliveInterval => interval;
    public string? TripReason { get; set; }
    public Rgb[] Sent { get; } = new Rgb[4];
    public volatile int Flushes;
    public bool Broken;
    public void SetZone(int zone, ReadOnlySpan<Rgb> leds) => leds.CopyTo(Sent);
    public void Flush()
    {
        if (TripReason is { } r) throw new IOException(r);
        if (Broken) throw new IOException("busy");
        Flushes++;
    }
    public void Dispose() { }
}

/// <summary>A device whose first Flush blocks until the test releases it, like a stuck USB write.</summary>
sealed class StuckDevice : ILightingDevice
{
    public readonly ManualResetEventSlim InFlush = new(false);
    public readonly ManualResetEventSlim Release = new(false);
    public string Name => "Stuck";
    public DeviceKind Kind => DeviceKind.LedStrip;
    public IReadOnlyList<LightingZone> Zones { get; } = [new("z0", 4)];
    public void SetZone(int zone, ReadOnlySpan<Rgb> leds) { }
    public void Flush() { InFlush.Set(); Release.Wait(); }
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
    public void A_device_that_tripped_for_safety_is_dropped_on_its_first_failure()
    {
        using var engine = new LightingEngine();
        engine.Pause(false);
        var hub = new TrippingDevice { Broken = true };
        engine.Attach(hub);
        Exception? reported = null;
        engine.DeviceFailed += (_, e) => reported = e;

        // Ordinary failures still get the usual grace...
        engine.RenderFrame(0);
        engine.RenderFrame(1);
        Assert.Equal([hub], engine.Devices);
        Assert.Null(reported);

        // ...but a safety trip drops it at once.
        hub.TripReason = "Cooling guard: test";
        engine.RenderFrame(2);
        Assert.Empty(engine.Devices);
        Assert.Equal("Cooling guard: test", reported?.Message);
    }

    const string StaticRed = """{ "schema": 1, "id": "red", "name": "Red", "palette": ["#FF0000"], "effect": "static" }""";

    [Fact]
    public void Global_brightness_dims_every_device()
    {
        using var engine = new LightingEngine();
        engine.Pause(false);
        var kb = new FakeDevice(DeviceKind.Keyboard, 4);
        var fans = new FakeDevice(DeviceKind.FanHub, 6);
        engine.Attach(kb);
        engine.Attach(fans);
        engine.SetTheme(ThemeFile.Parse(StaticRed));

        engine.GlobalBrightness = 0.25;
        engine.RenderFrame(0);
        var dimmed = new Rgb(255, 0, 0).Scale(0.25);
        Assert.All(kb.Sent[0], c => Assert.Equal(dimmed, c));
        Assert.All(fans.Sent[0], c => Assert.Equal(dimmed, c));

        engine.GlobalBrightness = 7; // clamped
        Assert.Equal(1, engine.GlobalBrightness);
        engine.RenderFrame(1);
        Assert.All(kb.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0), c));

        engine.GlobalBrightness = 0;
        engine.RenderFrame(2);
        Assert.All(fans.Sent[0], c => Assert.Equal(default, c));
    }

    [Fact]
    public void Device_brightness_only_dims_that_device_and_stacks_with_global()
    {
        using var engine = new LightingEngine();
        engine.Pause(false);
        var kb = new FakeDevice(DeviceKind.Keyboard, 4);
        var mouse = new FakeDevice(DeviceKind.Mouse, 2);
        engine.Attach(kb);
        engine.Attach(mouse);
        engine.SetTheme(ThemeFile.Parse(StaticRed));

        Assert.True(engine.SetDeviceBrightness(kb, 0.5));
        engine.RenderFrame(0);
        Assert.All(kb.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0).Scale(0.5), c));
        Assert.All(mouse.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0), c));

        engine.GlobalBrightness = 0.5;
        engine.RenderFrame(1);
        Assert.All(kb.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0).Scale(0.25), c));
        Assert.All(mouse.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0).Scale(0.5), c));

        Assert.False(engine.SetDeviceBrightness(new FakeDevice(DeviceKind.Mouse, 1), 0.3)); // not attached
    }

    [Fact]
    public void A_device_attached_with_a_brightness_starts_at_it()
    {
        using var engine = new LightingEngine();
        engine.Pause(false);
        var strip = new FakeDevice(DeviceKind.LedStrip, 3);
        engine.Attach(strip, 0.2);
        engine.SetTheme(ThemeFile.Parse(StaticRed));
        engine.RenderFrame(0);
        Assert.All(strip.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0).Scale(0.2), c));
    }

    public static IEnumerable<object[]> AllEffects() => Effects.All.Select(e => new object[] { e.Id });

    [Theory]
    [MemberData(nameof(AllEffects))]
    public void A_frame_allocates_nothing(string effect)
    {
        using var engine = new LightingEngine();
        engine.Pause(false);
        engine.Attach(new FakeDevice(DeviceKind.Keyboard, 126));
        engine.Attach(new FakeDevice(DeviceKind.FanHub, 34, 34, 34, 34, 34, 34));
        engine.SetTheme(ThemeFile.Parse($$"""{ "schema": 1, "id": "ff", "name": "F", "palette": ["#140300", "#FF8A1E"], "effect": "{{effect}}", "sensor": "cpu.temp", "parts": { "fans": { "effect": "comet" } } }"""));
        engine.SetSensor(0.4);
        engine.GlobalBrightness = 0.6;
        engine.SetDeviceBrightness(engine.Devices[0], 0.5);
        engine.RenderFrame(0);
        Assert.Equal(0, Allocations.Measure(() =>
        {
            for (int i = 1; i <= 300; i++) engine.RenderFrame(i / 30.0);
        }));
    }

    [Fact]
    public void Detach_waits_for_a_frame_that_is_using_the_device()
    {
        var engine = new LightingEngine();
        var d = new StuckDevice();
        engine.SetTheme(ThemeFile.Parse("""{ "schema": 1, "id": "ww", "name": "W", "palette": ["#FFFFFF"], "effect": "static" }"""));
        engine.Attach(d);
        Assert.True(d.InFlush.Wait(3000), "the engine thread never flushed");

        bool detached = false;
        using var returned = new ManualResetEventSlim(false);
        var caller = new Thread(() => { detached = engine.Detach(d); returned.Set(); }) { IsBackground = true };
        caller.Start();
        // The engine thread is inside Flush: Detach must not return, or the caller would dispose a device in use.
        Assert.False(returned.Wait(300));
        d.Release.Set();
        Assert.True(returned.Wait(3000));
        Assert.True(detached);
        Assert.Empty(engine.Devices);

        engine.Dispose();
        Assert.True(engine.Stopped);
    }

    [Fact]
    public void After_Remove_no_frame_touches_the_device()
    {
        using var engine = new LightingEngine();
        engine.Pause(false); // drive frames by hand
        var kept = new FakeDevice(DeviceKind.Mouse, 3);
        var removed = new FakeDevice(DeviceKind.Keyboard, 3);
        engine.Attach(kept);
        engine.Attach(removed);
        engine.SetTheme(ThemeFile.Parse("""{ "schema": 1, "id": "ww", "name": "W", "palette": ["#FFFFFF"], "effect": "static" }"""));
        engine.RenderFrame(0);
        Assert.Equal(1, removed.Flushes);

        Assert.True(engine.Remove(removed));
        Array.Clear(removed.Sent[0]);
        for (int i = 1; i <= 5; i++) engine.RenderFrame(i);
        engine.WaitForFrame();

        Assert.Equal(1, removed.Flushes);
        Assert.All(removed.Sent[0], c => Assert.Equal(default, c)); // no SetZone either
        Assert.Equal(6, kept.Flushes);
        Assert.Equal([kept], engine.Devices);
        Assert.False(engine.Remove(removed)); // already gone
    }

    [Fact]
    public void Remove_does_not_wait_for_a_frame_in_progress()
    {
        var engine = new LightingEngine();
        var d = new StuckDevice();
        engine.SetTheme(ThemeFile.Parse("""{ "schema": 1, "id": "ww", "name": "W", "palette": ["#FFFFFF"], "effect": "static" }"""));
        engine.Attach(d);
        Assert.True(d.InFlush.Wait(3000), "the engine thread never flushed");

        Assert.True(engine.Remove(d)); // returns at once although the engine thread is inside Flush
        using var waited = new ManualResetEventSlim(false);
        var caller = new Thread(() => { engine.WaitForFrame(); waited.Set(); }) { IsBackground = true };
        caller.Start();
        Assert.False(waited.Wait(300));
        d.Release.Set();
        Assert.True(waited.Wait(3000));

        engine.Dispose();
        Assert.True(engine.Stopped);
    }

    [Fact]
    public void Dispose_reports_a_thread_stuck_in_a_device()
    {
        var engine = new LightingEngine();
        var d = new StuckDevice();
        engine.Attach(d);
        Assert.True(d.InFlush.Wait(3000));
        engine.Dispose(); // gives up after its timeout
        Assert.False(engine.Stopped);
        d.Release.Set();
        Assert.True(SpinWait.SpinUntil(() => engine.Stopped, 3000));
    }

    [Fact]
    public void Attach_after_dispose_throws()
    {
        var engine = new LightingEngine();
        engine.Dispose();
        Assert.True(engine.Stopped);
        Assert.Throws<ObjectDisposedException>(() => engine.Attach(new FakeDevice(DeviceKind.Mouse, 1)));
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

    const string StaticWhite = """{ "schema": 1, "id": "ww", "name": "W", "palette": ["#FFFFFF"], "effect": "static" }""";

    [Fact]
    public void Paused_dark_resends_black_only_to_keep_alive_devices_at_their_interval()
    {
        using var engine = new LightingEngine { Manual = true };
        var hub = new KeepAliveDevice(TimeSpan.FromSeconds(5));
        var strip = new FakeDevice(DeviceKind.LedStrip, 4);
        engine.Attach(hub);
        engine.Attach(strip);
        engine.SetTheme(ThemeFile.Parse(StaticWhite));
        engine.RenderFrame(0);
        Assert.Equal(new Rgb(255, 255, 255), hub.Sent[0]);

        engine.RenderBlack(10);
        Assert.All(hub.Sent, c => Assert.Equal(Rgb.Black, c));
        Assert.All(strip.Sent[0], c => Assert.Equal(Rgb.Black, c));
        Assert.Equal((2, 2), (hub.Flushes, strip.Flushes));

        // Not due yet: nothing sent, and it says when the next one is.
        Assert.Equal(3, engine.RenderKeepAlive(12), 6);
        Assert.Equal((2, 2), (hub.Flushes, strip.Flushes));

        // Due: the hub gets black again, the strip keeps the black it has.
        Assert.Equal(5, engine.RenderKeepAlive(15), 6);
        Assert.Equal((3, 2), (hub.Flushes, strip.Flushes));
        Assert.All(hub.Sent, c => Assert.Equal(Rgb.Black, c));
        Assert.Equal(5, engine.RenderKeepAlive(20), 6);
        Assert.Equal(4, hub.Flushes);
    }

    [Fact]
    public void A_device_attached_while_dark_is_sent_black_once()
    {
        using var engine = new LightingEngine { Manual = true };
        engine.SetTheme(ThemeFile.Parse(StaticWhite));
        engine.RenderBlack(0);
        var strip = new FakeDevice(DeviceKind.LedStrip, 3);
        strip.Sent[0][1] = new Rgb(9, 9, 9);
        engine.Attach(strip);

        Assert.Equal(double.PositiveInfinity, engine.RenderKeepAlive(1)); // no device needs a keep-alive
        Assert.Equal(1, strip.Flushes);
        Assert.All(strip.Sent[0], c => Assert.Equal(Rgb.Black, c));
        engine.RenderKeepAlive(100);
        Assert.Equal(1, strip.Flushes);
    }

    [Fact]
    public void Keep_alive_failures_drop_and_report_the_device_like_frame_failures()
    {
        using var engine = new LightingEngine { Manual = true };
        var hub = new KeepAliveDevice(TimeSpan.FromSeconds(5)) { Broken = true };
        var other = new KeepAliveDevice(TimeSpan.FromSeconds(5));
        engine.Attach(hub);
        engine.Attach(other);
        ILightingDevice? reported = null;
        engine.DeviceFailed += (d, _) => reported = d;

        engine.RenderBlack(0); // failure 1
        for (int i = 1; i < LightingEngine.MaxFailures - 1; i++) engine.RenderKeepAlive(i * 5);
        Assert.Null(reported);
        Assert.Contains(hub, engine.Devices);
        engine.RenderKeepAlive((LightingEngine.MaxFailures - 1) * 5);
        Assert.Same(hub, reported);
        Assert.Equal([other], engine.Devices);
        Assert.Equal(LightingEngine.MaxFailures, other.Flushes);
    }

    [Fact]
    public void A_device_that_tripped_while_dark_is_dropped_on_its_next_keep_alive()
    {
        using var engine = new LightingEngine { Manual = true };
        var hub = new KeepAliveDevice(TimeSpan.FromSeconds(5));
        engine.Attach(hub);
        Exception? reported = null;
        engine.DeviceFailed += (_, e) => reported = e;
        engine.RenderBlack(0);

        hub.TripReason = "Cooling guard: test";
        engine.RenderKeepAlive(5);
        Assert.Empty(engine.Devices);
        Assert.Equal("Cooling guard: test", reported?.Message);
    }

    [Fact]
    public void The_thread_keeps_keep_alive_devices_dark_while_paused_and_stops_on_resume()
    {
        using var engine = new LightingEngine();
        var hub = new KeepAliveDevice(TimeSpan.FromSeconds(0.5)); // the shortest the engine honours
        var strip = new FakeDevice(DeviceKind.LedStrip, 4);
        engine.SetTheme(ThemeFile.Parse(StaticWhite));
        engine.Pause(blackout: true);
        engine.Attach(hub);
        engine.Attach(strip);

        Assert.True(SpinWait.SpinUntil(() => hub.Flushes >= 3, 5000));
        Assert.All(hub.Sent, c => Assert.Equal(Rgb.Black, c));
        Assert.Equal(1, strip.Flushes); // sent black once, then left alone

        engine.Resume();
        Assert.True(SpinWait.SpinUntil(() => hub.Sent[0] == new Rgb(255, 255, 255), 2000));
    }

    [Fact]
    public void Blackout_after_a_pause_without_one_still_turns_every_device_off()
    {
        // e.g. the screen locks (paused, lights kept) and then the user switches the lights off
        using var engine = new LightingEngine();
        var strip = new FakeDevice(DeviceKind.LedStrip, 4);
        var hub = new KeepAliveDevice(TimeSpan.FromSeconds(5));
        engine.SetTheme(ThemeFile.Parse(StaticWhite));
        engine.Attach(strip);
        engine.Attach(hub);
        Assert.True(SpinWait.SpinUntil(() => strip.Flushes > 0 && hub.Flushes > 0, 2000));

        engine.Pause(blackout: false);
        engine.Pause(blackout: true);
        Assert.True(SpinWait.SpinUntil(() => strip.Sent[0].All(c => c == Rgb.Black) && hub.Sent.All(c => c == Rgb.Black), 2000));
    }

    [Fact]
    public void Black_frame_failures_only_count_for_keep_alive_devices_but_a_safety_trip_always_drops()
    {
        using var engine = new LightingEngine { Manual = true };
        var strip = new FakeDevice(DeviceKind.LedStrip, 4) { Broken = true };
        var tripping = new TrippingDevice { Broken = true };
        engine.Attach(strip);
        engine.Attach(tripping);
        var reported = new List<ILightingDevice>();
        engine.DeviceFailed += (d, _) => reported.Add(d);

        for (int i = 0; i < LightingEngine.MaxFailures * 2; i++) engine.RenderBlack(i);
        Assert.Empty(reported); // reported by normal frames, as before

        tripping.TripReason = "Cooling guard: test";
        engine.RenderBlack(100);
        Assert.Equal([tripping], reported);
        Assert.Equal([strip], engine.Devices);
    }

    [Fact]
    public void Paused_without_blackout_sends_nothing_even_to_keep_alive_devices()
    {
        using var engine = new LightingEngine();
        var hub = new KeepAliveDevice(TimeSpan.FromSeconds(0.5));
        engine.Pause(blackout: false);
        engine.Attach(hub);
        Assert.False(SpinWait.SpinUntil(() => hub.Flushes > 0, 1000));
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
        // the same part twice, differing only in case
        Assert.Throws<ThemeException>(() => ThemeFile.Parse("""{ "schema": 1, "id": "pp", "name": "P", "palette": ["#FFFFFF"], "parts": { "GPU": { "palette": ["#FF0000"] }, "gpu": { "palette": ["#00FF00"] } } }"""));
        var ok = ThemeFile.Parse("""{ "schema": 1, "id": "pp", "name": "P", "palette": ["#FFFFFF"], "sensor": "gpu.temp", "parts": { "GPU": { "effect": "sensor" } } }""");
        Assert.IsType<SensorEffect>(ok.LookFor(DeviceKind.Gpu).Effect);
        Assert.Equal("gpu.temp", ok.Sensor);
    }

    [Fact]
    public void Conflicting_rgb_software_is_detected()
    {
        var running = RgbConflicts.Running(["explorer", "SignalRgbService.exe", "ArmouryCrate", "Aac3572MbHal_x86"]);
        Assert.Equal(["SignalRGB", "ASUS Armoury Crate / Aura"], running.Select(a => a.Name));
        var razer = new DeviceEntry { Vendor = "Razer" };
        var asus = new DeviceEntry { Vendor = "ASUS" };
        Assert.Equal(["SignalRGB"], RgbConflicts.For(razer, running).Select(a => a.Name));
        Assert.Equal(2, RgbConflicts.For(asus, running).Count);
    }

    static readonly string[] Places = ["tray", "Services", "Task Manager"];

    [Fact]
    public void Every_known_rgb_program_says_exactly_where_to_close_it()
    {
        foreach (var app in RgbConflicts.Known)
        {
            // Detection is by process, so the advice has to get the program closed or its service stopped,
            // and say where: the tray icon, Services or Task Manager.
            Assert.True(app.Advice.Length >= 60, $"{app.Name}: advice is too vague");
            Assert.True(Places.Any(w => app.Advice.Contains(w, StringComparison.Ordinal)), $"{app.Name}: advice doesn't say where");
            Assert.EndsWith(".", app.Advice);
            // A program that runs as a Windows service doesn't go away from its tray icon alone
            if (app.Processes.Any(p => p.Contains("Service", StringComparison.OrdinalIgnoreCase)))
                Assert.True(app.Advice.Contains("services.msc", StringComparison.Ordinal), $"{app.Name}: runs a service but the advice doesn't say to stop it");
        }
    }
}
