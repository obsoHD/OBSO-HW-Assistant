using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Devices;

public enum DeviceKind { Keyboard, Mouse, Headset, Motherboard, Gpu, Memory, FanHub, LedStrip, Other }

/// <summary>How a device is reached. USB devices match on vendor + product id, PCI devices also on subsystem ids, SMBus ones on the motherboard model.</summary>
public enum Bus { Usb, Pci, Smbus }

/// <summary>A hardware id, e.g. USB 1532:0287 or PCI 10DE:2C02.</summary>
public readonly record struct HardwareId(Bus Bus, ushort VendorId, ushort ProductId)
{
    public override string ToString() => $"{Bus} {VendorId:X4}:{ProductId:X4}";
}

/// <summary>A PCI subsystem: which board maker built the card and which model it is.</summary>
public readonly record struct SubsystemId(ushort VendorId, ushort DeviceId)
{
    public override string ToString() => $"{VendorId:X4}:{DeviceId:X4}";
}

/// <summary>A device seen on this PC by the host's scan.</summary>
/// <param name="Id">Bus and vendor/product id.</param>
/// <param name="Name">Name Windows shows for it.</param>
/// <param name="Subsystem">For PCI devices: the card maker's subsystem id.</param>
/// <param name="InstancePath">Windows' device path. Can contain a serial number, so never put it in reports.</param>
/// <param name="PnpClass">Windows' device class, e.g. "Display" for a graphics card, or null if unknown.</param>
public sealed record DetectedDevice(HardwareId Id, string Name, string InstancePath, SubsystemId? Subsystem = null, string? PnpClass = null);

/// <summary>One addressable LED run on a device: a key matrix, a fan ring, a strip header.</summary>
public sealed record LightingZone(string Name, int LedCount);

/// <summary>
/// An open device the lighting engine can paint. Implementations own their connection and must be
/// safe to call from one engine thread at ~30 frames per second without allocating per frame.
/// </summary>
public interface ILightingDevice : IDisposable
{
    string Name { get; }
    DeviceKind Kind { get; }
    IReadOnlyList<LightingZone> Zones { get; }
    /// <summary>Stages colours for one zone; nothing is sent until <see cref="Flush"/>.</summary>
    void SetZone(int zone, ReadOnlySpan<Rgb> leds);
    /// <summary>Sends staged colours to the hardware.</summary>
    void Flush();
}

/// <summary>
/// A driver implements one <b>protocol</b> (e.g. "razer-hid"). Which devices speak it, and with which
/// parameters (address, zones, LED counts), comes from the device database, so one driver covers a
/// whole family and adding a model is a data change.
/// </summary>
public interface IDeviceDriver
{
    /// <summary>Protocol id that device entries refer to.</summary>
    string Protocol { get; }
    string Name { get; }
    /// <summary>Takes control of a matched device. Must check it really is that device before writing.</summary>
    ILightingDevice? Open(DeviceEntry entry, DetectedDevice device);
}

public enum SupportLevel { Planned, Preview, Supported }

/// <summary>
/// The drivers the host was built with. Compiled in, never loaded at runtime, so nothing
/// downloaded can run code with the app's admin rights.
/// </summary>
public sealed class DriverRegistry(IEnumerable<IDeviceDriver> drivers)
{
    readonly IDeviceDriver[] _all = drivers.ToArray();

    public static DriverRegistry Empty { get; } = new([]);

    public IReadOnlyList<IDeviceDriver> All => _all;

    public IDeviceDriver? For(DeviceEntry entry) =>
        _all.FirstOrDefault(d => string.Equals(d.Protocol, entry.Protocol, StringComparison.Ordinal));
}
