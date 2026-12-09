using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Drivers.Tests;

/// <summary>A fake HID device: records everything sent and answers from a script.</summary>
public sealed class FakeHid(int output = 65, int input = 65, int feature = 91) : IHidDevice
{
    public int OutputReportLength { get; } = output;
    public int InputReportLength { get; } = input;
    public int FeatureReportLength { get; } = feature;

    public List<byte[]> Writes { get; } = [];
    public List<byte[]> FeaturesSet { get; } = [];
    /// <summary>Answers for GetFeature, given the last feature report set. Default: echo it back with status "ok" (0x02) in byte 1.</summary>
    public Func<byte[], byte[]>? OnGetFeature { get; set; }
    /// <summary>Answers for Read, given the last report written; null = timeout.</summary>
    public Func<byte[]?, byte[]?>? OnRead { get; set; }
    public bool Disposed { get; private set; }
    /// <summary>Makes <see cref="FakeHidHost.Open"/> throw for this endpoint (in use, unplugged…).</summary>
    public bool FailOpen { get; set; }
    /// <summary>
    /// Like a real device: at most one input report per output report, so a read with nothing new
    /// written times out. Off by default (then every read is answered from the last write).
    /// </summary>
    public bool ReplyOncePerWrite { get; set; }
    bool _answered;

    public void Write(ReadOnlySpan<byte> report) { Writes.Add(report.ToArray()); _answered = false; }

    public int Read(Span<byte> report, int timeoutMs)
    {
        if (ReplyOncePerWrite && (_answered || Writes.Count == 0)) return 0;
        _answered = true;
        var answer = OnRead?.Invoke(Writes.LastOrDefault());
        if (answer is null) return 0;
        int n = Math.Min(answer.Length, report.Length);
        answer.AsSpan(0, n).CopyTo(report);
        return n;
    }

    public void SetFeature(ReadOnlySpan<byte> report) => FeaturesSet.Add(report.ToArray());

    public void GetFeature(Span<byte> report)
    {
        var last = FeaturesSet.LastOrDefault() ?? new byte[report.Length];
        byte[] answer;
        if (OnGetFeature is not null) answer = OnGetFeature(last);
        else { answer = (byte[])last.Clone(); if (answer.Length > 1) answer[1] = 0x02; }
        answer.AsSpan(0, Math.Min(answer.Length, report.Length)).CopyTo(report);
    }

    public void Dispose() => Disposed = true;
}

public sealed class FakeHidHost : IHidHost
{
    public List<(HidEndpoint Endpoint, FakeHid Device)> Devices { get; } = [];

    public FakeHid Add(ushort vid, ushort pid, int iface, ushort usagePage = 0, ushort usage = 0, FakeHid? device = null)
    {
        var d = device ?? new FakeHid();
        Devices.Add((new HidEndpoint(vid, pid, iface, usagePage, usage, $"fake#{vid:x4}:{pid:x4}&mi_{iface:x2}#{Devices.Count}"), d));
        return d;
    }

    public IReadOnlyList<HidEndpoint> Find(ushort vendorId, ushort productId) =>
        Devices.Where(d => d.Endpoint.VendorId == vendorId && d.Endpoint.ProductId == productId).Select(d => d.Endpoint).ToList();

    public IHidDevice Open(HidEndpoint endpoint)
    {
        var d = Devices.First(d => d.Endpoint == endpoint).Device;
        return d.FailOpen ? throw new IOException("The device is in use.") : d;
    }
}

/// <summary>A fake I²C bus with programmable devices at addresses.</summary>
public sealed class FakeI2c : II2cBus
{
    public string Name => "fake";
    public List<(byte Address, byte[] Data)> BlockWrites { get; } = [];
    public List<(byte Address, byte Register, byte Value)> ByteWrites { get; } = [];
    /// <summary>Addresses that ACK. Writes to others fail, like a real bus.</summary>
    public HashSet<byte> Present { get; } = [];
    public Func<byte, byte[]>? OnReadBlock { get; set; }
    public bool Disposed { get; private set; }

    public bool WriteBlock(byte address, ReadOnlySpan<byte> data)
    {
        if (!Present.Contains(address)) return false;
        BlockWrites.Add((address, data.ToArray()));
        return true;
    }

    public int ReadBlock(byte address, Span<byte> data)
    {
        if (!Present.Contains(address)) return -1;
        var a = OnReadBlock?.Invoke(address) ?? [];
        int n = Math.Min(a.Length, data.Length);
        a.AsSpan(0, n).CopyTo(data);
        return n;
    }

    public bool WriteByte(byte address, byte reg, byte value)
    {
        if (!Present.Contains(address)) return false;
        ByteWrites.Add((address, reg, value));
        return true;
    }

    public int ReadByte(byte address, byte reg) => Present.Contains(address) ? 0 : -1;

    public void Dispose() => Disposed = true;
}

public sealed class FakeI2cHost(FakeI2c bus) : II2cHost
{
    public II2cBus? OpenForPci(ushort vendorId, ushort deviceId, ushort subsystemVendorId, ushort subsystemDeviceId) => bus;
}

public static class TestDevices
{
    /// <summary>Loads a shipped device database entry by id.</summary>
    public static DeviceEntry Entry(string id) =>
        DeviceDatabase.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", id + ".json")));
}
