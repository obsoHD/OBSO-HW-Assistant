using System.Globalization;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Gpu;

/// <summary>
/// Checks shared by the GPU I²C drivers. Writing wrong bytes to a graphics card's I²C bus can damage
/// it, so everything here refuses rather than guesses.
/// </summary>
internal static class GpuI2c
{
    /// <summary>Most addresses an entry may list. Entries never need more; a long list smells like a scan.</summary>
    public const int MaxAddresses = 4;

    /// <summary>A 7-bit address outside the reserved ranges.</summary>
    public static bool ValidAddress(int address) => address is >= 0x08 and <= 0x77;

    /// <summary>
    /// Opens the bus of the exact card the entry matched: the detected device must be a PCI device
    /// with a subsystem, and the entry must have a rule naming exactly that device and subsystem.
    /// </summary>
    public static II2cBus? OpenBus(II2cHost? host, DeviceEntry entry, DetectedDevice device)
    {
        if (host is null || device.Id.Bus != Bus.Pci || device.Subsystem is not { } sub) return null;
        bool matched = false;
        foreach (var rule in entry.Match.Pci ?? [])
        {
            if (rule.Subsystem is null) continue;
            if (TryPair(rule.Device, out var v, out var d) && TryPair(rule.Subsystem, out var sv, out var sd)
                && v == device.Id.VendorId && d == device.Id.ProductId && sv == sub.VendorId && sd == sub.DeviceId)
            { matched = true; break; }
        }
        return matched ? host.OpenForPci(device.Id.VendorId, device.Id.ProductId, sub.VendorId, sub.DeviceId) : null;
    }

    /// <summary>"VVVV:DDDD" with no wildcard.</summary>
    static bool TryPair(string s, out ushort a, out ushort b)
    {
        a = b = 0;
        return s.Length == 9 && s[4] == ':'
            && ushort.TryParse(s.AsSpan(0, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a)
            && ushort.TryParse(s.AsSpan(5, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    /// <summary>One address in "0xNN" form.</summary>
    public static bool TryParseAddress(string s, out byte address)
    {
        address = 0;
        if (s.Length is < 3 or > 4 || !s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return false;
        if (!byte.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) || !ValidAddress(v)) return false;
        address = v;
        return true;
    }

    /// <summary>The single "i2cAddress" parameter, or null if missing or invalid.</summary>
    public static byte? Address(DeviceEntry entry) =>
        entry.Params is { } p && p.TryGetValue("i2cAddress", out var s) && TryParseAddress(s.Trim(), out var a) ? a : null;

    /// <summary>
    /// The space-separated "i2cAddresses" parameter, in order. Null if missing, empty, too long, or if
    /// any address is invalid or repeated.
    /// </summary>
    public static byte[]? Addresses(DeviceEntry entry)
    {
        if (entry.Params is not { } p || !p.TryGetValue("i2cAddresses", out var text)) return null;
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > MaxAddresses) return null;
        var list = new byte[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!TryParseAddress(parts[i], out list[i])) return null;
            for (int j = 0; j < i; j++) if (list[j] == list[i]) return null;
        }
        return list;
    }

    /// <summary>The "probe" parameter: "true" or "false". Anything else (or missing) is null.</summary>
    public static bool? Probe(DeviceEntry entry) =>
        entry.Params is { } p && p.TryGetValue("probe", out var s)
            ? s.Trim() switch { "true" => true, "false" => false, _ => null }
            : null;
}

/// <summary>
/// Base for a device lit over I²C/SMBus (a GPU by default). Owns the bus. After a run of failed
/// frames (card gone, driver reset) it stops writing instead of hammering the bus.
/// </summary>
internal abstract class I2cLightingDevice(II2cBus bus, string name, IReadOnlyList<LightingZone> zones,
    DeviceKind kind = DeviceKind.Gpu, string stoppedMessage = "the card stopped answering on its I²C bus.") : ILightingDevice
{
    /// <summary>Consecutive failed frames before the device stops sending (about a second at 30 fps).</summary>
    public const int MaxConsecutiveFailures = 30;

    protected II2cBus Bus { get; } = bus;
    int _failures;

    public string Name { get; } = name;
    public DeviceKind Kind { get; } = kind;
    public IReadOnlyList<LightingZone> Zones { get; } = zones;
    /// <summary>True once the device gave up after repeated write failures.</summary>
    public bool Stopped { get; private set; }

    public abstract void SetZone(int zone, ReadOnlySpan<Rgb> leds);

    /// <summary>Sends what changed. Returns false if any write failed.</summary>
    protected abstract bool FlushCore();

    /// <summary>
    /// Sends the frame. A failed write is tolerated (one bad frame is common on a busy bus), but after
    /// <see cref="MaxConsecutiveFailures"/> in a row the device stops writing and this throws
    /// <see cref="IOException"/>, then and on every later call, so the engine drops it and the UI
    /// shows the error.
    /// </summary>
    public void Flush()
    {
        if (!Stopped)
        {
            if (FlushCore()) { _failures = 0; return; }
            if (++_failures < MaxConsecutiveFailures) return;
            Stopped = true;
        }
        throw new IOException($"{Name}: {stoppedMessage}");
    }

    /// <summary>
    /// Releases the bus. None of these controllers has a documented "hand back" command, so the
    /// device keeps showing the last colour sent.
    /// </summary>
    public void Dispose()
    {
        Bus.Dispose();
        GC.SuppressFinalize(this);
    }
}
