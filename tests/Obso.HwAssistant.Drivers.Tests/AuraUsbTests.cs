using System.Text;
using Obso.HwAssistant.Drivers.Asus;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Tests;

public class AuraUsbTests
{
    const ushort Vid = 0x0B05, Pid = 0x1939;

    static byte[] FirmwareReply(string name)
    {
        var r = new byte[65];
        r[0] = 0xEC; r[1] = 0x02;
        Encoding.ASCII.GetBytes(name).CopyTo(r, 2);
        return r;
    }

    static byte[] ConfigReply(int argb, int boardLeds, int rgbHeaders)
    {
        var r = new byte[65];
        r[0] = 0xEC; r[1] = 0x30;
        r[6] = (byte)argb; r[31] = (byte)boardLeds; r[33] = (byte)rgbHeaders;
        return r;
    }

    /// <summary>A controller like ours: AULA3 firmware, 1 ARGB header, 3 board LEDs, 2 × 12 V headers.</summary>
    static FakeHid Controller(FakeHidHost host, string firmware = "AULA3-AR42-0222", int argb = 1, int board = 3, int rgb = 2, int iface = 2)
    {
        var hid = host.Add(Vid, Pid, iface);
        hid.OnRead = last => last?[1] switch
        {
            0x82 => FirmwareReply(firmware),
            0xB0 => ConfigReply(argb, board, rgb),
            _ => null,
        };
        return hid;
    }

    static DetectedDevice Detected => new(new HardwareId(Bus.Usb, Vid, Pid), "USB Input Device", "fake");

    static DeviceEntry Entry(string? colorOrder = null, string? argbLeds = null)
    {
        var e = TestDevices.Entry("asus-aura-usb-aula3");
        if (colorOrder is not null) e.Params!["colorOrder"] = colorOrder;
        if (argbLeds is not null) e.Params!["argbLeds"] = argbLeds;
        return e;
    }

    static AuraUsbDevice Open(FakeHidHost host, DeviceEntry? entry = null) =>
        Assert.IsType<AuraUsbDevice>(new AuraUsbDriver(host).Open(entry ?? Entry(), Detected));

    static Rgb[] Fill(int n, Func<int, Rgb> f) => Enumerable.Range(0, n).Select(f).ToArray();

    [Fact]
    public void Entry_is_preview_with_defaults()
    {
        var e = TestDevices.Entry("asus-aura-usb-aula3");
        Assert.Equal(SupportLevel.Preview, e.Support);
        Assert.Equal(60, e.Param("argbLeds"));
        Assert.Equal("RGB", e.Params!["colorOrder"]);
        Assert.Contains(BuiltInDrivers.Create(new FakeHidHost(), null), d => d.Protocol == e.Protocol);
    }

    [Fact]
    public void An_endpoint_that_fails_to_open_is_skipped()
    {
        var host = new FakeHidHost();
        var broken = host.Add(Vid, Pid, 2, usagePage: 0xFF72); // tried first (vendor page), throws on open
        broken.FailOpen = true;
        Controller(host);
        using var dev = Open(host);
        Assert.Equal("AULA3-AR42-0222", dev.Firmware);
        Assert.Empty(broken.Writes);
    }

    [Fact]
    public void Config_reply_becomes_zones()
    {
        var host = new FakeHidHost();
        Controller(host, argb: 2, board: 3, rgb: 2);
        using var dev = Open(host, Entry(argbLeds: "45"));

        Assert.Equal(DeviceKind.Motherboard, dev.Kind);
        Assert.Equal("AULA3-AR42-0222", dev.Firmware);
        Assert.Equal(
            [new LightingZone("ARGB header 1", 45), new LightingZone("ARGB header 2", 45), new LightingZone("Board and 12 V headers", 5)],
            dev.Zones);
    }

    [Fact]
    public void Parses_config_at_documented_offsets()
    {
        Assert.Equal(new AuraUsbConfig(1, 3, 2), AuraUsbProtocol.ParseConfig(ConfigReply(1, 3, 2)));
        Assert.Null(AuraUsbProtocol.ParseConfig(FirmwareReply("AULA3")));
        Assert.Equal("AULA3-AR42-0222", AuraUsbProtocol.ParseFirmware(FirmwareReply("AULA3-AR42-0222")));
    }

    [Fact]
    public void ArgbLeds_is_capped_by_maxLedsPerHeader()
    {
        var host = new FakeHidHost();
        Controller(host);
        using var dev = Open(host, Entry(argbLeds: "500"));
        Assert.Equal(120, dev.Zones[0].LedCount);
    }

    [Theory]
    [InlineData("AURA-NOT-A-CONTROLLER")]
    [InlineData("")]
    [InlineData("LED-Controller")]
    public void Refuses_without_AULA_firmware_and_writes_only_the_query(string firmware)
    {
        var host = new FakeHidHost();
        var hid = Controller(host, firmware);
        Assert.Null(new AuraUsbDriver(host).Open(Entry(), Detected));
        Assert.Single(hid.Writes);
        Assert.Equal(0x82, hid.Writes[0][1]);
        Assert.True(hid.Disposed);
    }

    [Fact]
    public void Refuses_when_the_controller_does_not_answer()
    {
        var host = new FakeHidHost();
        var hid = host.Add(Vid, Pid, 2);
        Assert.Null(new AuraUsbDriver(host).Open(Entry(), Detected));
        Assert.True(hid.Disposed);
    }

    [Fact]
    public void Only_uses_the_configured_interface()
    {
        var host = new FakeHidHost();
        var other = Controller(host, iface: 0);
        Assert.Null(new AuraUsbDriver(host).Open(Entry(), Detected));
        Assert.Empty(other.Writes);
    }

    [Fact]
    public void Init_sends_setup_then_direct_mode_per_channel()
    {
        var host = new FakeHidHost();
        var hid = Controller(host, argb: 1, board: 3, rgb: 2);
        using var dev = Open(host);

        Assert.All(hid.Writes, w => Assert.Equal(65, w.Length));
        var writes = hid.Writes.Select(w => w[..6]).ToList();
        Assert.Equal(
            [
                [0xEC, 0x82, 0, 0, 0, 0],
                [0xEC, 0xB0, 0, 0, 0, 0],
                [0xEC, 0x52, 0x53, 0x00, 0x01, 0],
                [0xEC, 0x35, 0x00, 0x00, 0x00, 0xFF],
                [0xEC, 0x35, 0x04, 0x00, 0x00, 0xFF],
            ],
            writes);
    }

    [Fact]
    public void Frame_is_split_at_20_LEDs_with_apply_only_on_the_last_packet()
    {
        var host = new FakeHidHost();
        var hid = Controller(host, argb: 1, board: 3, rgb: 2);
        using var dev = Open(host); // 60 ARGB LEDs, 5 board LEDs
        hid.Writes.Clear();

        dev.SetZone(0, Fill(60, i => new Rgb((byte)i, (byte)(i + 100), (byte)(i + 200))));
        dev.SetZone(1, Fill(5, i => new Rgb(9, 8, (byte)i)));
        dev.Flush();

        var headers = hid.Writes.Select(w => (w[1], w[2], w[3], w[4])).ToList();
        Assert.Equal(
            [
                ((byte)0x40, (byte)0x00, (byte)0, (byte)20),
                ((byte)0x40, (byte)0x00, (byte)20, (byte)20),
                ((byte)0x40, (byte)0x80, (byte)40, (byte)20),
                ((byte)0x40, (byte)0x84, (byte)0, (byte)5),
            ],
            headers);

        // LED 25 is the 6th LED of the second packet
        var p = hid.Writes[1];
        Assert.Equal(new byte[] { 25, 125, 225 }, p[(5 + 5 * 3)..(5 + 6 * 3)]);
        // Board channel: 5 LEDs of colour, rest of the report zero
        Assert.Equal(new byte[] { 9, 8, 4 }, hid.Writes[3][(5 + 4 * 3)..(5 + 5 * 3)]);
        Assert.All(hid.Writes[3][(5 + 5 * 3)..], b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData("RGB", new byte[] { 10, 20, 30 })]
    [InlineData("RBG", new byte[] { 10, 30, 20 })]
    [InlineData("GRB", new byte[] { 20, 10, 30 })]
    [InlineData("grb", new byte[] { 20, 10, 30 })]
    [InlineData("BGR", new byte[] { 30, 20, 10 })]
    [InlineData("nonsense", new byte[] { 10, 20, 30 })]
    [InlineData("RRG", new byte[] { 10, 20, 30 })]
    public void Colour_order_is_applied_when_packing(string order, byte[] expected)
    {
        var host = new FakeHidHost();
        var hid = Controller(host, argb: 0, board: 1, rgb: 0);
        using var dev = Open(host, Entry(colorOrder: order));
        hid.Writes.Clear();

        dev.SetZone(0, [new Rgb(10, 20, 30)]);
        dev.Flush();

        Assert.Equal(expected, hid.Writes.Single()[5..8]);
    }

    [Fact]
    public void Unchanged_channels_are_skipped()
    {
        var host = new FakeHidHost();
        var hid = Controller(host, argb: 1, board: 3, rgb: 2);
        using var dev = Open(host);
        dev.Flush();
        hid.Writes.Clear();

        dev.Flush();
        Assert.Empty(hid.Writes);

        dev.SetZone(1, Fill(5, _ => new Rgb(1, 2, 3)));
        dev.Flush();
        Assert.Equal(0x84, hid.Writes.Single()[2]);
    }

    [Fact]
    public void First_flush_sends_every_channel_even_if_black()
    {
        var host = new FakeHidHost();
        var hid = Controller(host, argb: 1, board: 3, rgb: 2);
        using var dev = Open(host);
        hid.Writes.Clear();
        dev.Flush();
        Assert.Equal(4, hid.Writes.Count);
    }

    [Fact]
    public void Transport_failure_is_an_IOException()
    {
        using var device = new AuraUsbDevice("t", "AULA3", new ThrowingHid(), new AuraUsbConfig(0, 1, 0), 60, 20, ColorOrder.Default);
        var ex = Assert.Throws<IOException>(device.Flush);
        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public void Dispose_sends_nothing_and_closes_the_device()
    {
        var host = new FakeHidHost();
        var hid = Controller(host);
        var dev = Open(host);
        hid.Writes.Clear();
        dev.Dispose();
        Assert.Empty(hid.Writes);
        Assert.True(hid.Disposed);
        Assert.Throws<ObjectDisposedException>(dev.Flush);
    }

    [Fact]
    public void Flush_does_not_allocate()
    {
        var dev = new AuraUsbDevice("t", "AULA3", new NullHid(), new AuraUsbConfig(3, 3, 2), 120, 20, ColorOrder.Default);
        var a = Fill(120, i => new Rgb((byte)i, 1, 2));
        var b = Fill(120, i => new Rgb(3, (byte)i, 4));
        var small = Fill(5, i => new Rgb(5, 6, (byte)i));

        void Frame(Rgb[] leds)
        {
            for (int z = 0; z < 3; z++) dev.SetZone(z, leds);
            dev.SetZone(3, small);
            dev.Flush();
        }

        Frame(a); Frame(b); // warm up
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) Frame(i % 2 == 0 ? a : b);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>Accepts writes without recording them, so it allocates nothing itself.</summary>
    sealed class NullHid : IHidDevice
    {
        public int OutputReportLength => 65;
        public int InputReportLength => 65;
        public int FeatureReportLength => 0;
        public void Write(ReadOnlySpan<byte> report) { }
        public int Read(Span<byte> report, int timeoutMs) => 0;
        public void SetFeature(ReadOnlySpan<byte> report) { }
        public void GetFeature(Span<byte> report) { }
        public void Dispose() { }
    }

    sealed class ThrowingHid : IHidDevice
    {
        public int OutputReportLength => 65;
        public int InputReportLength => 65;
        public int FeatureReportLength => 0;
        public void Write(ReadOnlySpan<byte> report) => throw new TimeoutException("unplugged");
        public int Read(Span<byte> report, int timeoutMs) => 0;
        public void SetFeature(ReadOnlySpan<byte> report) { }
        public void GetFeature(Span<byte> report) { }
        public void Dispose() { }
    }
}
