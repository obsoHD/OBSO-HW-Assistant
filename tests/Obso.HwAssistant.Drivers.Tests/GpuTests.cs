using System.Runtime.InteropServices;
using Obso.HwAssistant.Drivers.Gpu;
using Obso.HwAssistant.Drivers.Nvidia;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Tests;

/// <summary>Records every bus access, including ones that NAK, so tests can prove which addresses were touched.</summary>
sealed class SpyBus : II2cBus
{
    public string Name => "spy";
    public HashSet<byte> Present { get; } = [];
    public Dictionary<byte, byte[]> Replies { get; } = [];
    public List<(char Op, byte Address, byte[] Data)> Log { get; } = [];
    public bool Disposed { get; private set; }

    public IEnumerable<byte> Touched => Log.Select(l => l.Address).Distinct();
    public List<byte[]> WritesTo(byte address) => Log.Where(l => l.Op == 'W' && l.Address == address && Present.Contains(address)).Select(l => l.Data).ToList();

    public bool WriteBlock(byte address, ReadOnlySpan<byte> data) { Log.Add(('W', address, data.ToArray())); return Present.Contains(address); }

    public int ReadBlock(byte address, Span<byte> data)
    {
        Log.Add(('R', address, []));
        if (!Present.Contains(address)) return -1;
        var a = Replies.GetValueOrDefault(address) ?? [];
        int n = Math.Min(a.Length, data.Length);
        a.AsSpan(0, n).CopyTo(data);
        return n;
    }

    public bool WriteByte(byte address, byte reg, byte value) { Log.Add(('B', address, [reg, value])); return Present.Contains(address); }
    public int ReadByte(byte address, byte reg) { Log.Add(('r', address, [reg])); return Present.Contains(address) ? 0 : -1; }
    public void Dispose() => Disposed = true;
}

/// <summary>Accepts every write and records nothing: for allocation tests.</summary>
sealed class SilentBus : II2cBus
{
    public string Name => "silent";
    public bool WriteBlock(byte address, ReadOnlySpan<byte> data) => true;
    public int ReadBlock(byte address, Span<byte> data) { data.Clear(); data[0] = 0xAB; if (data.Length > 1) data[1] = 0x12; return data.Length; }
    public bool WriteByte(byte address, byte reg, byte value) => true;
    public int ReadByte(byte address, byte reg) => 0;
    public void Dispose() { }
}

/// <summary>A PNY-style controller that keeps its registers, so tests can change its mode behind the driver's back.</summary>
sealed class RegisterBus : II2cBus
{
    public string Name => "registers";
    public Dictionary<byte, byte> Registers { get; } = [];
    public bool Answers { get; set; } = true;
    public int Writes { get; set; }
    public bool WriteBlock(byte address, ReadOnlySpan<byte> data) => false;
    public int ReadBlock(byte address, Span<byte> data) => -1;
    public bool WriteByte(byte address, byte reg, byte value)
    {
        if (!Answers || address != 0x49) return false;
        Registers[reg] = value;
        Writes++;
        return true;
    }
    public int ReadByte(byte address, byte reg) => Answers && address == 0x49 ? Registers.GetValueOrDefault(reg) : -1;
    public void Dispose() { }
}

sealed class SpyHost(II2cBus bus) : II2cHost
{
    public List<(ushort, ushort, ushort, ushort)> Opened { get; } = [];
    public II2cBus? OpenForPci(ushort vendorId, ushort deviceId, ushort subsystemVendorId, ushort subsystemDeviceId)
    {
        Opened.Add((vendorId, deviceId, subsystemVendorId, subsystemDeviceId));
        return bus;
    }
}

public class GpuTests
{
    static DetectedDevice Pci(ushort vid, ushort pid, ushort svid, ushort sdid) =>
        new(new HardwareId(Bus.Pci, vid, pid), "GPU", "", new SubsystemId(svid, sdid));

    static readonly DetectedDevice Gainward = Pci(0x10DE, 0x2C02, 0x10B0, 0xF323);
    static readonly DetectedDevice EagleOc = Pci(0x10DE, 0x2486, 0x1458, 0x405B);
    static readonly DetectedDevice Master = Pci(0x10DE, 0x2486, 0x1458, 0x4051);

    static DeviceEntry Gigabyte(string protocol, string addresses, string probe, string zones = "") => DeviceDatabase.Parse($$"""
        {
          "schema": 1, "id": "test-gpu", "vendor": "Gigabyte", "product": "Test", "kind": "gpu",
          "protocol": "{{protocol}}",
          "match": { "pci": [ { "device": "10DE:2486", "subsystem": "1458:405B" } ] },
          "params": { "i2cAddresses": "{{addresses}}", "probe": "{{probe}}" }
          {{zones}}
        }
        """);

    static readonly byte[] ValidReply = [0xAB, 0x12, 0, 0];

    // ---------- PNY / Gainward ----------

    [Fact]
    public void Pny_identifies_then_initialises_direct_mode_and_sends_colour()
    {
        var bus = new FakeI2c(); bus.Present.Add(0x49);
        var dev = new PnyGpuDriver(new FakeI2cHost(bus)).Open(TestDevices.Entry("gainward-rtx5080-phoenix"), Gainward);
        Assert.NotNull(dev);
        Assert.Equal([(0x49, 0xE0, 0x00), (0x49, 0x60, 0x01), (0x49, 0x6F, 0x64)],
            bus.ByteWrites.Select(w => ((int)w.Address, (int)w.Register, (int)w.Value)));
        bus.ByteWrites.Clear();

        dev.SetZone(0, [new Rgb(10, 20, 30)]);
        dev.Flush();
        Assert.Equal([(0x49, 0x6C, 10), (0x49, 0x6D, 20), (0x49, 0x6E, 30)],
            bus.ByteWrites.Select(w => ((int)w.Address, (int)w.Register, (int)w.Value)));

        bus.ByteWrites.Clear();
        dev.SetZone(0, [new Rgb(10, 20, 30)]);
        dev.Flush();
        Assert.Empty(bus.ByteWrites); // unchanged colour: nothing sent
        Assert.Single(dev.Zones);
        Assert.Equal(DeviceKind.Gpu, dev.Kind);
    }

    [Theory]
    [InlineData(0xE0, 0x01)] // control handed back to the card
    [InlineData(0x60, 0x03)] // another lighting mode
    public void Pny_takes_the_card_back_when_it_leaves_direct_mode_while_dark(byte register, byte value)
    {
        var bus = new RegisterBus();
        var time = new ManualTime();
        var dev = new PnyGpuDriver(new SpyHost(bus), time).Open(TestDevices.Entry("gainward-rtx5080-phoenix"), Gainward)!;
        Assert.Equal(PnyGpuDriver.ModeCheckInterval, Assert.IsAssignableFrom<IKeepAlive>(dev).KeepAliveInterval);
        dev.SetZone(0, [Rgb.Black]);
        dev.Flush();
        bus.Writes = 0;

        time.Now += (long)PnyGpuDriver.ModeCheckInterval.TotalMilliseconds;
        dev.Flush();
        Assert.Equal(0, bus.Writes); // mode holds: only read

        bus.Registers[register] = value;
        bus.Registers[0x6C] = 0xFF;
        time.Now += (long)PnyGpuDriver.ModeCheckInterval.TotalMilliseconds;
        dev.Flush();
        Assert.Equal((0x00, 0x01, 0x64), (bus.Registers[0xE0], bus.Registers[0x60], bus.Registers[0x6F]));
        Assert.Equal((0, 0, 0), (bus.Registers[0x6C], bus.Registers[0x6D], bus.Registers[0x6E])); // black sent again
    }

    [Fact]
    public void Pny_retries_the_mode_check_when_the_card_does_not_answer()
    {
        var bus = new RegisterBus();
        var time = new ManualTime();
        var dev = new PnyGpuDriver(new SpyHost(bus), time).Open(TestDevices.Entry("gainward-rtx5080-phoenix"), Gainward)!;
        dev.SetZone(0, [Rgb.Black]);
        dev.Flush();

        bus.Registers[0xE0] = 0x01;
        bus.Answers = false;
        time.Now += (long)PnyGpuDriver.ModeCheckInterval.TotalMilliseconds;
        dev.Flush(); // one missed answer is tolerated

        bus.Answers = true;
        dev.Flush(); // no need to wait for the next interval
        Assert.Equal(0x00, bus.Registers[0xE0]);
    }

    [Fact]
    public void Pny_refuses_and_writes_nothing_when_the_controller_does_not_answer()
    {
        var bus = new SpyBus(); // nothing present
        var dev = new PnyGpuDriver(new SpyHost(bus)).Open(TestDevices.Entry("gainward-rtx5080-phoenix"), Gainward);
        Assert.Null(dev);
        Assert.DoesNotContain(bus.Log, l => l.Op is 'B' or 'W');
        Assert.Equal([(byte)0x49], bus.Touched);
        Assert.True(bus.Disposed);
    }

    [Fact]
    public void Pny_refuses_without_a_host_or_on_another_card()
    {
        var entry = TestDevices.Entry("gainward-rtx5080-phoenix");
        Assert.Null(new PnyGpuDriver(null).Open(entry, Gainward));

        var bus = new SpyBus(); bus.Present.Add(0x49);
        var host = new SpyHost(bus);
        var driver = new PnyGpuDriver(host);
        Assert.Null(driver.Open(entry, Pci(0x10DE, 0x2C02, 0x10B0, 0xF324)));        // other subsystem
        Assert.Null(driver.Open(entry, Gainward with { Subsystem = null }));          // no subsystem
        Assert.Null(driver.Open(entry, new DetectedDevice(new HardwareId(Bus.Usb, 0x10DE, 0x2C02), "x", "", new SubsystemId(0x10B0, 0xF323))));
        Assert.Empty(host.Opened);
        Assert.Empty(bus.Log);
    }

    [Theory]
    [InlineData("0x00")]
    [InlineData("0x78")]
    [InlineData("73")]
    [InlineData("0x49 0x4A")]
    public void Pny_refuses_invalid_addresses(string address)
    {
        var entry = TestDevices.Entry("gainward-rtx5080-phoenix");
        entry.Params!["i2cAddress"] = address;
        var bus = new SpyBus(); bus.Present.Add(0x49);
        Assert.Null(new PnyGpuDriver(new SpyHost(bus)).Open(entry, Gainward));
        Assert.Empty(bus.Log);
    }

    [Fact]
    public void Pny_opens_the_bus_of_the_exact_card()
    {
        var bus = new SpyBus(); bus.Present.Add(0x49);
        var host = new SpyHost(bus);
        using var dev = new PnyGpuDriver(host).Open(TestDevices.Entry("gainward-rtx5080-phoenix"), Gainward);
        Assert.Equal([((ushort)0x10DE, (ushort)0x2C02, (ushort)0x10B0, (ushort)0xF323)], host.Opened);
    }

    // ---------- Gigabyte single zone ----------

    [Fact]
    public void Vision_probes_listed_addresses_in_order_and_uses_the_first_valid_one()
    {
        var bus = new SpyBus();
        bus.Present.UnionWith([0x32, 0x63]);
        bus.Replies[0x32] = [0x00, 0x00, 0, 0]; // answers, but isn't the controller
        bus.Replies[0x63] = ValidReply;
        var dev = new GigabyteVisionDriver(new SpyHost(bus)).Open(TestDevices.Entry("gigabyte-rtx-3060-ti-eagle-oc-2486-405b"), EagleOc);
        Assert.NotNull(dev);

        Assert.Equal([('W', 0x32), ('R', 0x32), ('W', 0x63), ('R', 0x63), ('W', 0x63)],
            bus.Log.Select(l => (l.Op, (int)l.Address)));
        Assert.Equal([0xAB, 0, 0, 0, 0, 0, 0, 0], bus.Log[0].Data);   // 8 bytes at 0x32
        Assert.Equal([0xAB, 0, 0, 0], bus.Log[2].Data);               // 4 bytes at 0x63
        Assert.Equal([0x88, 0x01, 0x05, 0x63], bus.Log[4].Data);      // static mode

        dev.SetZone(0, [new Rgb(1, 2, 3)]);
        dev.Flush();
        dev.Flush();
        Assert.Equal([0x40, 1, 2, 3], bus.WritesTo(0x63).Last());
        Assert.Equal(2, bus.WritesTo(0x63).Count(w => w[0] != 0xAB)); // mode + one colour, second flush skipped
    }

    [Theory]
    [InlineData(new byte[] { 0xAB, 0x10, 0, 0 }, true)]
    [InlineData(new byte[] { 0xAB, 0x11, 0, 0 }, true)]
    [InlineData(new byte[] { 0xAB, 0x12, 0, 0 }, true)]
    [InlineData(new byte[] { 0xAB, 0x14, 0, 0 }, true)]
    [InlineData(new byte[] { 0xAB, 0x13, 0, 0 }, false)]
    [InlineData(new byte[] { 0xAA, 0x12, 0, 0 }, false)]
    [InlineData(new byte[] { 0xAB, 0x12 }, false)] // short read
    [InlineData(new byte[0], false)]
    public void Vision_probe_reply_decides(byte[] reply, bool accepted)
    {
        var bus = new SpyBus(); bus.Present.Add(0x62); bus.Replies[0x62] = reply;
        var dev = new GigabyteVisionDriver(new SpyHost(bus)).Open(Gigabyte("gpu-i2c-gigabyte-vision", "0x62", "true"), EagleOc);
        Assert.Equal(accepted, dev is not null);
        if (!accepted)
        {
            Assert.True(bus.Disposed);
            Assert.All(bus.Log.Where(l => l.Op == 'W'), w => Assert.Equal(0xAB, w.Data[0])); // nothing but the probe
        }
    }

    [Theory]
    [InlineData("0x32", 8)]
    [InlineData("0x62", 8)]
    [InlineData("0x63", 4)]
    [InlineData("0x47", 4)]
    public void Vision_packets_are_always_padded_to_the_address_length(string address, int length)
    {
        var bus = new SpyBus();
        byte a = Convert.ToByte(address, 16);
        bus.Present.Add(a); bus.Replies[a] = ValidReply;
        var dev = new GigabyteVisionDriver(new SpyHost(bus)).Open(Gigabyte("gpu-i2c-gigabyte-vision", address, "true"), EagleOc)!;
        dev.SetZone(0, [new Rgb(255, 128, 7)]);
        dev.Flush();
        var writes = bus.Log.Where(l => l.Op == 'W').ToList();
        Assert.Equal(3, writes.Count);
        Assert.All(writes, w => Assert.Equal(length, w.Data.Length));
        Assert.All(writes, w => Assert.All(w.Data.Skip(4), b => Assert.Equal(0, b)));
        Assert.Equal(new byte[] { 0x40, 255, 128, 7 }, writes[2].Data.Take(4));
    }

    [Fact]
    public void Vision_never_touches_an_address_that_is_not_listed()
    {
        var bus = new SpyBus();
        bus.Present.UnionWith(Enumerable.Range(0x08, 0x70).Select(i => (byte)i)); // everything answers
        foreach (var a in bus.Present) bus.Replies[a] = [0, 0, 0, 0];             // but nothing is valid
        Assert.Null(new GigabyteVisionDriver(new SpyHost(bus)).Open(Gigabyte("gpu-i2c-gigabyte-vision", "0x32 0x63", "true"), EagleOc));
        Assert.Equal([(byte)0x32, (byte)0x63], bus.Touched.Order());
    }

    [Fact]
    public void Vision_without_probe_needs_exactly_one_address()
    {
        var bus = new SpyBus(); bus.Present.UnionWith([0x32, 0x62]);
        Assert.Null(new GigabyteVisionDriver(new SpyHost(bus)).Open(Gigabyte("gpu-i2c-gigabyte-vision", "0x32 0x62", "false"), EagleOc));
        Assert.Empty(bus.Log);

        var dev = new GigabyteVisionDriver(new SpyHost(bus)).Open(Gigabyte("gpu-i2c-gigabyte-vision", "0x62", "false"), EagleOc);
        Assert.NotNull(dev);
        Assert.Equal([0x88, 0x01, 0x05, 0x63, 0, 0, 0, 0], Assert.Single(bus.Log).Data); // no probe, straight to mode
    }

    [Theory]
    [InlineData("0x32 0x32", "true")]
    [InlineData("0x32 0x62 0x63 0x47 0x48", "true")]
    [InlineData("0x32 garbage", "true")]
    [InlineData("", "true")]
    [InlineData("0x62", "yes")]
    public void Vision_refuses_bad_parameters(string addresses, string probe)
    {
        var bus = new SpyBus(); bus.Present.UnionWith([0x32, 0x62]);
        Assert.Null(new GigabyteVisionDriver(new SpyHost(bus)).Open(Gigabyte("gpu-i2c-gigabyte-vision", addresses, probe), EagleOc));
        Assert.Empty(bus.Log);
    }

    [Fact]
    public void Vision_refuses_when_the_mode_write_fails()
    {
        var bus = new SpyBus(); // 0x62 absent: write NAKs
        Assert.Null(new GigabyteVisionDriver(new SpyHost(bus)).Open(Gigabyte("gpu-i2c-gigabyte-vision", "0x62", "false"), EagleOc));
        Assert.True(bus.Disposed);
    }

    // ---------- Gigabyte multi zone ----------

    [Fact]
    public void Master_initialises_and_colours_each_zone_with_8_byte_packets()
    {
        var bus = new SpyBus(); bus.Present.Add(0x66); bus.Replies[0x66] = ValidReply;
        var dev = new GigabyteMasterDriver(new SpyHost(bus)).Open(TestDevices.Entry("gigabyte-aorus-rtx-3060-ti-master-2486-4051"), Master);
        Assert.NotNull(dev);
        Assert.Equal(4, dev.Zones.Count);

        var writes = bus.Log.Where(l => l.Op == 'W').ToList();
        Assert.Equal([0xAB, 0, 0, 0, 0, 0, 0, 0], writes[0].Data);
        for (int z = 0; z < 4; z++) // the mode packet numbers zones from 1
            Assert.Equal([0x88, 0x01, 0x06, 0x63, 0x08, (byte)(z + 1), 0, 0], writes[1 + z].Data);

        bus.Log.Clear();
        for (int z = 0; z < 4; z++) dev.SetZone(z, [new Rgb((byte)z, 0x10, 0x20)]);
        dev.Flush();
        Assert.Equal(4, bus.Log.Count);
        for (int z = 0; z < 4; z++) Assert.Equal([0x40, (byte)z, 0x10, 0x20, (byte)z, 0, 0, 0], bus.Log[z].Data);

        bus.Log.Clear();
        dev.SetZone(2, [new Rgb(9, 9, 9)]);
        dev.Flush();
        Assert.Equal([0x40, 9, 9, 9, 2, 0, 0, 0], Assert.Single(bus.Log).Data); // only the changed zone
        Assert.All(bus.Touched, a => Assert.Equal(0x66, a));
    }

    [Fact]
    public void Master_uses_listed_zones_and_refuses_more_than_eight()
    {
        var bus = new SpyBus(); bus.Present.Add(0x66); bus.Replies[0x66] = ValidReply;
        var two = Gigabyte("gpu-i2c-gigabyte-master", "0x66", "true", """, "zones": [ { "name": "Fan", "leds": 1 }, { "name": "Logo", "leds": 1 } ]""");
        var dev = new GigabyteMasterDriver(new SpyHost(bus)).Open(two, EagleOc)!;
        Assert.Equal(["Fan", "Logo"], dev.Zones.Select(z => z.Name));

        var nine = Gigabyte("gpu-i2c-gigabyte-master", "0x66", "true",
            ", \"zones\": [" + string.Join(',', Enumerable.Range(1, 9).Select(i => $"{{ \"name\": \"Z{i}\", \"leds\": 1 }}")) + "]");
        var bus2 = new SpyBus(); bus2.Present.Add(0x66); bus2.Replies[0x66] = ValidReply;
        Assert.Null(new GigabyteMasterDriver(new SpyHost(bus2)).Open(nine, EagleOc));
        Assert.Empty(bus2.Log);
    }

    [Fact]
    public void Master_probes_every_address_including_0x50()
    {
        // A controller that doesn't answer the probe is never written to, whatever its address.
        var bus = new SpyBus(); bus.Present.Add(0x50);
        Assert.Null(new GigabyteMasterDriver(new SpyHost(bus)).Open(Gigabyte("gpu-i2c-gigabyte-master", "0x50", "true"), EagleOc));
        Assert.Equal([0xAB, 0, 0, 0, 0, 0, 0, 0], Assert.Single(bus.Log, l => l.Op == 'W').Data);

        var bus2 = new SpyBus(); bus2.Present.UnionWith([0x50, 0x66]); bus2.Replies[0x50] = ValidReply;
        var dev = new GigabyteMasterDriver(new SpyHost(bus2)).Open(Gigabyte("gpu-i2c-gigabyte-master", "0x66 0x50", "true"), EagleOc);
        Assert.NotNull(dev);
        Assert.Contains(bus2.Log, l => l.Op == 'R' && l.Address == 0x50);
    }

    [Fact]
    public void Master_rejects_a_bad_probe_reply()
    {
        var bus = new SpyBus(); bus.Present.Add(0x70); bus.Replies[0x70] = [0xAB, 0x99, 0, 0];
        Assert.Null(new GigabyteMasterDriver(new SpyHost(bus)).Open(TestDevices.Entry("gigabyte-aorus-rtx-3060-ti-elite-rev-2-lhr-2489-4076"),
            Pci(0x10DE, 0x2489, 0x1458, 0x4076)));
        Assert.Single(bus.Log, l => l.Op == 'W');
    }

    // ---------- shared behaviour ----------

    [Fact]
    public void A_device_stops_writing_after_repeated_failures()
    {
        var bus = new SpyBus(); bus.Present.Add(0x49);
        var dev = (I2cLightingDevice)new PnyGpuDriver(new SpyHost(bus)).Open(TestDevices.Entry("gainward-rtx5080-phoenix"), Gainward)!;
        bus.Present.Clear(); // card gone
        bus.Log.Clear();
        for (int i = 0; i < I2cLightingDevice.MaxConsecutiveFailures - 1; i++) { dev.SetZone(0, [new Rgb((byte)i, 0, 0)]); dev.Flush(); }
        Assert.False(dev.Stopped);
        // The last failure stops it, and from then on every frame throws so the engine drops the
        // device and the UI shows the error; nothing more reaches the bus.
        dev.SetZone(0, [new Rgb(0xFF, 0, 0)]);
        Assert.Throws<IOException>(dev.Flush);
        Assert.True(dev.Stopped);
        for (int i = 0; i < 10; i++) Assert.Throws<IOException>(dev.Flush);
        Assert.Equal(I2cLightingDevice.MaxConsecutiveFailures, bus.Log.Count(l => l.Op == 'B'));
    }

    [Fact]
    public void Frames_do_not_allocate()
    {
        var host = new SpyHost(new SilentBus());
        ILightingDevice[] devices =
        [
            new PnyGpuDriver(host).Open(TestDevices.Entry("gainward-rtx5080-phoenix"), Gainward)!,
            new GigabyteVisionDriver(host).Open(TestDevices.Entry("gigabyte-rtx-3060-ti-eagle-oc-2486-405b"), EagleOc)!,
            new GigabyteMasterDriver(host).Open(TestDevices.Entry("gigabyte-aorus-rtx-3060-ti-master-2486-4051"), Master)!,
        ];
        var leds = new Rgb[1];
        void Frames(int n)
        {
            for (int i = 0; i < n; i++)
                foreach (var d in devices)
                {
                    leds[0] = new Rgb((byte)i, (byte)(i * 3), (byte)(i * 7));
                    for (int z = 0; z < d.Zones.Count; z++) d.SetZone(z, leds);
                    d.Flush();
                }
        }
        Frames(10);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Frames(1000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Shipped_gpu_entries_are_preview_and_parse_for_their_driver()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "devices"), "*.json"))
        {
            var e = DeviceDatabase.Parse(File.ReadAllBytes(file));
            if (!e.Protocol.StartsWith("gpu-i2c-", StringComparison.Ordinal)) continue;
            // Planned (never opened by the app until tested on real hardware, #23): an entry that would
            // write without identifying the controller first, and the multi-zone cards whose packet
            // details are unconfirmed.
            bool planned = GpuI2c.Probe(e) == false || e.Protocol == "gpu-i2c-gigabyte-master";
            Assert.Equal(planned ? SupportLevel.Planned : SupportLevel.Preview, e.Support);
            if (e.Protocol == "gpu-i2c-pny") Assert.NotNull(GpuI2c.Address(e));
            else
            {
                Assert.NotNull(GpuI2c.Addresses(e));
                Assert.NotNull(GpuI2c.Probe(e));
            }
        }
    }

    // ---------- NVAPI request layout (no NVAPI calls) ----------

    [Fact]
    public void Nvapi_i2c_info_matches_the_public_header_layout()
    {
        Assert.True(Environment.Is64BitProcess);
        Assert.Equal(64, Marshal.SizeOf<NvI2cInfoV3>());
        Assert.Equal(0x30040u, NvI2cInfoV3.MakeVersion());
        (string Field, int Offset)[] expected =
        [
            ("Version", 0), ("DisplayMask", 4), ("IsDdcPort", 8), ("I2cDevAddress", 9), ("RegAddress", 16),
            ("RegAddressSize", 24), ("Data", 32), ("DataSize", 40), ("I2cSpeed", 44), ("I2cSpeedKhz", 48),
            ("PortId", 52), ("IsPortIdSet", 56),
        ];
        foreach (var (field, offset) in expected) Assert.Equal(offset, (int)Marshal.OffsetOf<NvI2cInfoV3>(field));
    }

    [Fact]
    public void Nvapi_requests_shift_the_address_and_omit_an_absent_register()
    {
        var block = NvApiI2cBus.Request(0x49, 1234, 0, 5678, 8, 1);
        Assert.Equal(0x92, block.I2cDevAddress);
        Assert.Equal(IntPtr.Zero, block.RegAddress);
        Assert.Equal(0u, block.RegAddressSize);
        Assert.Equal(8u, block.DataSize);
        Assert.Equal(0xFFFFu, block.I2cSpeed);
        Assert.Equal(0, block.I2cSpeedKhz);
        Assert.Equal(0, block.IsDdcPort);
        Assert.Equal(0u, block.DisplayMask);
        Assert.Equal(1, block.PortId);
        Assert.Equal(1u, block.IsPortIdSet);
        Assert.Equal(NvI2cInfoV3.MakeVersion(), block.Version);

        var reg = NvApiI2cBus.Request(0x49, 1234, 1, 5678, 1, 1);
        Assert.Equal((IntPtr)1234, reg.RegAddress);
        Assert.Equal(1u, reg.RegAddressSize);
    }

    [Fact]
    public void Gaming_oc_pro_rev_1_is_planned_because_its_controller_does_not_answer_the_probe()
    {
        var e = TestDevices.Entry("gigabyte-rtx-3060-ti-gaming-oc-pro-2486-405e");
        Assert.Equal(SupportLevel.Planned, e.Support);
        Assert.False(GpuI2c.Probe(e));
        Assert.Equal([(byte)0x62], GpuI2c.Addresses(e)!);
    }

    [Fact]
    public void Nvapi_refuses_ambiguous_gpu_matches()
    {
        Assert.Equal(-1, NvApiI2cHost.PickSingle([]));
        Assert.Equal(3, NvApiI2cHost.PickSingle([3]));
        Assert.Equal(-1, NvApiI2cHost.PickSingle([1, 2])); // two identical cards: can't tell which one the scan saw
    }

    [Fact]
    public void Nvapi_host_ignores_non_nvidia_devices_without_loading_nvapi()
    {
        Assert.Null(new NvApiI2cHost().OpenForPci(0x1002, 0x73BF, 0x1458, 0x2313));
    }
}
