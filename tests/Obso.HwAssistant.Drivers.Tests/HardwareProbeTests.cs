using Obso.HwAssistant.Drivers.Diagnostics;
using Obso.HwAssistant.Drivers.Nvidia;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Drivers.Tests;

/// <summary>Enumeration only: the probe gets no way to open a device.</summary>
sealed class FakeInspector : IHidInspector
{
    public Dictionary<(ushort, ushort), List<HidEndpointDetails>> Devices { get; } = [];
    public bool Throw { get; set; }

    public IReadOnlyList<HidEndpointDetails> Describe(ushort vendorId, ushort productId) =>
        Throw ? throw new IOException("boom") : Devices.GetValueOrDefault((vendorId, productId)) ?? [];
}

sealed class FakeNvApi(NvApiGpuList list) : INvGpuInfoSource
{
    public int Calls { get; private set; }
    public NvApiGpuList Read() { Calls++; return list; }
}

public class HardwareProbeTests
{
    // Paths as Windows writes them, with a serial-like instance part that must never reach the report.
    const string Instance = "#7&1a2b3c4d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    const string Secret = "1a2b3c4d";

    static HidEndpointDetails Ep(ushort vid, ushort pid, string idPart, int iface, uint usage, int input, int output, int feature, byte[]? featureIds = null) =>
        new(new HidEndpoint(vid, pid, iface, (ushort)(usage >> 16), (ushort)usage, $@"\\?\hid#vid_{vid:x4}&pid_{pid:x4}{idPart}{Instance}"),
            input, output, feature, [usage], input > 0 ? [0] : [], output > 0 ? [0] : [], featureIds ?? [], null);

    static DetectedDevice Usb(ushort vid, ushort pid) =>
        new(new HardwareId(Bus.Usb, vid, pid), "Some device", $@"USB\VID_{vid:X4}&PID_{pid:X4}\SERIAL{Secret}");

    static DetectedDevice Gpu => new(new HardwareId(Bus.Pci, 0x10DE, 0x2C02), "NVIDIA GeForce RTX 5080",
        $@"PCI\VEN_10DE&DEV_2C02&SUBSYS_F32310B0&REV_A1\4&{Secret}&0&0008", new SubsystemId(0x10B0, 0xF323), "Display");

    static readonly NvGpuPciIds Rtx5080 = new(0x2C0210DE, 0xF32310B0, 0xA1, 0x2C02);

    [Fact]
    public void Razer_keyboard_lists_endpoints_and_the_one_the_driver_picks()
    {
        var hid = new FakeInspector();
        hid.Devices[(0x1532, 0x0287)] =
        [
            Ep(0x1532, 0x0287, "&mi_00", 0, 0x00010006, 9, 2, 0),
            Ep(0x1532, 0x0287, "&mi_00&col03&col01", 0, 0x000C0001, 3, 0, 0),
            Ep(0x1532, 0x0287, "&mi_03", 3, 0x00010000, 0, 0, 91),
            Ep(0x1532, 0x0287, "&mi_04", 4, 0x00590001, 0, 0, 51, [1, 2]),
        ];
        var text = HardwareProbe.Run([(TestDevices.Entry("razer-blackwidow-v4"), Usb(0x1532, 0x0287))], hid, new FakeNvApi(new([], null)));

        Assert.Contains("- Razer BlackWidow V4 (razer-blackwidow-v4, protocol razer-hid, USB 1532:0287)", text);
        Assert.Contains("  - MI_03: usage 0001:0000; report bytes in 0, out 0, feature 91; report ids in -, out -, feature -", text);
        Assert.Contains("  - MI_00 COL03 COL01: usage 000C:0001", text);
        Assert.Contains("feature 51; report ids in -, out -, feature 01,02", text);
        Assert.Contains("  - driver would pick: MI_03", text);
        AssertPrivate(text);
    }

    [Fact]
    public void Says_so_when_no_endpoint_has_the_lengths_the_driver_needs()
    {
        var hid = new FakeInspector();
        hid.Devices[(0x1532, 0x0099)] = [Ep(0x1532, 0x0099, "&mi_03", 3, 0x000C0001, 0, 0, 64)];
        var text = HardwareProbe.Run([(TestDevices.Entry("razer-basilisk-v3"), Usb(0x1532, 0x0099))], hid, new FakeNvApi(new([], null)));

        Assert.Contains("driver tries, in order: MI_03 (lengths don't fit)", text);
        Assert.Contains("driver would pick: nothing (no candidate has the report lengths it needs)", text);
    }

    [Fact]
    public void Aura_and_corsair_rules_follow_their_drivers()
    {
        var hid = new FakeInspector();
        hid.Devices[(0x0B05, 0x1939)] = [Ep(0x0B05, 0x1939, "&mi_02", 2, 0xFF7200A1, 65, 65, 0)];
        hid.Devices[(0x1B1C, 0x0C3F)] =
        [
            Ep(0x1B1C, 0x0C3F, "&mi_00", 0, 0xFF420001, 513, 513, 0),
            Ep(0x1B1C, 0x0C3F, "&mi_01", 1, 0xFF420002, 33, 0, 0),
        ];
        var text = HardwareProbe.Run(
            [(TestDevices.Entry("asus-aura-usb-aula3"), Usb(0x0B05, 0x1939)), (TestDevices.Entry("corsair-icue-link-hub"), Usb(0x1B1C, 0x0C3F))],
            hid, new FakeNvApi(new([], null)));

        Assert.Contains("  - MI_02: usage FF72:00A1; report bytes in 65, out 65, feature 0", text);
        Assert.Contains("  - MI_00: usage FF42:0001; report bytes in 513, out 513, feature 0", text);
        var lines = text.Split(Environment.NewLine);
        Assert.Equal(2, lines.Count(l => l == "  - driver tries, in order: MI_02" || l == "  - driver tries, in order: MI_00"));
        Assert.Equal(2, lines.Count(l => l.StartsWith("  - driver would pick: MI_0", StringComparison.Ordinal)));
        AssertPrivate(text);
    }

    [Fact]
    public void Nvidia_card_shows_nvapi_ids_and_the_gpu_the_i2c_host_would_select()
    {
        var nv = new FakeNvApi(new([Rtx5080], null));
        var text = HardwareProbe.Run([(TestDevices.Entry("gainward-rtx5080-phoenix"), Gpu)], new FakeInspector(), nv);

        Assert.Contains("PCI 10DE:2C02, subsystem 10B0:F323", text);
        Assert.Contains("  - NVAPI: 1 physical GPU(s)", text);
        Assert.Contains("  - GPU 0: deviceId 0x2C0210DE (10DE:2C02), subSystemId 0xF32310B0 (10B0:F323), revision 0xA1", text);
        Assert.Contains("  - I2C host would pick: GPU 0", text);
        Assert.Equal(1, nv.Calls);
        AssertPrivate(text);
    }

    [Fact]
    public void Two_identical_cards_or_no_match_are_reported_as_no_pick()
    {
        var entry = TestDevices.Entry("gainward-rtx5080-phoenix");
        var two = HardwareProbe.Run([(entry, Gpu)], new FakeInspector(), new FakeNvApi(new([Rtx5080, Rtx5080], null)));
        Assert.Contains("I2C host would pick: nothing (2 identical cards; it refuses to guess)", two);

        var other = HardwareProbe.Run([(entry, Gpu)], new FakeInspector(), new FakeNvApi(new([Rtx5080 with { SubSystemId = 0x12345678 }, null], null)));
        Assert.Contains("  - GPU 1: ids unreadable", other);
        Assert.Contains("I2C host would pick: nothing (no GPU's ids match the scan)", other);
    }

    [Fact]
    public void Failures_are_reported_not_thrown()
    {
        var text = HardwareProbe.Run(
            [(TestDevices.Entry("razer-blackwidow-v4"), Usb(0x1532, 0x0287)), (TestDevices.Entry("gainward-rtx5080-phoenix"), Gpu)],
            new FakeInspector { Throw = true }, new FakeNvApi(new([], "no NVIDIA driver (nvapi64.dll not found)")));

        Assert.Contains("  - HID enumeration failed (IOException)", text);
        Assert.Contains("  - NVAPI: no NVIDIA driver (nvapi64.dll not found)", text);
    }

    [Fact]
    public void Nothing_recognised()
    {
        var text = HardwareProbe.Run([], new FakeInspector(), new FakeNvApi(new([], null)));
        Assert.Contains("- no recognised devices", text);
    }

    [Fact]
    public void Label_keeps_only_interface_and_collections()
    {
        var e = new HidEndpoint(1, 2, 0, 0, 0, $@"\\?\hid#vid_0001&pid_0002&mi_00&col03&col02{Instance}");
        Assert.Equal("MI_00 COL03 COL02", HardwareProbe.Label(e));
        Assert.Equal("single interface", HardwareProbe.Label(e with { Interface = -1, Path = @"\\?\hid#vid_0001&pid_0002#6&col99&0#{x}" }));
    }

    [Fact]
    public void Nvapi_ids_pack_device_over_vendor()
    {
        // As read from our RTX 5080 (docs/research/probe-our-rig.md).
        Assert.Equal(0, NvApiI2cHost.Select([Rtx5080], 0x10DE, 0x2C02, 0x10B0, 0xF323));
        Assert.Equal(-1, NvApiI2cHost.Select([Rtx5080], 0x10DE, 0x2C02, 0xF323, 0x10B0)); // halves swapped
        Assert.Equal(1, NvApiI2cHost.Select([null, Rtx5080], 0x10DE, 0x2C02, 0x10B0, 0xF323));
    }

    static void AssertPrivate(string text)
    {
        Assert.DoesNotContain(Secret, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\?\", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hid#", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("{4d1e55b2", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.UserName, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, text, StringComparison.OrdinalIgnoreCase);
    }
}
