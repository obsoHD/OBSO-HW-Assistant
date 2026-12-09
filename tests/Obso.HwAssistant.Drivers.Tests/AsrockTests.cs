using Obso.HwAssistant.Drivers.Asrock;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using static Obso.HwAssistant.Drivers.Asrock.PolychromeProtocol;

namespace Obso.HwAssistant.Drivers.Tests;

/// <summary>
/// A fake motherboard SMBus: devices at addresses answer block reads from canned registers and every
/// access (including ones that NAK) is logged, so tests can prove what was touched.
/// </summary>
sealed class FakeSmbus : ISmbusBus
{
    public string Name => "fake smbus";
    public HashSet<byte> Present { get; } = [];
    public Dictionary<(byte Address, byte Reg), byte[]> Registers { get; } = [];
    public List<(char Op, byte Address, byte Reg, byte[] Data)> Log { get; } = [];
    /// <summary>Off for the allocation test: then nothing is logged.</summary>
    public bool Record { get; set; } = true;
    public bool FailWrites { get; set; }
    public int Writes { get; private set; }
    public bool Disposed { get; private set; }

    public IEnumerable<(byte Reg, byte[] Data)> BlockWrites =>
        Log.Where(l => l.Op == 'W').Select(l => (l.Reg, l.Data));

    void Add(char op, byte address, byte reg, ReadOnlySpan<byte> data)
    {
        if (Record) Log.Add((op, address, reg, data.ToArray()));
    }

    public bool WriteBlockData(byte address, byte reg, ReadOnlySpan<byte> data)
    {
        Add('W', address, reg, data);
        Writes++;
        return !FailWrites && Present.Contains(address);
    }

    public int ReadBlockData(byte address, byte reg, Span<byte> data)
    {
        Add('R', address, reg, []);
        if (!Present.Contains(address)) return -1;
        if (!Registers.TryGetValue((address, reg), out var a)) return 0;
        a.AsSpan(0, Math.Min(a.Length, data.Length)).CopyTo(data);
        return a.Length;
    }

    public bool WriteBlock(byte address, ReadOnlySpan<byte> data) { Add('w', address, 0, data); return false; }
    public int ReadBlock(byte address, Span<byte> data) { Add('r', address, 0, []); return -1; }
    public bool WriteByte(byte address, byte reg, byte value) { Add('b', address, reg, [value]); return false; }
    public int ReadByte(byte address, byte reg) { Add('B', address, reg, []); return -1; }
    public void Dispose() => Disposed = true;
}

sealed class FakeSmbusHost(ISmbusBus? bus) : ISmbusHost
{
    public int Opened { get; private set; }
    public ISmbusBus? OpenBoardSmbus() { Opened++; return bus; }
}

/// <summary>A clock the test moves by hand.</summary>
sealed class ManualTime : TimeProvider
{
    public long Now { get; set; } = 1_000_000;
    public override long TimestampFrequency => 1000; // 1 tick = 1 ms
    public override long GetTimestamp() => Now;
}

public class AsrockTests
{
    static readonly DetectedDevice Board = new(new HardwareId(Bus.Smbus, 0, 0), "ASRock B450 Gaming K4", "");
    static readonly Rgb Red = new(255, 0, 0), Green = new(0, 255, 0), Blue = new(0, 0, 255);

    static DeviceEntry Entry() => TestDevices.Entry("asrock-b450-gaming-k4");

    /// <summary>A controller at 0x6A with firmware <paramref name="major"/>.x and the given LED counts per zone.</summary>
    static FakeSmbus Controller(byte major, params byte[] zoneLeds)
    {
        var bus = new FakeSmbus();
        bus.Present.Add(Address);
        bus.Registers[(Address, RegFirmwareVersion)] = [major, 0x10];
        bus.Registers[(Address, RegZoneConfig)] = zoneLeds.Length == 0 ? [1, 1, 0, 0, 0, 30] : zoneLeds;
        return bus;
    }

    static PolychromeDevice Open(FakeSmbus bus, ManualTime? time = null, DeviceEntry? entry = null)
    {
        var dev = new PolychromeDriver(new FakeSmbusHost(bus), time ?? new ManualTime()).Open(entry ?? Entry(), Board);
        Assert.NotNull(dev);
        return Assert.IsType<PolychromeDevice>(dev);
    }

    static bool Refused(FakeSmbus bus, DeviceEntry? entry = null, DetectedDevice? device = null)
    {
        var dev = new PolychromeDriver(new FakeSmbusHost(bus), new ManualTime()).Open(entry ?? Entry(), device ?? Board);
        return dev is null;
    }

    // ---- Entry and registration -----------------------------------------------------------

    [Fact]
    public void Entry_uses_this_driver_stays_planned_and_names_one_address()
    {
        var entry = Entry();
        Assert.Equal(new PolychromeDriver(null).Protocol, entry.Protocol);
        Assert.Equal(SupportLevel.Planned, entry.Support);
        Assert.Equal("0x6A", entry.Params!["smbusAddress"]);
        Assert.Equal("0 1 5", entry.Params["zones"]);
        Assert.Equal(ProtocolBus.BoardSmbus, DeviceDatabase.Protocols[entry.Protocol]);
    }

    [Fact]
    public void Registered_without_an_smbus_host_so_it_never_opens()
    {
        var driver = Assert.Single(BuiltInDrivers.Create(new FakeHidHost(), null).OfType<PolychromeDriver>());
        Assert.Null(driver.Open(Entry(), Board));
    }

    // ---- Identification -------------------------------------------------------------------

    [Theory]
    [InlineData(2, PolychromeVariant.V1)]
    [InlineData(3, PolychromeVariant.V2)]
    [InlineData(1, PolychromeVariant.AsrLed)]
    [InlineData(0, PolychromeVariant.Unknown)]
    [InlineData(4, PolychromeVariant.Unknown)]
    [InlineData(0xFF, PolychromeVariant.Unknown)]
    public void Firmware_major_selects_the_variant(byte major, PolychromeVariant variant) =>
        Assert.Equal(variant, VariantFor(2, [major, 0x00]));

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(32)]
    public void Firmware_read_of_the_wrong_length_is_unknown(int count) =>
        Assert.Equal(PolychromeVariant.Unknown, VariantFor(count, [3, 0]));

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)] // ASR RGB LED: recognised, but not driven
    [InlineData((byte)4)]
    [InlineData((byte)0xFF)]
    public void Unknown_firmware_is_refused_without_a_single_write(byte major)
    {
        var bus = Controller(major);
        Assert.True(Refused(bus));
        Assert.Empty(bus.BlockWrites);
        Assert.True(bus.Disposed);
    }

    [Fact]
    public void Absent_controller_is_refused_without_a_single_write()
    {
        var bus = new FakeSmbus(); // nothing answers
        Assert.True(Refused(bus));
        Assert.DoesNotContain(bus.Log, l => l.Op is 'W' or 'w' or 'b');
        Assert.True(bus.Disposed);
    }

    [Fact]
    public void Firmware_register_without_a_two_byte_answer_is_refused()
    {
        var bus = Controller(3);
        bus.Registers[(Address, RegFirmwareVersion)] = [3, 0, 0];
        Assert.True(Refused(bus));
        Assert.Empty(bus.BlockWrites);
    }

    [Fact]
    public void Zone_config_of_the_wrong_length_is_refused_without_writes()
    {
        var bus = Controller(3);
        bus.Registers[(Address, RegZoneConfig)] = [1, 1, 0, 0, 0];
        Assert.True(Refused(bus));
        Assert.Empty(bus.BlockWrites);
    }

    [Fact]
    public void No_lit_zone_present_is_refused_without_writes()
    {
        var bus = Controller(3, 0, 0, 1, 1, 1, 0); // only onboard zones, which the entry doesn't list
        Assert.True(Refused(bus));
        Assert.Empty(bus.BlockWrites);
    }

    [Theory]
    [InlineData("0x6B")]
    [InlineData("0x50")]
    [InlineData("")]
    [InlineData("6A")]
    public void Any_address_but_0x6A_is_refused_without_touching_the_bus(string address)
    {
        var entry = Entry();
        entry.Params!["smbusAddress"] = address;
        var bus = Controller(3);
        bus.Present.Add(0x6B);
        bus.Present.Add(0x50);
        var host = new FakeSmbusHost(bus);
        Assert.Null(new PolychromeDriver(host).Open(entry, Board));
        Assert.Equal(0, host.Opened);
        Assert.Empty(bus.Log);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("6")]
    [InlineData("0 0")]
    [InlineData("0,1")]
    [InlineData("0 1 2 3 4 5 5")]
    public void Bad_zone_parameter_is_refused_without_touching_the_bus(string? zones)
    {
        var entry = Entry();
        if (zones is null) entry.Params!.Remove("zones");
        else entry.Params!["zones"] = zones;
        var bus = Controller(3);
        Assert.True(Refused(bus, entry));
        Assert.Empty(bus.Log);
    }

    [Fact]
    public void Only_a_board_matched_smbus_device_is_opened()
    {
        var bus = Controller(3);
        Assert.True(Refused(bus, device: new DetectedDevice(new HardwareId(Bus.Pci, 0x1022, 0x790B), "FCH SMBus", "")));
        Assert.Empty(bus.Log);
    }

    // ---- V2 (firmware 3.x) ----------------------------------------------------------------

    [Fact]
    public void V2_enters_static_mode_once_and_lists_present_listed_zones()
    {
        var bus = Controller(3, 1, 1, 1, 1, 1, 30);
        using var dev = Open(bus);
        Assert.Equal(PolychromeVariant.V2, dev.Variant);
        Assert.Equal(["RGB LED 1 header", "RGB LED 2 header", "Addressable header"], dev.Zones.Select(z => z.Name));
        Assert.All(dev.Zones, z => Assert.Equal(1, z.LedCount));
        Assert.Equal(DeviceKind.Motherboard, dev.Kind);
        Assert.Equal(
            [(RegMode, new byte[] { ModeStatic }), (RegSetAllOrLedCount, Array.Empty<byte>())],
            bus.BlockWrites.ToArray());
    }

    [Fact]
    public void V2_colour_selects_each_zone_led_then_writes_rgb()
    {
        var bus = Controller(3, 1, 1, 0, 0, 0, 30);
        using var dev = Open(bus);
        bus.Log.Clear();
        dev.SetZone(0, [Red]);
        dev.SetZone(1, [Green]);
        dev.SetZone(2, [Blue]);
        dev.Flush();
        Assert.Equal(
            [
                (RegSelect, new byte[] { 0 }), (RegV2Color, new byte[] { 255, 0, 0 }),
                (RegSelect, new byte[] { 1 }), (RegV2Color, new byte[] { 0, 255, 0 }),
                (RegSelect, new byte[] { V2AddressableSelect }), (RegV2Color, new byte[] { 0, 0, 255 }),
            ],
            bus.BlockWrites.ToArray());
    }

    [Fact]
    public void V2_led_numbers_follow_present_zones_like_openrgb()
    {
        // Zone 0 absent, zone 1 has two LEDs: its LEDs are 0 and 1, both get the zone's colour.
        Assert.Equal(0, V2FirstLed([0, 2, 1, 0, 0, 30], 1));
        Assert.Equal(2, V2FirstLed([0, 2, 1, 0, 0, 30], 2));
        Assert.Equal(V2AddressableSelect, V2FirstLed([0, 2, 1, 0, 0, 30], ZoneAddressable));

        var bus = Controller(3, 0, 2, 0, 0, 0, 0);
        using var dev = Open(bus);
        bus.Log.Clear();
        dev.SetZone(0, [Green]);
        dev.Flush();
        Assert.Equal(
            [
                (RegSelect, new byte[] { 0 }), (RegV2Color, new byte[] { 0, 255, 0 }),
                (RegSelect, new byte[] { 1 }), (RegV2Color, new byte[] { 0, 255, 0 }),
            ],
            bus.BlockWrites.ToArray());
    }

    // ---- V1 (firmware 2.x) ----------------------------------------------------------------

    [Fact]
    public void V1_puts_each_zone_in_static_mode()
    {
        var bus = Controller(2, 1, 1, 1, 1, 1, 30);
        using var dev = Open(bus);
        Assert.Equal(PolychromeVariant.V1, dev.Variant);
        Assert.Equal(["RGB LED 1 header", "RGB LED 2 header", "Addressable header"], dev.Zones.Select(z => z.Name));
        var expected = new List<string>();
        foreach (int z in new[] { 0, 1, 5 })
            expected.AddRange(["32:00", $"31:{z:X2}", "30:11"]);
        Assert.Equal(expected, bus.BlockWrites.Select(w => $"{w.Reg:X2}:{Convert.ToHexString(w.Data)}"));
    }

    [Fact]
    public void V1_colour_selects_the_zone_then_writes_rgb_to_the_static_register()
    {
        var bus = Controller(2, 1, 1, 0, 0, 0, 30);
        using var dev = Open(bus);
        bus.Log.Clear();
        dev.SetZone(1, [Green]);
        dev.SetZone(2, [Blue]);
        dev.SetZone(0, [Red]);
        dev.Flush();
        Assert.Equal(
            [
                (RegSelect, new byte[] { 0 }), (ModeStatic, new byte[] { 255, 0, 0 }),
                (RegSelect, new byte[] { 1 }), (ModeStatic, new byte[] { 0, 255, 0 }),
                (RegSelect, new byte[] { 5 }), (ModeStatic, new byte[] { 0, 0, 255 }),
            ],
            bus.BlockWrites.ToArray());
    }

    [Fact]
    public void Zone_names_follow_the_variant()
    {
        Assert.Equal("PCH", ZoneName(PolychromeVariant.V1, 2));
        Assert.Equal("Audio", ZoneName(PolychromeVariant.V2, 2));
        Assert.Equal("IO cover", ZoneName(PolychromeVariant.V2, 4));
    }

    // ---- Safety ---------------------------------------------------------------------------

    [Theory]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    public void Never_touches_any_address_but_0x6A_and_never_writes_stored_settings(byte major)
    {
        var bus = Controller(major, 1, 1, 1, 1, 1, 30);
        foreach (byte a in new byte[] { 0x08, 0x50, 0x51, 0x6B, 0x77 }) bus.Present.Add(a);
        var entry = Entry();
        entry.Params!["zones"] = "0 1 2 3 4 5";
        var time = new ManualTime();
        using (var dev = Open(bus, time, entry))
        {
            for (int f = 0; f < 50; f++)
            {
                for (int z = 0; z < dev.Zones.Count; z++) dev.SetZone(z, [new Rgb((byte)f, (byte)z, 7)]);
                dev.Flush();
                time.Now += 1100;
            }
        }
        Assert.All(bus.Log, l => Assert.Equal(Address, l.Address));
        Assert.DoesNotContain(bus.Log, l => l.Op is 'w' or 'b' or 'r' or 'B'); // only SMBus block transactions
        var written = bus.BlockWrites.Select(w => w.Reg).ToHashSet();
        Assert.DoesNotContain(RegFirmwareVersion, written);
        Assert.DoesNotContain(RegZoneConfig, written); // stored zone configuration (V1 ARGB size)
        Assert.DoesNotContain(RegArgbGrb, written);    // stored colour order
        Assert.All(written, r => Assert.True(IsWritable(major == 2 ? PolychromeVariant.V1 : PolychromeVariant.V2, r)));
    }

    [Fact]
    public void Writable_registers_are_an_allow_list()
    {
        for (int r = 0; r < 256; r++)
        {
            Assert.False(IsWritable(PolychromeVariant.Unknown, (byte)r));
            Assert.False(IsWritable(PolychromeVariant.AsrLed, (byte)r));
        }
        Assert.Equal([0x11, 0x30, 0x31, 0x32], Enumerable.Range(0, 256).Where(r => IsWritable(PolychromeVariant.V1, (byte)r)));
        Assert.Equal([0x30, 0x31, 0x32, 0x34], Enumerable.Range(0, 256).Where(r => IsWritable(PolychromeVariant.V2, (byte)r)));
    }

    [Fact]
    public void Colours_are_written_only_when_changed()
    {
        var bus = Controller(3);
        var time = new ManualTime();
        using var dev = Open(bus, time);
        dev.SetZone(0, [Red]);
        dev.Flush();
        int after = bus.Writes;
        for (int i = 0; i < 10; i++) { time.Now += 1100; dev.SetZone(0, [Red]); dev.Flush(); }
        Assert.Equal(after, bus.Writes);

        time.Now += 1100;
        bus.Log.Clear();
        dev.SetZone(1, [Blue]);
        dev.Flush();
        Assert.Equal([(RegSelect, new byte[] { 1 }), (RegV2Color, new byte[] { 0, 0, 255 })], bus.BlockWrites.ToArray());
    }

    [Theory]
    [InlineData((byte)2, 100)]
    [InlineData((byte)3, 1000)]
    public void Colour_updates_are_rate_limited_per_variant_and_the_latest_colour_wins(byte major, int intervalMs)
    {
        var bus = Controller(major);
        var time = new ManualTime();
        using var dev = Open(bus, time);
        Assert.Equal(TimeSpan.FromMilliseconds(intervalMs), dev.WriteInterval);
        dev.SetZone(0, [Red]);
        dev.Flush();
        bus.Log.Clear();

        time.Now += intervalMs / 3;
        dev.SetZone(0, [Green]);
        dev.Flush();
        time.Now += intervalMs / 3;
        dev.SetZone(0, [Blue]);
        dev.Flush();
        Assert.Empty(bus.BlockWrites); // within the window

        time.Now += intervalMs / 2;
        dev.Flush();
        var colourReg = major == 2 ? ModeStatic : RegV2Color;
        Assert.Equal([(RegSelect, new byte[] { 0 }), (colourReg, new byte[] { 0, 0, 255 })], bus.BlockWrites.ToArray());
    }

    [Theory]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    public void All_black_frame_is_written_at_once_even_inside_the_interval(byte major)
    {
        // The engine sends one black frame when lighting pauses: it must not be held back.
        var bus = Controller(major, 1, 1, 0, 0, 0, 30);
        var time = new ManualTime();
        using var dev = Open(bus, time);
        for (int f = 0; f < 5; f++)
        {
            for (int z = 0; z < 3; z++) dev.SetZone(z, [new Rgb((byte)(f + 1), 50, (byte)z)]);
            dev.Flush();
            time.Now += 10;
        }
        bus.Log.Clear();
        for (int z = 0; z < 3; z++) dev.SetZone(z, [new Rgb(0, 0, 0)]);
        dev.Flush();
        var colourReg = major == 2 ? ModeStatic : RegV2Color;
        var colours = bus.BlockWrites.Where(w => w.Reg == colourReg).Select(w => w.Data).ToArray();
        Assert.Equal(3, colours.Length);
        Assert.All(colours, c => Assert.Equal(new byte[] { 0, 0, 0 }, c));

        bus.Log.Clear();
        dev.Flush(); // already dark: nothing more
        Assert.Empty(bus.BlockWrites);
    }

    [Fact]
    public void Flush_throws_IOException_after_repeated_failures_and_stops_writing()
    {
        var bus = Controller(3);
        var time = new ManualTime();
        using var dev = Open(bus, time);
        bus.FailWrites = true;
        for (int i = 0; i < PolychromeDevice.MaxConsecutiveFailures - 1; i++)
        {
            dev.SetZone(0, [new Rgb((byte)i, 0, 0)]);
            dev.Flush();
            time.Now += 1100;
        }
        dev.SetZone(0, [Blue]);
        Assert.Throws<IOException>(dev.Flush);
        Assert.True(dev.Stopped);
        int writes = bus.Writes;
        time.Now += 1100;
        Assert.Throws<IOException>(dev.Flush);
        Assert.Equal(writes, bus.Writes);
    }

    [Fact]
    public void Failed_static_mode_setup_is_refused_and_releases_the_bus()
    {
        var bus = Controller(3);
        bus.FailWrites = true;
        Assert.True(Refused(bus));
        Assert.True(bus.Disposed);
    }

    [Fact]
    public void Dispose_releases_the_bus()
    {
        var bus = Controller(2);
        Open(bus).Dispose();
        Assert.True(bus.Disposed);
    }

    [Fact]
    public void Flush_does_not_allocate()
    {
        var bus = Controller(3, 1, 1, 0, 0, 0, 30);
        var time = new ManualTime();
        using var dev = Open(bus, time);
        bus.Record = false;
        var c = new Rgb[1];
        void Frames(int n)
        {
            for (int f = 0; f < n; f++)
            {
                for (int z = 0; z < 3; z++)
                {
                    c[0] = new Rgb((byte)f, (byte)z, 0);
                    dev.SetZone(z, c);
                }
                dev.Flush();
                time.Now += 34;
            }
        }
        Frames(10);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Frames(1000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(bus.Writes > 100);
    }
}
