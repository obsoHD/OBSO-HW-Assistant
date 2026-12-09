using Obso.HwAssistant.Drivers.Razer;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Tests;

public class RazerTests
{
    const ushort Vid = 0x1532;
    const ushort KeyboardPid = 0x0287;
    const ushort MousePid = 0x0099;

    static DetectedDevice Detected(ushort pid) => new(new HardwareId(Bus.Usb, Vid, pid), "Razer", "fake");

    static (ILightingDevice? Device, FakeHid Hid) OpenKeyboard(Action<FakeHid>? setup = null)
    {
        var host = new FakeHidHost();
        var hid = host.Add(Vid, KeyboardPid, 3, 0x0001, 0x0006);
        setup?.Invoke(hid);
        var dev = new RazerDriver(host, _ => { }).Open(TestDevices.Entry("razer-blackwidow-v4"), Detected(KeyboardPid));
        return (dev, hid);
    }

    static (ILightingDevice? Device, FakeHid Hid) OpenMouse(Action<FakeHid>? setup = null)
    {
        var host = new FakeHidHost();
        var hid = host.Add(Vid, MousePid, 3, 0x0001, 0x0002);
        setup?.Invoke(hid);
        var dev = new RazerDriver(host, _ => { }).Open(TestDevices.Entry("razer-basilisk-v3"), Detected(MousePid));
        return (dev, hid);
    }

    static bool Is(byte[] r, byte cls, byte id) => r[7] == cls && r[8] == id;

    [Fact]
    public void Checksum_is_xor_of_bytes_3_to_88()
    {
        var r = new byte[RazerProtocol.ReportLength];
        RazerProtocol.SerialQuery(r, 0x1F);
        Assert.Equal(0x1F, r[2]);
        Assert.Equal(0x16, r[6]);
        Assert.Equal(0x00, r[7]);
        Assert.Equal(0x82, r[8]);
        Assert.Equal(0x16 ^ 0x82, r[89]);

        RazerProtocol.Effect(r, 0x1F, RazerProtocol.EffectCustomFrame);
        // size 06, class 0F, id 02, args 00 00 08 00 01
        Assert.Equal(0x06 ^ 0x0F ^ 0x02 ^ 0x08 ^ 0x01, r[89]);
        Assert.Equal(RazerProtocol.Checksum(r), r[89]);
    }

    [Fact]
    public void Finds_the_transaction_id_that_answers_the_serial_query()
    {
        var (dev, hid) = OpenMouse(h => h.OnGetFeature = last =>
        {
            var a = (byte[])last.Clone();
            a[1] = last[2] == 0x3F || !Is(last, 0x00, 0x82) ? (byte)0x02 : (byte)0x00;
            return a;
        });

        Assert.NotNull(dev);
        var queries = hid.FeaturesSet.Where(r => Is(r, 0x00, 0x82)).Select(r => r[2]).ToArray();
        Assert.Equal([0x1F, 0x2F, 0x3F], queries);
        // Everything after identification uses the id that answered.
        Assert.All(hid.FeaturesSet.Where(r => !Is(r, 0x00, 0x82)), r => Assert.Equal(0x3F, r[2]));
    }

    [Fact]
    public void Ignores_a_reply_with_another_transaction_id()
    {
        // A device that always answers "ok" but for transaction 0x5F only.
        var (dev, hid) = OpenMouse(h => h.OnGetFeature = last =>
        {
            var a = (byte[])last.Clone();
            a[1] = 0x02;
            if (Is(last, 0x00, 0x82)) a[2] = 0x5F;
            return a;
        });
        Assert.NotNull(dev);
        Assert.Equal(0x5F, hid.FeaturesSet.First(r => !Is(r, 0x00, 0x82))[2]);
    }

    [Fact]
    public void Refuses_to_open_without_an_identification_reply()
    {
        var (dev, hid) = OpenKeyboard(h => h.OnGetFeature = _ => new byte[91]);

        Assert.Null(dev);
        Assert.True(hid.Disposed);
        // Only serial queries went out: no lighting or mode command before identification.
        Assert.All(hid.FeaturesSet, r => Assert.True(Is(r, 0x00, 0x82)));
        Assert.Equal(9, hid.FeaturesSet.Count);
    }

    [Fact]
    public void Refuses_a_device_on_another_interface()
    {
        var host = new FakeHidHost();
        var hid = host.Add(Vid, KeyboardPid, 0, 0x0001, 0x0006);
        var dev = new RazerDriver(host, _ => { }).Open(TestDevices.Entry("razer-blackwidow-v4"), Detected(KeyboardPid));
        Assert.Null(dev);
        Assert.Empty(hid.FeaturesSet);
    }

    [Fact]
    public void Prefers_the_generic_desktop_or_consumer_collection()
    {
        var host = new FakeHidHost();
        var vendor = host.Add(Vid, MousePid, 3, 0xFF00, 0x0001);
        var desktop = host.Add(Vid, MousePid, 3, 0x0001, 0x0002);
        var dev = new RazerDriver(host, _ => { }).Open(TestDevices.Entry("razer-basilisk-v3"), Detected(MousePid));
        Assert.NotNull(dev);
        Assert.Empty(vendor.FeaturesSet);
        Assert.NotEmpty(desktop.FeaturesSet);
    }

    [Fact]
    public void Mouse_switches_to_software_mode_and_custom_frame()
    {
        var (dev, hid) = OpenMouse();
        Assert.NotNull(dev);

        var sent = hid.FeaturesSet.Where(r => !Is(r, 0x00, 0x82)).ToList();
        Assert.Equal(2, sent.Count);

        var mode = sent[0];
        Assert.Equal(91, mode.Length);
        Assert.Equal(0x1F, mode[2]);
        Assert.Equal([0x02, 0x00, 0x04, 0x03, 0x00], mode[6..11]);
        Assert.Equal(RazerProtocol.Checksum(mode), mode[89]);

        var custom = sent[1];
        Assert.Equal(0x1F, custom[2]);
        Assert.Equal([0x06, 0x0F, 0x02, 0x00, 0x00, 0x08, 0x00, 0x01], custom[6..14]);
        Assert.Equal(RazerProtocol.Checksum(custom), custom[89]);
    }

    [Fact]
    public void Keyboard_is_one_zone_of_7_rows_of_23()
    {
        var (dev, _) = OpenKeyboard();
        Assert.NotNull(dev);
        var zone = Assert.Single(dev.Zones);
        Assert.Equal("Keys and underglow", zone.Name);
        Assert.Equal(161, zone.LedCount);
        Assert.Equal(DeviceKind.Keyboard, dev.Kind);
        Assert.Equal("Razer BlackWidow V4", dev.Name);
    }

    [Fact]
    public void Keyboard_uses_a_rolling_transaction_id_for_lighting()
    {
        var (dev, hid) = OpenKeyboard();
        Assert.NotNull(dev);
        int before = hid.FeaturesSet.Count;
        Assert.Equal(0x80, hid.FeaturesSet[before - 1][2]); // custom-frame effect
        Assert.Equal(0x0F, hid.FeaturesSet[before - 1][7]);

        dev.SetZone(0, new Rgb[161]);
        dev.Flush();
        var rows = hid.FeaturesSet.Skip(before).ToList();
        Assert.Equal(7, rows.Count);
        Assert.Equal([0x81, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87], rows.Select(r => r[2]).ToArray());
    }

    [Fact]
    public void Keyboard_row_packet_is_row_major()
    {
        var (dev, hid) = OpenKeyboard();
        Assert.NotNull(dev);
        var leds = new Rgb[161];
        leds[23] = new Rgb(1, 2, 3);  // row 1, column 0
        leds[45] = new Rgb(4, 5, 6);  // row 1, column 22
        dev.SetZone(0, leds);
        int before = hid.FeaturesSet.Count;
        dev.Flush();

        var row1 = hid.FeaturesSet.Skip(before).Single(r => r[11] == 1);
        Assert.Equal(23 * 3 + 5, row1[6]);
        Assert.Equal([0x0F, 0x03, 0x00, 0x00, 0x01, 0x00, 22], row1[7..14]);
        Assert.Equal([1, 2, 3], row1[14..17]);
        Assert.Equal([4, 5, 6], row1[(14 + 22 * 3)..(14 + 23 * 3)]);
        Assert.Equal(RazerProtocol.Checksum(row1), row1[89]);
    }

    [Fact]
    public void Mouse_frame_is_one_packet_of_11_leds()
    {
        var (dev, hid) = OpenMouse();
        Assert.NotNull(dev);
        var zone = Assert.Single(dev.Zones);
        Assert.Equal(11, zone.LedCount);

        var leds = Enumerable.Range(0, 11).Select(i => new Rgb((byte)i, (byte)(i + 100), (byte)(i + 200))).ToArray();
        dev.SetZone(0, leds);
        int before = hid.FeaturesSet.Count;
        dev.Flush();

        var p = Assert.Single(hid.FeaturesSet.Skip(before));
        Assert.Equal(0x1F, p[2]);
        Assert.Equal([38, 0x0F, 0x03, 0x00, 0x00, 0x00, 0x00, 10], p[6..14]);
        for (int i = 0; i < 11; i++) Assert.Equal([(byte)i, (byte)(i + 100), (byte)(i + 200)], p[(14 + i * 3)..(17 + i * 3)]);
        Assert.Equal(RazerProtocol.Checksum(p), p[89]);
    }

    [Fact]
    public void Unchanged_rows_are_not_sent_again()
    {
        var (dev, hid) = OpenKeyboard();
        Assert.NotNull(dev);
        var leds = new Rgb[161];
        dev.SetZone(0, leds);
        dev.Flush();
        int before = hid.FeaturesSet.Count;
        dev.Flush();
        Assert.Equal(before, hid.FeaturesSet.Count);

        leds[150] = new Rgb(9, 9, 9); // row 6
        dev.SetZone(0, leds);
        dev.Flush();
        var p = Assert.Single(hid.FeaturesSet.Skip(before));
        Assert.Equal(6, p[11]);
    }

    [Fact]
    public void Dispose_hands_lighting_back_to_the_device()
    {
        var (dev, hid) = OpenMouse();
        Assert.NotNull(dev);
        int before = hid.FeaturesSet.Count;
        dev.Dispose();

        var sent = hid.FeaturesSet.Skip(before).ToList();
        Assert.Equal(2, sent.Count);
        Assert.Equal([0x06, 0x0F, 0x02, 0x00, 0x00, RazerProtocol.EffectSpectrum, 0x00, 0x00], sent[0][6..14]);
        Assert.Equal([0x02, 0x00, 0x04, 0x00, 0x00], sent[1][6..11]);
        Assert.True(hid.Disposed);

        dev.Dispose(); // twice is harmless
        Assert.Equal(before + 2, hid.FeaturesSet.Count);
    }

    [Fact]
    public void Dispose_never_throws_when_the_device_is_gone()
    {
        var hid = new ThrowingHid();
        var dev = RazerTestHost.OpenWith(hid, "razer-blackwidow-v4", KeyboardPid);
        Assert.NotNull(dev);
        hid.Fail = true;
        dev.Dispose();
        Assert.True(hid.Disposed);
    }

    [Fact]
    public void Transport_errors_surface_as_IOException()
    {
        var hid = new ThrowingHid();
        var dev = RazerTestHost.OpenWith(hid, "razer-basilisk-v3", MousePid);
        Assert.NotNull(dev);
        hid.Fail = true;
        dev.SetZone(0, new Rgb[11]);
        Assert.Throws<IOException>(dev.Flush);
    }

    [Fact]
    public void Repeated_failure_status_surfaces_as_IOException()
    {
        bool reject = false;
        var (dev, _) = OpenMouse(h => h.OnGetFeature = last =>
        {
            var a = (byte[])last.Clone();
            a[1] = reject ? RazerProtocol.StatusFailed : RazerProtocol.StatusOk;
            return a;
        });
        Assert.NotNull(dev);
        reject = true;
        var leds = new Rgb[11];
        Assert.Throws<IOException>(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                leds[0] = new Rgb((byte)i, 0, 0);
                dev.SetZone(0, leds);
                dev.Flush();
            }
        });
    }

    [Fact]
    public void Flush_allocates_nothing()
    {
        var hid = new QuietHid();
        var dev = RazerTestHost.OpenWith(hid, "razer-blackwidow-v4", KeyboardPid);
        Assert.NotNull(dev);
        var leds = new Rgb[161];
        dev.SetZone(0, leds);
        dev.Flush();

        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            leds[i] = new Rgb((byte)i, (byte)(255 - i), 7);
            dev.SetZone(0, leds);
            dev.Flush();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        Assert.Equal(0, allocated);
        Assert.True(hid.Sets > 100);
    }

    /// <summary>Opens a device on a hand-written IHidDevice.</summary>
    static class RazerTestHost
    {
        public static ILightingDevice? OpenWith(IHidDevice hid, string entryId, ushort pid) =>
            new RazerDriver(new OneHost(hid), _ => { }).Open(TestDevices.Entry(entryId), Detected(pid));
    }

    sealed class OneHost(IHidDevice hid) : IHidHost
    {
        public IReadOnlyList<HidEndpoint> Find(ushort vendorId, ushort productId) =>
            [new HidEndpoint(vendorId, productId, 3, 0x0001, 0x0006, "one")];
        public IHidDevice Open(HidEndpoint endpoint) => hid;
    }

    [Fact]
    public void A_keyboard_can_send_one_row_past_its_matrix_and_reports_the_reply()
    {
        var (dev, hid) = OpenKeyboard();
        var probe = Assert.IsAssignableFrom<IMatrixRowProbe>(dev);
        Assert.Equal((7, 23), (probe.Rows, probe.Columns));
        int before = hid.FeaturesSet.Count;

        var leds = new Rgb[23];
        leds[4] = new Rgb(255, 255, 255);
        Assert.Equal(RowProbeResult.Accepted, probe.SendRow(7, leds));

        // One frame-row packet (class 0x0F id 0x03, the same one Flush sends), nothing else
        var sent = hid.FeaturesSet.Skip(before).ToList();
        var row = Assert.Single(sent);
        Assert.True(Is(row, 0x0F, 0x03));
        Assert.Equal(7, row[9 + 2]);              // row index
        Assert.Equal(22, row[9 + 4]);             // last column
        Assert.Equal(255, row[9 + 5 + 4 * 3]);    // column 4 lit
        Assert.Equal(RazerProtocol.Checksum(row), row[RazerProtocol.ChecksumOffset]);
        // Nothing is ever saved: every effect command uses storage 0x00
        Assert.All(hid.FeaturesSet.Where(r => Is(r, 0x0F, 0x02)), r => Assert.Equal(0x00, r[9]));
    }

    [Theory]
    [InlineData(RazerProtocol.StatusFailed, RowProbeResult.Rejected)]
    [InlineData(RazerProtocol.StatusNotSupported, RowProbeResult.Rejected)]
    [InlineData(RazerProtocol.StatusTimeout, RowProbeResult.Rejected)]
    [InlineData(RazerProtocol.StatusBusy, RowProbeResult.NoAnswer)]
    public void A_row_the_device_refuses_is_reported(byte status, RowProbeResult expected)
    {
        bool probing = false;
        var (dev, _) = OpenKeyboard(h => h.OnGetFeature = last =>
        {
            var a = (byte[])last.Clone();
            a[1] = probing ? status : RazerProtocol.StatusOk;
            return a;
        });
        probing = true;
        Assert.Equal(expected, ((IMatrixRowProbe)dev!).SendRow(7, new Rgb[23]));
    }

    [Fact]
    public void Rows_further_out_are_refused_without_sending()
    {
        var (dev, hid) = OpenKeyboard();
        var probe = (IMatrixRowProbe)dev!;
        int before = hid.FeaturesSet.Count;
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.SendRow(8, new Rgb[23]));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.SendRow(-1, new Rgb[23]));
        Assert.Equal(before, hid.FeaturesSet.Count);
    }

    [Fact]
    public void Sending_a_normal_row_makes_the_next_flush_send_every_row()
    {
        var (dev, hid) = OpenKeyboard();
        dev!.SetZone(0, new Rgb[161]);
        dev.Flush();
        dev.Flush(); // nothing changed: no rows
        int before = hid.FeaturesSet.Count;
        dev.Flush();
        Assert.Equal(before, hid.FeaturesSet.Count);
        ((IMatrixRowProbe)dev).SendRow(3, new Rgb[23]);
        before = hid.FeaturesSet.Count;
        dev.Flush();
        Assert.Equal(7, hid.FeaturesSet.Skip(before).Count(r => Is(r, 0x0F, 0x03)));
    }

    /// <summary>Answers every feature request with "ok" and records nothing, so it allocates nothing.</summary>
    class QuietHid : IHidDevice
    {
        readonly byte[] _last = new byte[RazerProtocol.ReportLength];
        public int Sets { get; private set; }
        public bool Disposed { get; private set; }
        public int OutputReportLength => 0;
        public int InputReportLength => 0;
        public int FeatureReportLength => RazerProtocol.ReportLength;
        public void Write(ReadOnlySpan<byte> report) { }
        public int Read(Span<byte> report, int timeoutMs) => 0;
        public virtual void SetFeature(ReadOnlySpan<byte> report)
        {
            report[..RazerProtocol.ReportLength].CopyTo(_last);
            Sets++;
        }
        public virtual void GetFeature(Span<byte> report)
        {
            _last.CopyTo(report);
            report[1] = RazerProtocol.StatusOk;
        }
        public void Dispose() => Disposed = true;
    }

    /// <summary>Works until <see cref="Fail"/> is set, then throws like an unplugged device.</summary>
    sealed class ThrowingHid : QuietHid
    {
        public bool Fail { get; set; }
        public override void SetFeature(ReadOnlySpan<byte> report)
        {
            if (Fail) throw new InvalidOperationException("unplugged");
            base.SetFeature(report);
        }
        public override void GetFeature(Span<byte> report)
        {
            if (Fail) throw new InvalidOperationException("unplugged");
            base.GetFeature(report);
        }
    }
}
