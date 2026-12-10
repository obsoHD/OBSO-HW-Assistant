using System.Buffers.Binary;
using Obso.HwAssistant.Drivers.Corsair;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using static Obso.HwAssistant.Drivers.Corsair.BragiProtocol;

namespace Obso.HwAssistant.Drivers.Tests;

/// <summary>
/// A simulated LINK hub: answers every request with "OK", one input report per request like the real
/// thing, serves endpoint reads from canned payloads, and can record what was sent. It can also hold
/// back the answer to one request and send it late, after the next request. Answers are prebuilt and
/// pending answers live in a fixed ring, so with recording off it doesn't allocate (for the
/// zero-allocation test).
/// </summary>
sealed class HubSim : IHidDevice
{
    readonly Dictionary<byte, byte[]> _replies = [];
    // Pending answers: (command, endpoint open at the time), oldest first.
    readonly (byte Command, byte Endpoint)[] _queue = new (byte, byte)[16];
    int _head, _count;
    byte _openEndpoint;
    byte _delayCommand;
    int _delayOccurrence, _seen;
    (byte Command, byte Endpoint)? _held;

    public HubSim(int reportLength = 513) => OutputReportLength = InputReportLength = reportLength;

    public int OutputReportLength { get; }
    public int InputReportLength { get; }
    public int FeatureReportLength => 0;
    public bool Record { get; set; } = true;
    public bool Silent { get; set; }
    public bool ThrowOnWrite { get; set; }
    /// <summary>Throws on writes of this command only (0 = none).</summary>
    public byte ThrowOnWriteOf { get; set; }
    public bool Disposed { get; private set; }
    public List<byte[]> Writes { get; } = [];
    /// <summary>
    /// Fan speed payload, served for reads of the RPM endpoint instead of <see cref="Serve"/>. Safe to
    /// swap from the test thread while the driver's guard timer reads it.
    /// </summary>
    public volatile byte[]? Rpm;
    /// <summary>The next this many fan speed reads answer with an error status.</summary>
    public int FailRpmReads;
    /// <summary>Every fan speed read answers with an error status.</summary>
    public volatile bool RpmUnreadable;
    /// <summary>Answers handed out to reads that didn't wait (timeout 0): stale reports drained by the driver.</summary>
    public int Drained { get; private set; }
    /// <summary>Answers handed out whose command echo wasn't the last command written.</summary>
    public int LateAnswers { get; private set; }

    /// <summary>Serves <paramref name="payload"/> for reads of <paramref name="endpoint"/>.</summary>
    public void Serve(byte endpoint, byte[] payload)
    {
        var r = new byte[InputReportLength];
        r[ReplyCommandOffset] = CmdReadEndpoint;
        payload.CopyTo(r, ReplyPayloadOffset);
        _replies[endpoint] = r;
    }

    /// <summary>
    /// Holds back the answer to the <paramref name="occurrence"/>-th (1-based) <paramref name="command"/>
    /// so its read times out, and sends it just before the answer to the next request.
    /// </summary>
    public void AnswerLate(byte command, int occurrence)
    {
        _delayCommand = command;
        _delayOccurrence = occurrence;
        _seen = 0;
    }

    byte _lastCommand;

    /// <summary>Delivers a held-back answer now, without waiting for the next request.</summary>
    public void ReleaseHeld()
    {
        if (_held is { } late) { Enqueue(late); _held = null; }
    }

    public void Write(ReadOnlySpan<byte> report)
    {
        if (ThrowOnWrite || (ThrowOnWriteOf != 0 && report[CommandOffset] == ThrowOnWriteOf)) throw new IOException("unplugged");
        if (Record) Writes.Add(report.ToArray());
        byte cmd = report[CommandOffset];
        _lastCommand = cmd;
        if (cmd == CmdOpenEndpoint) _openEndpoint = report[ArgsOffset + 1];
        if (_held is { } late) { Enqueue(late); _held = null; }
        if (_delayOccurrence > 0 && cmd == _delayCommand && ++_seen == _delayOccurrence) _held = (cmd, _openEndpoint);
        else Enqueue((cmd, _openEndpoint));
    }

    void Enqueue((byte, byte) answer)
    {
        if (_count == _queue.Length) return; // a real device drops reports nobody reads
        _queue[(_head + _count++) % _queue.Length] = answer;
    }

    public int Read(Span<byte> report, int timeoutMs)
    {
        if (Silent || _count == 0) return 0;
        var (cmd, endpoint) = _queue[_head];
        _head = (_head + 1) % _queue.Length;
        _count--;
        if (timeoutMs == 0) Drained++;
        if (cmd != _lastCommand) LateAnswers++;
        report.Clear();
        bool fail = false;
        if (cmd == CmdReadEndpoint && endpoint == EndpointFanRpm && (RpmUnreadable || (Volatile.Read(ref FailRpmReads) > 0 && Interlocked.Decrement(ref FailRpmReads) >= 0)))
            fail = true;
        else if (cmd == CmdReadEndpoint && endpoint == EndpointFanRpm && Rpm is { } rpm)
            rpm.CopyTo(report[ReplyPayloadOffset..]);
        else if (cmd == CmdReadEndpoint && _replies.TryGetValue(endpoint, out var r))
            r.AsSpan(0, Math.Min(r.Length, report.Length)).CopyTo(report);
        report[ReplyCommandOffset] = cmd;
        report[ReplyStatusOffset] = fail ? (byte)0x05 : StatusOk;
        return report.Length;
    }

    public void SetFeature(ReadOnlySpan<byte> report) { }
    public void GetFeature(Span<byte> report) { }
    public void Dispose() => Disposed = true;

    public IEnumerable<byte[]> Commands(byte cmd) => Writes.Where(w => w[CommandOffset] == cmd);
}

sealed class SimHost(IHidDevice device, ushort usagePage = UsagePage, int iface = 0) : IHidHost
{
    readonly HidEndpoint _ep = new(VendorId, LinkHubProductId, iface, usagePage, Usage, "sim");
    public IReadOnlyList<HidEndpoint> Find(ushort vendorId, ushort productId) =>
        vendorId == VendorId && productId == LinkHubProductId ? [_ep] : [];
    public IHidDevice Open(HidEndpoint endpoint) => device;
}

public class CorsairTests
{
    static readonly string[] FiveFans = ["QX fan 1", "QX fan 2", "QX fan 3", "QX fan 4", "LX fan 1"];
    static readonly DetectedDevice Detected = new(new HardwareId(Bus.Usb, VendorId, LinkHubProductId), "iCUE LINK", "sim");

    /// <summary>Child list payload: count, reserved, then per port an 8-byte record plus the device id.</summary>
    static byte[] Children(params (byte Type, byte Model)?[] ports)
    {
        var b = new List<byte> { (byte)ports.Length, 0 };
        foreach (var p in ports)
        {
            if (p is not { } c) { b.AddRange(new byte[8]); continue; }
            var id = "0100ABCDEF"u8.ToArray();
            b.AddRange([0, 0, c.Type, c.Model, 0, 0, 0, (byte)id.Length]);
            b.AddRange(id);
        }
        return b.ToArray();
    }

    static byte[] Sections(params ushort[] leds)
    {
        var b = new byte[1 + leds.Length * 2];
        b[0] = (byte)leds.Length;
        for (int i = 0; i < leds.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1 + i * 2), leds[i]);
        return b;
    }

    /// <summary>Our PC's layout plus fans: empty port 0, two QX fans, the LS adapter (22 LEDs in 2 sections), an LX fan.</summary>
    static HubSim TypicalHub()
    {
        var sim = new HubSim();
        sim.Serve(EndpointChildren, Children(null, (TypeQxFan, 0), (TypeQxFan, 0), (TypeLsAdapter, 0), (TypeLxFan, 0)));
        sim.Serve(EndpointAdapterLeds, Sections(12, 10));
        return sim;
    }

    bool _childList;

    /// <summary>
    /// For fakes that serve the child list across two reads: tracks whether the endpoint open on the
    /// auxiliary handle is the child list, and returns true when it has just been opened.
    /// </summary>
    bool ChildListOpened(byte[] last)
    {
        if (last[CommandOffset] != CmdOpenEndpoint || last[ArgsOffset] != HandleAuxiliary) return false;
        _childList = last[ArgsOffset + 1] == EndpointChildren;
        return _childList;
    }

    /// <summary>Endpoints opened on the auxiliary handle, in order.</summary>
    static byte[] OpenedEndpoints(IEnumerable<byte[]> writes) =>
        writes.Where(w => w[CommandOffset] == CmdOpenEndpoint && w[ArgsOffset] == HandleAuxiliary).Select(w => w[ArgsOffset + 1]).ToArray();

    /// <summary>Fan speed payload: per channel a status byte (0 = valid) and the speed, little-endian; null = no reading.</summary>
    static byte[] Rpm(params int?[] channels)
    {
        var b = new byte[1 + channels.Length * 3];
        b[0] = (byte)channels.Length;
        for (int i = 0; i < channels.Length; i++)
        {
            if (channels[i] is { } v) BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(2 + i * 3), (short)v);
            else b[1 + i * 3] = 1;
        }
        return b;
    }

    /// <summary>Opens with the guard checking on every frame and no background timer (single-threaded test).</summary>
    static LinkHubDevice? OpenGuarded(HubSim sim, bool allowUntested = false) =>
        (LinkHubDevice?)new LinkHubDriver(new SimHost(sim), () => allowUntested) { CoolingCheckInterval = TimeSpan.Zero, CoolingTimer = false }
            .Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);

    static LinkHubDevice Open(HubSim sim)
    {
        var dev = new LinkHubDriver(new SimHost(sim)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        Assert.NotNull(dev);
        return Assert.IsType<LinkHubDevice>(dev);
    }

    [Fact]
    public void Entry_uses_this_driver_and_is_preview_after_the_lighting_test()
    {
        // Lighting was tested on one QX fan (#23); fan speeds in software mode are covered by the cooling guard.
        var entry = TestDevices.Entry("corsair-icue-link-hub");
        Assert.Equal(new LinkHubDriver(new FakeHidHost()).Protocol, entry.Protocol);
        Assert.Equal(SupportLevel.Preview, entry.Support);
        Assert.Contains(BuiltInDrivers.Create(new FakeHidHost(), null), d => d is LinkHubDriver);
    }

    [Fact]
    public void Child_list_becomes_one_zone_per_lit_child_in_hub_order()
    {
        using var hub = Open(TypicalHub());

        Assert.Equal(DeviceKind.FanHub, hub.Kind);
        Assert.Equal(
            new LightingZone[] { new LightingZone("QX fan 1", 34), new LightingZone("QX fan 2", 34), new LightingZone("LS adapter", 22), new LightingZone("LX fan 1", 18) },
            hub.Zones);
        Assert.Equal(new FanChannel[] { new("QX fan 1", 1), new("QX fan 2", 2), new("LX fan 1", 4) }, hub.Fans);
    }

    [Fact]
    public void Child_list_parser_skips_empty_ports_and_reports_truncation()
    {
        var list = new List<BragiChild>();
        var payload = Children(null, (TypeRxFan, 2), null);
        Assert.True(TryParseChildren(payload, list));
        Assert.Equal(new BragiChild[] { new(1, TypeRxFan, 2) }, list);
        Assert.False(TryParseChildren(payload.AsSpan(0, payload.Length - 9), list));
    }

    /// <summary>
    /// Golden test with literal indices, not our constants: a 513-byte reply shaped the way SignalRGB
    /// reads it (report id 0 at index 0, status at 4, data type at 5–6, payload from 7). Index 3
    /// carries the command echo we check (our guess; no source checks one).
    /// </summary>
    [Fact]
    public void Parses_a_signalrgb_shaped_513_byte_reply()
    {
        var children = Children(null, (TypeQxFan, 0), (TypeLxFan, 0));
        var fake = new FakeHid(513, 513)
        {
            ReplyOncePerWrite = true,
            OnRead = last =>
            {
                var r = new byte[513];
                r[0] = 0x00;          // report id
                r[3] = last![3];      // command echo
                r[4] = 0x00;          // status: ok
                if (last[3] == 0x08 && last[4] == 0x02) // read endpoint on the auxiliary handle
                {
                    r[5] = 0x21;      // data type, low byte
                    r[6] = 0x00;      // data type, high byte
                    children.CopyTo(r, 7);
                }
                return r;
            },
        };
        using var dev = new LinkHubDriver(new SimHost(fake)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        Assert.NotNull(dev);
        Assert.Equal(["QX fan 1", "LX fan 1"], dev.Zones.Select(z => z.Name));

        // A non-zero status at index 4 is a refusal.
        var refused = new byte[513];
        refused[3] = 0x12;
        refused[4] = 0x05;
        Assert.False(IsOk(refused, 0x12));
        refused[4] = 0x00;
        Assert.True(IsOk(refused, 0x12));
    }

    /// <summary>
    /// Follow-up reads of a long endpoint: payload from index 4, as SignalRGB reads it (it drops the
    /// first 4 bytes of a second read). Unconfirmed until #23; pinned so a change is deliberate.
    /// </summary>
    [Fact]
    public void Follow_up_read_payload_starts_at_index_4()
    {
        Assert.Equal(4, ReplyContinuationPayloadOffset);
        var full = Children((TypeQxFan, 0), (TypeQxFan, 0), (TypeQxFan, 0), (TypeQxFan, 0), (TypeLxFan, 0));
        int reads = 0;
        var fake = new FakeHid(64, 64)
        {
            ReplyOncePerWrite = true,
            OnRead = last =>
            {
                var r = new byte[64];
                r[3] = last![3];
                if (ChildListOpened(last)) reads = 0; // read before and again after the mode switch
                if (last[3] == 0x08 && last[4] == 0x02 && _childList)
                {
                    if (reads++ == 0) full.AsSpan(0, 64 - 7).CopyTo(r.AsSpan(7));
                    else full.AsSpan(64 - 7).CopyTo(r.AsSpan(4)); // byte 4 is also where the status is checked
                }
                return r;
            },
        };
        using var dev = new LinkHubDriver(new SimHost(fake)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        Assert.NotNull(dev);
        Assert.Equal(FiveFans, dev.Zones.Select(z => z.Name));
    }

    [Fact]
    public void Child_list_spanning_two_reads_is_joined()
    {
        // 5 children = 92 bytes: more than one 64-byte report holds, so the hub needs a second read.
        var full = Children((TypeQxFan, 0), (TypeQxFan, 0), (TypeQxFan, 0), (TypeQxFan, 0), (TypeLxFan, 0));
        int firstPart = 64 - ReplyPayloadOffset;
        int reads = 0;
        var fake = new FakeHid(64, 64)
        {
            ReplyOncePerWrite = true,
            OnRead = last =>
            {
                var r = new byte[64];
                r[ReplyCommandOffset] = last![CommandOffset];
                if (ChildListOpened(last)) reads = 0; // read before and again after the mode switch
                if (last[CommandOffset] == CmdReadEndpoint && last[ArgsOffset] == HandleAuxiliary && _childList)
                {
                    if (reads++ == 0) full.AsSpan(0, firstPart).CopyTo(r.AsSpan(ReplyPayloadOffset));
                    else full.AsSpan(firstPart).CopyTo(r.AsSpan(ReplyContinuationPayloadOffset));
                }
                return r;
            },
        };
        using var dev = new LinkHubDriver(new SimHost(fake)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        Assert.NotNull(dev);
        Assert.Equal(FiveFans, dev.Zones.Select(z => z.Name));
    }

    [Fact]
    public void Follow_up_read_is_not_checked_for_a_status_byte()
    {
        // The follow-up payload starts at index 4, where a first reply has its status. A non-zero
        // first payload byte there must not be taken as an error.
        var full = Children((TypeQxFan, 0), (TypeQxFan, 0), (TypeQxFan, 0), (TypeQxFan, 0), (TypeLxFan, 0));
        int firstPart = 64 - ReplyPayloadOffset;
        full[firstPart] = 0xAB; // second byte of the fourth record: not a field we read
        int reads = 0;
        var fake = new FakeHid(64, 64)
        {
            ReplyOncePerWrite = true,
            OnRead = last =>
            {
                var r = new byte[64];
                r[ReplyCommandOffset] = last![CommandOffset];
                if (ChildListOpened(last)) reads = 0; // read before and again after the mode switch
                if (last[CommandOffset] == CmdReadEndpoint && last[ArgsOffset] == HandleAuxiliary && _childList)
                {
                    if (reads++ == 0) full.AsSpan(0, firstPart).CopyTo(r.AsSpan(ReplyPayloadOffset));
                    else full.AsSpan(firstPart).CopyTo(r.AsSpan(ReplyContinuationPayloadOffset));
                }
                return r;
            },
        };
        using var dev = new LinkHubDriver(new SimHost(fake)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        Assert.NotNull(dev);
        Assert.Equal(2, reads); // the last child list read took two reads
        Assert.Equal(FiveFans, dev.Zones.Select(z => z.Name));
    }

    [Fact]
    public void Follow_up_read_must_still_answer_the_read_command()
    {
        // No status check on a follow-up, but a reply that doesn't echo the read is still refused.
        var full = Children((TypeQxFan, 0), (TypeQxFan, 0), (TypeQxFan, 0), (TypeQxFan, 0), (TypeLxFan, 0));
        int firstPart = 64 - ReplyPayloadOffset;
        int reads = 0;
        var fake = new FakeHid(64, 64)
        {
            ReplyOncePerWrite = true,
            OnRead = last =>
            {
                var r = new byte[64];
                r[ReplyCommandOffset] = last![CommandOffset];
                if (ChildListOpened(last)) reads = 0; // read before and again after the mode switch
                if (last[CommandOffset] == CmdReadEndpoint && last[ArgsOffset] == HandleAuxiliary && _childList)
                {
                    if (reads++ == 0) full.AsSpan(0, firstPart).CopyTo(r.AsSpan(ReplyPayloadOffset));
                    else r[ReplyCommandOffset] = CmdPing;
                }
                return r;
            },
        };
        var dev = new LinkHubDriver(new SimHost(fake)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        Assert.Null(dev);
        Assert.True(fake.Disposed);
    }

    [Fact]
    public void Refuses_to_open_a_device_that_does_not_answer_and_never_changes_its_mode()
    {
        var fake = new FakeHid(513, 513); // no OnRead: every read times out
        var dev = new LinkHubDriver(new SimHost(fake)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);

        Assert.Null(dev);
        Assert.True(fake.Disposed);
        Assert.All(fake.Writes, w => Assert.True(w[CommandOffset] is CmdPing or CmdGetProperty));
    }

    [Fact]
    public void Refuses_a_device_that_answers_with_an_error()
    {
        var fake = new FakeHid(513, 513) { ReplyOncePerWrite = true, OnRead = last => { var r = new byte[513]; r[ReplyCommandOffset] = last![CommandOffset]; r[ReplyStatusOffset] = 0x05; return r; } };
        Assert.Null(new LinkHubDriver(new SimHost(fake)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected));
        Assert.DoesNotContain(fake.Writes, w => w[CommandOffset] == CmdSetProperty);
    }

    [Fact]
    public void Ignores_other_hid_collections()
    {
        var sim = TypicalHub();
        Assert.Null(new LinkHubDriver(new SimHost(sim, usagePage: 0xFF00)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected));
        Assert.Null(new LinkHubDriver(new SimHost(sim, iface: 1)).Open(TestDevices.Entry("corsair-icue-link-hub"), Detected));
        Assert.Empty(sim.Writes);
    }

    [Fact]
    public void Mode_packets_carry_property_and_three_byte_value()
    {
        var b = new byte[16];
        SetProperty(b, 0x01, PropMode, ModeSoftware);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x01, 0x01, 0x03, 0x00, 0x02, 0x00, 0x00 }, b[..9]);
        SetProperty(b, 0x01, PropMode, ModeHardware);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x01, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00 }, b[..9]);
        SetProperty(b, 0x01, 0x10, 0x030201);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, b[6..9]);
    }

    [Fact]
    public void Startup_pings_closes_stale_handles_then_enters_software_mode()
    {
        var sim = TypicalHub();
        using var hub = Open(sim);

        Assert.Equal(CmdPing, sim.Writes[0][CommandOffset]);
        Assert.Equal(new[] { HandleLighting, HandleBackground, HandleAuxiliary },
            sim.Writes.Skip(1).Take(3).Select(w => { Assert.Equal(CmdCloseHandle, w[CommandOffset]); return w[ArgsOffset + 1]; }));
        // Cooling guard: child list and fan speeds are read while the hub is still in hardware mode.
        int modeAt = sim.Writes.FindIndex(w => w[CommandOffset] == CmdSetProperty);
        Assert.Equal(new[] { EndpointChildren, EndpointFanRpm }, OpenedEndpoints(sim.Writes.Take(modeAt)));
        var mode = sim.Writes[modeAt];
        Assert.Equal(new byte[] { PropMode, 0, ModeSoftware }, mode[ArgsOffset..(ArgsOffset + 3)]);
        // Lighting endpoint is opened on handle 0 last.
        var open = sim.Writes[^1];
        Assert.Equal(new byte[] { CmdOpenEndpoint, HandleLighting, EndpointLighting }, open[CommandOffset..(CommandOffset + 3)]);
    }

    [Fact]
    public void Lighting_frame_is_split_into_first_and_continuation_packets()
    {
        var sim = new HubSim(65);
        sim.Serve(EndpointChildren, Children((TypeQxFan, 0), (TypeQxFan, 0), (TypeLxFan, 0)));
        using var hub = Open(sim);
        int leds = hub.Zones.Sum(z => z.LedCount);
        Assert.Equal(86, leds);

        var expected = new byte[leds * 3];
        int o = 0;
        for (int z = 0; z < hub.Zones.Count; z++)
        {
            var colours = Enumerable.Range(0, hub.Zones[z].LedCount).Select(i => new Rgb((byte)z, (byte)i, (byte)(i + 100))).ToArray();
            hub.SetZone(z, colours);
            foreach (var c in colours) { expected[o++] = c.R; expected[o++] = c.G; expected[o++] = c.B; }
        }
        sim.Writes.Clear();
        hub.Flush();

        Assert.Equal(PacketCount(expected.Length, 65), sim.Writes.Count);
        Assert.Equal(5, sim.Writes.Count); // 258 bytes: 54 in the first packet, 60 in each continuation

        var first = sim.Writes[0];
        Assert.Equal(65, first.Length);
        Assert.Equal((byte)(DefaultDeviceId | LightingDeviceFlag), first[DeviceIdOffset]);
        Assert.Equal(CmdWriteEndpoint, first[CommandOffset]);
        Assert.Equal(HandleLighting, first[WriteHandleOffset]);
        Assert.Equal((uint)(expected.Length + 2), BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(WriteLengthOffset)));
        Assert.Equal(new byte[] { 0x12, 0x00 }, first[WriteDataTypeOffset..WriteDataOffset]);

        var data = new List<byte>(first[WriteDataOffset..]);
        foreach (var w in sim.Writes.Skip(1))
        {
            Assert.Equal(DefaultDeviceId, w[DeviceIdOffset]); // continuations carry no lighting flag
            Assert.Equal(CmdStreamEndpoint, w[CommandOffset]);
            Assert.Equal(HandleLighting, w[ArgsOffset]);
            data.AddRange(w[StreamDataOffset..]);
        }
        Assert.Equal(expected, data.Take(expected.Length));
        Assert.All(data.Skip(expected.Length), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Flush_throws_IOException_when_the_hub_stops_answering()
    {
        var sim = TypicalHub();
        using var hub = Open(sim);
        sim.Silent = true;
        Assert.Throws<IOException>(hub.Flush);
        sim.Silent = false;
        sim.ThrowOnWrite = true;
        Assert.Throws<IOException>(hub.Flush);
    }

    [Fact]
    public void Flush_does_not_allocate()
    {
        var sim = TypicalHub();
        using var hub = Open(sim);
        sim.Record = false;
        var colours = new Rgb[34];
        hub.SetZone(0, colours);
        hub.Flush(); // warm up

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            colours[0] = new Rgb((byte)i, 0, 0);
            hub.SetZone(0, colours);
            hub.Flush();
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Dispose_closes_lighting_and_hands_back_hardware_mode()
    {
        var sim = TypicalHub();
        var hub = Open(sim);
        sim.Writes.Clear();
        hub.Dispose();

        Assert.Contains(sim.Writes, w => w[CommandOffset] == CmdCloseHandle && w[ArgsOffset + 1] == HandleLighting);
        var last = sim.Commands(CmdSetProperty).Last();
        Assert.Equal(new byte[] { PropMode, 0, ModeHardware }, last[ArgsOffset..(ArgsOffset + 3)]);
        Assert.True(sim.Disposed);
        hub.Dispose(); // twice is fine
        Assert.Throws<ObjectDisposedException>(hub.Flush);
    }

    [Fact]
    public void Dispose_never_throws_on_an_unplugged_hub()
    {
        var sim = TypicalHub();
        var hub = Open(sim);
        sim.ThrowOnWrite = true;
        hub.Dispose();
        Assert.True(sim.Disposed);
    }

    [Fact]
    public void SetDuty_is_not_supported_yet_and_sends_nothing()
    {
        var sim = TypicalHub();
        using var hub = Open(sim);
        sim.Writes.Clear();

        var e = Assert.Throws<NotSupportedException>(() => hub.SetDuty(0, 50));
        Assert.Contains("#23", e.Message, StringComparison.Ordinal);
        Assert.Empty(sim.Writes);
    }

    [Fact]
    public void Fan_speed_payload_clamps_nothing_and_lists_channel_and_percent()
    {
        // The builder is kept (internal) for when #23 verifies it.
        var p = new byte[9];
        Assert.Equal(9, FanSpeedPayload(p, [1, 4], [20, 100]));
        Assert.Equal(new byte[] { 2, 1, 0, 20, 0, 4, 0, 100, 0 }, p);
        Assert.Throws<ArgumentException>(() => FanSpeedPayload(new byte[4], [1, 4], [20, 100]));
    }

    [Fact]
    public void RestoreAuto_hands_back_hardware_mode_and_pauses_lighting()
    {
        var sim = TypicalHub();
        using var hub = Open(sim);
        sim.Writes.Clear();
        hub.RestoreAuto();
        Assert.Equal(ModeHardware, sim.Commands(CmdSetProperty).Single()[ArgsOffset + 2]);

        sim.Writes.Clear();
        hub.Flush();
        Assert.Empty(sim.Writes);
        hub.RestoreAuto(); // already in hardware mode: nothing to send
        Assert.Empty(sim.Writes);
    }

    static LinkHubDevice OpenWithRearm(HubSim sim, TimeSpan rearmAfter)
    {
        var dev = new LinkHubDriver(new SimHost(sim)) { CoolingTimer = false, RearmAfter = rearmAfter }
            .Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        return Assert.IsType<LinkHubDevice>(dev);
    }

    /// <summary>True if <paramref name="writes"/> start by re-entering software mode and reopening the lighting endpoint.</summary>
    static bool StartsWithRearm(List<byte[]> writes) =>
        writes.Count >= 3
        && writes[0][CommandOffset] == CmdSetProperty && writes[0].AsSpan(ArgsOffset, 3).SequenceEqual(new byte[] { PropMode, 0, ModeSoftware })
        && writes[1][CommandOffset] == CmdCloseHandle && writes[1][ArgsOffset + 1] == HandleLighting
        && writes[2][CommandOffset] == CmdOpenEndpoint && writes[2][ArgsOffset] == HandleLighting && writes[2][ArgsOffset + 1] == EndpointLighting;

    [Fact]
    public void Hub_asks_the_engine_for_a_keep_alive_every_five_seconds()
    {
        using var hub = Open(TypicalHub());
        var keepAlive = Assert.IsAssignableFrom<IKeepAlive>(hub);
        Assert.Equal(TimeSpan.FromSeconds(5), keepAlive.KeepAliveInterval);
        Assert.True(LinkHubDevice.DefaultRearmAfter > keepAlive.KeepAliveInterval); // keep-alive frames don't re-arm
    }

    [Fact]
    public void Frames_close_together_are_sent_without_re_entering_software_mode()
    {
        var sim = TypicalHub();
        using var hub = OpenWithRearm(sim, TimeSpan.FromHours(1));
        sim.Writes.Clear();
        hub.Flush();
        hub.Flush();
        Assert.Empty(sim.Commands(CmdSetProperty));
        Assert.Empty(sim.Commands(CmdOpenEndpoint));
    }

    [Fact]
    public void Frame_after_a_long_gap_re_enters_software_mode_and_reopens_lighting_first()
    {
        var sim = TypicalHub();
        using var hub = OpenWithRearm(sim, TimeSpan.Zero); // every gap counts as long
        sim.Writes.Clear();
        hub.Flush();

        Assert.True(StartsWithRearm(sim.Writes));
        Assert.Equal(CmdWriteEndpoint, sim.Writes[3][CommandOffset]);
        Assert.All(sim.Writes.Skip(4), w => Assert.Equal(CmdStreamEndpoint, w[CommandOffset]));
    }

    [Fact]
    public void Frame_after_a_failed_one_re_enters_software_mode_first_then_frames_go_on_as_usual()
    {
        var sim = TypicalHub();
        using var hub = OpenWithRearm(sim, TimeSpan.FromHours(1));
        sim.Silent = true; // e.g. the hub timed out and stopped taking lighting writes
        Assert.Throws<IOException>(hub.Flush);
        sim.Silent = false;

        sim.Writes.Clear();
        hub.Flush();
        Assert.True(StartsWithRearm(sim.Writes));

        sim.Writes.Clear();
        hub.Flush();
        Assert.Equal(CmdWriteEndpoint, sim.Writes[0][CommandOffset]);
        Assert.Empty(sim.Commands(CmdSetProperty));
    }

    [Fact]
    public void Re_arming_never_overrides_a_hand_back_to_hardware_mode()
    {
        var sim = TypicalHub();
        using var hub = OpenWithRearm(sim, TimeSpan.Zero);
        hub.RestoreAuto();
        sim.Writes.Clear();
        hub.Flush();
        Assert.Empty(sim.Writes);
    }

    [Fact]
    public void A_late_reply_is_skipped_instead_of_answering_the_next_request()
    {
        // The third stale-handle close (auxiliary) times out; its answer arrives after the mode
        // change is sent, ahead of the mode change's own answer. Taking it as the answer would
        // fail the mode change (wrong command) and every request after it would be one behind.
        var sim = TypicalHub();
        sim.AnswerLate(CmdCloseHandle, 3);
        using var hub = Open(sim);

        Assert.Equal(1, sim.LateAnswers);
        Assert.Equal(4, hub.Zones.Count);
        sim.Writes.Clear();
        hub.Flush();
        Assert.NotEmpty(sim.Writes);
    }

    [Fact]
    public void A_late_reply_already_waiting_is_drained_before_the_next_request()
    {
        var sim = TypicalHub();
        using var hub = Open(sim);
        sim.AnswerLate(CmdCloseHandle, 1);
        // A temperature read ends with closing the auxiliary handle; hold that answer back...
        Assert.True(hub.TryReadTemperatures(new double[4]) >= 0);
        // ...then let it arrive before anything new is asked: the next request drains it first.
        sim.ReleaseHeld();
        int drainedBefore = sim.Drained;
        Assert.True(hub.TryReadRpm(new int[3]));
        Assert.True(sim.Drained > drainedBefore);
    }

    [Fact]
    public void Rpm_and_temperatures_map_hub_channels_to_fans()
    {
        var sim = TypicalHub();
        using var hub = Open(sim);
        // 5 channels: status, value LE. Channel 2 has no reading.
        sim.Serve(EndpointFanRpm, [5, 0, 0, 0, 0, 0xE8, 0x03, 1, 0, 0, 0, 0, 0, 0, 0x34, 0x06]);
        sim.Serve(EndpointTemperatures, [2, 0, 0x2C, 0x01, 1, 0, 0]);

        var rpm = new int[3];
        Assert.True(hub.TryReadRpm(rpm));
        Assert.Equal(new[] { 1000, -1, 1588 }, rpm);

        var temps = new double[4];
        Assert.Equal(2, hub.TryReadTemperatures(temps));
        Assert.Equal(30.0, temps[0]);
        Assert.True(double.IsNaN(temps[1]));
    }

    [Fact]
    public void Ls_adapter_falls_back_to_entry_led_count_when_hub_has_none()
    {
        var sim = new HubSim();
        sim.Serve(EndpointChildren, Children((TypeLsAdapter, 0)));
        sim.Serve(EndpointAdapterLeds, [0]);
        var entry = TestDevices.Entry("corsair-icue-link-hub");
        entry.Params!["lsAdapterLeds"] = "22";
        using var dev = new LinkHubDriver(new SimHost(sim)).Open(entry, Detected);
        Assert.Equal(new[] { new LightingZone("LS adapter", 22) }, dev!.Zones);
    }

    // ---- Cooling guard ---------------------------------------------------------------------------

    [Theory]
    [InlineData((byte)0x07)] // a pump / AIO type we don't know
    [InlineData((byte)0x0F)] // plain RX RGB: unknown to us so far
    public void Hub_with_an_unknown_child_is_refused_and_left_untouched(byte type)
    {
        var sim = new HubSim();
        sim.Serve(EndpointChildren, Children((TypeQxFan, 0), (type, 0)));
        var e = Assert.Throws<DeviceRefusedException>(() => OpenGuarded(sim));
        Assert.Contains("possibly a pump", e.Message, StringComparison.Ordinal);

        // The child list answered in hardware mode, so the mode was never touched, not even on dispose.
        Assert.Empty(sim.Commands(CmdSetProperty));
        Assert.DoesNotContain(sim.Writes, w => w[CommandOffset] == CmdOpenEndpoint && w[ArgsOffset] == HandleLighting);
        Assert.True(sim.Disposed);
    }

    [Fact]
    public void Unknown_child_seen_only_in_software_mode_hands_the_hub_back()
    {
        // In hardware mode the child list read fails; after the switch it shows a pump.
        var children = Children((TypeQxFan, 0), ((byte)0x07, 0));
        bool software = false;
        var fake = new FakeHid(513, 513)
        {
            ReplyOncePerWrite = true,
            OnRead = last =>
            {
                var r = new byte[513];
                r[ReplyCommandOffset] = last![CommandOffset];
                if (last[CommandOffset] == CmdSetProperty) software = last[ArgsOffset + 2] == ModeSoftware;
                if (last[CommandOffset] == CmdReadEndpoint && last[ArgsOffset] == HandleAuxiliary)
                {
                    if (!software) r[ReplyStatusOffset] = 0x05; // refused in hardware mode
                    else children.CopyTo(r, ReplyPayloadOffset);
                }
                return r;
            },
        };
        var driver = new LinkHubDriver(new SimHost(fake)) { CoolingTimer = false };
        Assert.Throws<DeviceRefusedException>(() => driver.Open(TestDevices.Entry("corsair-icue-link-hub"), Detected));

        Assert.False(software);
        Assert.Equal(ModeHardware, fake.Writes.Last(w => w[CommandOffset] == CmdSetProperty)[ArgsOffset + 2]);
        Assert.DoesNotContain(fake.Writes, w => w[CommandOffset] == CmdOpenEndpoint && w[ArgsOffset] == HandleLighting);
        Assert.True(fake.Disposed);
    }

    [Fact]
    public void Developer_setting_keeps_a_hub_with_an_unknown_child()
    {
        var sim = new HubSim();
        sim.Serve(EndpointChildren, Children((TypeQxFan, 0), ((byte)0x07, 0)));
        using var hub = OpenGuarded(sim, allowUntested: true);
        Assert.NotNull(hub);
        Assert.Equal(["QX fan 1"], hub.Zones.Select(z => z.Name)); // the unknown child isn't lit
    }

    [Fact]
    public void Hub_whose_fan_speeds_cannot_be_read_is_refused()
    {
        // Fail closed: a guard that can't read speeds before or after the switch can't watch anything.
        var sim = TypicalHub();
        sim.RpmUnreadable = true;
        var e = Assert.Throws<DeviceRefusedException>(() => OpenGuarded(sim));
        Assert.Contains("fan speeds", e.Message, StringComparison.Ordinal);
        Assert.Equal(ModeHardware, sim.Commands(CmdSetProperty).Last()[ArgsOffset + 2]);
        Assert.DoesNotContain(sim.Writes, w => w[CommandOffset] == CmdOpenEndpoint && w[ArgsOffset] == HandleLighting);
        Assert.True(sim.Disposed);

        // The developer setting keeps it (nothing to watch).
        var dev = TypicalHub();
        dev.RpmUnreadable = true;
        using var hub = OpenGuarded(dev, allowUntested: true);
        Assert.NotNull(hub);
        Assert.Equal(0, hub.WatchedFans);
    }

    [Fact]
    public void Hardware_mode_speed_read_failing_falls_back_to_a_read_after_the_switch()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200);
        sim.FailRpmReads = 1; // the read before the switch
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        Assert.Equal(1, hub.WatchedFans);
    }

    [Fact]
    public void Stalled_fan_trips_after_two_checks_hands_the_hub_back_and_stops_frames()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200, 1100, null, 900);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        Assert.Equal(3, hub.WatchedFans);

        hub.Flush(); // speeds unchanged: frame sent
        Assert.False(hub.CoolingTripped);

        sim.Rpm = Rpm(null, 1200, 0, null, 900); // channel 2 stalled
        sim.Writes.Clear();
        hub.Flush(); // first bad check: not yet
        Assert.False(hub.CoolingTripped);
        Assert.Contains(sim.Writes, w => w[CommandOffset] == CmdWriteEndpoint);

        sim.Writes.Clear();
        var e = Assert.Throws<IOException>(hub.Flush); // second bad check in a row
        Assert.Contains("Cooling guard: the fan on hub channel 2 went from 1100 rpm to 0 rpm", e.Message, StringComparison.Ordinal);
        Assert.Contains("handed back", e.Message, StringComparison.Ordinal);
        Assert.True(hub.CoolingTripped);
        Assert.Equal(ModeHardware, sim.Commands(CmdSetProperty).Single()[ArgsOffset + 2]);
        Assert.DoesNotContain(sim.Writes, w => w[CommandOffset] is CmdWriteEndpoint or CmdStreamEndpoint);

        // From then on no frame is sent, even if the speeds look fine again.
        sim.Rpm = Rpm(null, 1200, 1100, null, 900);
        sim.Writes.Clear();
        Assert.Throws<IOException>(hub.Flush);
        Assert.False(hub.CheckCooling());
        Assert.Empty(sim.Writes);
    }

    [Fact]
    public void One_slow_check_between_good_ones_does_not_trip()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        sim.Rpm = Rpm(null, 100);
        Assert.True(hub.CheckCooling());
        sim.Rpm = Rpm(null, 1200);
        Assert.True(hub.CheckCooling()); // resets the count
        sim.Rpm = Rpm(null, 100);
        Assert.True(hub.CheckCooling());
        Assert.False(hub.CoolingTripped);
    }

    [Fact]
    public void Slow_checks_are_counted_per_fan()
    {
        // Channel 1 (A) and channel 2 (B) each bad once in turn: no fan was bad twice in a row.
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200, 1100);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        Assert.Equal(2, hub.WatchedFans);
        for (int i = 0; i < 3; i++)
        {
            sim.Rpm = Rpm(null, 100, 1100);
            Assert.True(hub.CheckCooling());
            sim.Rpm = Rpm(null, 1200, 100);
            Assert.True(hub.CheckCooling());
        }
        Assert.False(hub.CoolingTripped);

        // A bad twice in a row trips, B being fine meanwhile. (A was good on the last check, so this starts at 0.)
        sim.Rpm = Rpm(null, 100, 1100);
        Assert.True(hub.CheckCooling());
        Assert.False(hub.CheckCooling());
        Assert.True(hub.CoolingTripped);
        Assert.Contains("the fan on hub channel 1 went from 1200 rpm to 100 rpm", hub.TripReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_speed_read_leaves_the_slow_counts_alone()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);

        // A failed read doesn't count as a slow check...
        sim.FailRpmReads = 1;
        Assert.True(hub.CheckCooling());
        sim.Rpm = Rpm(null, 100);
        Assert.True(hub.CheckCooling()); // first bad check
        Assert.False(hub.CoolingTripped);

        // ...nor does it reset one: bad, failed read, bad is still two bad checks in a row.
        sim.FailRpmReads = 1;
        Assert.True(hub.CheckCooling());
        Assert.False(hub.CheckCooling());
        Assert.True(hub.CoolingTripped);
        Assert.Contains("hub channel 1", hub.TripReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Trip_is_surfaced_through_ISafetyTrip()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        var trip = Assert.IsAssignableFrom<ISafetyTrip>(hub); // what the app polls
        Assert.Null(trip.TripReason);

        sim.Rpm = Rpm(null, 0);
        Assert.True(hub.CheckCooling());
        Assert.Null(hub.TripReason);
        Assert.False(hub.CheckCooling());

        var e = Assert.Throws<IOException>(hub.Flush);
        Assert.Equal(e.Message, trip.TripReason);
        Assert.StartsWith("Cooling guard:", trip.TripReason, StringComparison.Ordinal);
        // The hub was already handed back when the reason became visible.
        Assert.Equal(ModeHardware, sim.Commands(CmdSetProperty).Last()[ArgsOffset + 2]);
    }

    [Fact]
    public void Curve_ramping_a_fan_down_does_not_trip()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1400);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        sim.Rpm = Rpm(null, 700); // half its starting speed, but far from stopped
        for (int i = 0; i < 5; i++) Assert.True(hub.CheckCooling());
        hub.Flush();
        Assert.False(hub.CoolingTripped);
    }

    [Fact]
    public void Fan_losing_its_reading_trips_the_guard()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200, 1100, null, 900);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        sim.Rpm = Rpm(null, 1200, 1100, null, null);
        Assert.True(hub.CheckCooling());
        Assert.False(hub.CheckCooling());
        Assert.True(hub.CoolingTripped);
    }

    [Fact]
    public void Failed_speed_reads_trip_only_after_three_in_a_row()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);

        sim.FailRpmReads = 1; // one transient failure
        Assert.True(hub.CheckCooling());
        Assert.True(hub.CheckCooling());
        sim.FailRpmReads = 2; // two in a row, then a good read resets the count
        Assert.True(hub.CheckCooling());
        Assert.True(hub.CheckCooling());
        Assert.True(hub.CheckCooling());
        Assert.False(hub.CoolingTripped);

        sim.FailRpmReads = 3;
        Assert.True(hub.CheckCooling());
        Assert.True(hub.CheckCooling());
        Assert.False(hub.CheckCooling());
        Assert.True(hub.CoolingTripped);
        var e = Assert.Throws<IOException>(hub.Flush);
        Assert.Contains("the hub did not answer the fan speed read", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Trip_message_says_so_when_the_hub_did_not_confirm_the_hand_back()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        sim.Rpm = Rpm(null, 0);
        Assert.True(hub.CheckCooling());
        sim.ThrowOnWriteOf = CmdSetProperty;
        Assert.False(hub.CheckCooling());
        var e = Assert.Throws<IOException>(hub.Flush);
        Assert.Contains("tried to hand the hub back", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unpowered_fans_are_not_watched()
    {
        // The hardware test's case: no valid speed on any channel, before or after the switch.
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, null, null, null, null);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        Assert.Equal(0, hub.WatchedFans);

        sim.Writes.Clear();
        hub.Flush();
        Assert.True(hub.CheckCooling());
        Assert.False(hub.CoolingTripped);
        Assert.Contains(sim.Writes, w => w[CommandOffset] == CmdWriteEndpoint);
        Assert.DoesNotContain(sim.Writes, w => w[CommandOffset] == CmdSetProperty);
    }

    [Fact]
    public void Slow_or_unpowered_fan_is_ignored_while_spinning_fans_are_watched()
    {
        // Channel 1 unpowered, channel 2 at 250 rpm (under the 300 rpm floor), channel 4 spinning.
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, null, 250, null, 1000);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        Assert.Equal(1, hub.WatchedFans);

        sim.Rpm = Rpm(null, null, 0, null, 950); // only the ignored fan stopped
        Assert.True(hub.CheckCooling());
        Assert.True(hub.CheckCooling());
        hub.Flush();
        Assert.False(hub.CoolingTripped);
    }

    [Fact]
    public void Normal_speeds_keep_lighting_and_the_guard_does_not_allocate()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200, 1100, null, 900);
        using var hub = OpenGuarded(sim);
        Assert.NotNull(hub);
        sim.Rpm = Rpm(null, 1000, 700, null, 800);

        sim.Writes.Clear();
        hub.Flush();
        Assert.Contains(sim.Writes, w => w[CommandOffset] == CmdOpenEndpoint && w[ArgsOffset + 1] == EndpointFanRpm); // the guard ran
        Assert.Contains(sim.Writes, w => w[CommandOffset] == CmdWriteEndpoint);
        Assert.False(hub.CoolingTripped);

        sim.Record = false;
        var colours = new Rgb[34];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            colours[0] = new Rgb((byte)i, 0, 0);
            hub.SetZone(0, colours);
            hub.Flush(); // reads the speeds on every frame here
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.False(hub.CoolingTripped);
    }

    [Fact]
    public void Baseline_is_taken_after_the_switch_when_hardware_mode_reports_no_speeds()
    {
        // Speeds invalid in hardware mode, valid in software mode: the guard still watches the fan.
        var valid = Rpm(null, 1200);
        var invalid = Rpm(null, null);
        bool software = false;
        byte opened = 0;
        var fake = new FakeHid(513, 513) { ReplyOncePerWrite = true };
        fake.OnRead = last =>
        {
            var r = new byte[513];
            r[ReplyCommandOffset] = last![CommandOffset];
            if (last[CommandOffset] == CmdSetProperty) software = last[ArgsOffset + 2] == ModeSoftware;
            if (last[CommandOffset] == CmdOpenEndpoint && last[ArgsOffset] == HandleAuxiliary) opened = last[ArgsOffset + 1];
            if (last[CommandOffset] == CmdReadEndpoint && last[ArgsOffset] == HandleAuxiliary)
            {
                if (opened == EndpointChildren) Children((TypeQxFan, 0)).CopyTo(r, ReplyPayloadOffset);
                if (opened == EndpointFanRpm) (software ? valid : invalid).CopyTo(r, ReplyPayloadOffset);
            }
            return r;
        };
        using var dev = (LinkHubDevice?)new LinkHubDriver(new SimHost(fake)) { CoolingTimer = false }.Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        Assert.NotNull(dev);
        Assert.Equal(1, dev.WatchedFans);
    }

    [Fact]
    public void Timer_trips_the_guard_while_no_frames_are_sent()
    {
        var sim = TypicalHub();
        sim.Rpm = Rpm(null, 1200);
        var driver = new LinkHubDriver(new SimHost(sim)) { CoolingCheckInterval = TimeSpan.FromMilliseconds(20), CoolingTimer = true };
        using var hub = (LinkHubDevice?)driver.Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
        Assert.NotNull(hub);

        sim.Rpm = Rpm(null, 0); // no Flush from here on
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!hub.CoolingTripped && DateTime.UtcNow < until) Thread.Sleep(10);

        Assert.True(hub.CoolingTripped);
        // What the app polls while lighting is paused: the trip is visible without any Flush.
        Assert.StartsWith("Cooling guard: the fan on hub channel 1", hub.TripReason, StringComparison.Ordinal);
        hub.Dispose();
        Assert.Equal(ModeHardware, sim.Commands(CmdSetProperty).Last()[ArgsOffset + 2]);
    }

    [Fact]
    public void Dispose_racing_the_guard_timer_is_safe()
    {
        for (int i = 0; i < 20; i++)
        {
            var sim = TypicalHub();
            sim.Rpm = Rpm(null, 1200);
            var driver = new LinkHubDriver(new SimHost(sim)) { CoolingCheckInterval = TimeSpan.FromMilliseconds(2), CoolingTimer = true };
            var hub = (LinkHubDevice?)driver.Open(TestDevices.Entry("corsair-icue-link-hub"), Detected);
            Assert.NotNull(hub);
            Thread.Sleep(i % 5);
            hub.Dispose();
            Assert.True(sim.Disposed);

            // Nothing is sent after Dispose, even by a timer callback that was already queued.
            int sent = sim.Writes.Count;
            Thread.Sleep(15);
            Assert.Equal(sent, sim.Writes.Count);
        }
    }

    [Theory]
    [InlineData(0, 513, 1)]
    [InlineData(502, 513, 1)]
    [InlineData(503, 513, 2)]
    [InlineData(54, 65, 1)]
    [InlineData(55, 65, 2)]
    [InlineData(114, 65, 2)]
    [InlineData(115, 65, 3)]
    public void Packet_count(int bytes, int report, int packets) => Assert.Equal(packets, PacketCount(bytes, report));
}
