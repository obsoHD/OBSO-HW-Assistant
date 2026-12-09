using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Devices;

public enum DeviceKind { Keyboard, Mouse, Headset, Motherboard, Gpu, Memory, FanHub, LedStrip, Other }

/// <summary>How a device is reached. USB/HID devices match on vendor + product id, PCI devices on subsystem ids.</summary>
public enum Bus { Usb, Pci, Smbus }

/// <summary>A hardware id pattern, e.g. USB 1532:0287.</summary>
public readonly record struct HardwareId(Bus Bus, ushort VendorId, ushort ProductId)
{
    public override string ToString() => $"{Bus} {VendorId:X4}:{ProductId:X4}";
}

/// <summary>A device seen on this PC by the host's scan.</summary>
public sealed record DetectedDevice(HardwareId Id, string Name, string InstancePath);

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
/// A driver knows one family of devices. The host scans the PC, offers each match to the driver
/// whose <see cref="Supports"/> lists its id, and calls <see cref="Open"/> to take control.
/// </summary>
public interface IDeviceDriver
{
    string Id { get; }
    string Name { get; }
    IReadOnlyList<HardwareId> Supports { get; }
    ILightingDevice? Open(DetectedDevice device);
}

public enum SupportLevel { Planned, Preview, Supported }

/// <summary>A device family the project knows about, with how far its driver is.</summary>
public sealed record CatalogEntry(string Vendor, string Product, DeviceKind Kind, SupportLevel Support, string Notes, params HardwareId[] Ids);

/// <summary>
/// Devices the project targets. Contributors adding hardware add an entry here with the driver.
/// </summary>
public static class DeviceCatalog
{
    static HardwareId Usb(ushort vid, ushort pid) => new(Bus.Usb, vid, pid);

    public static IReadOnlyList<CatalogEntry> Entries { get; } =
    [
        new("Razer", "BlackWidow V4", DeviceKind.Keyboard, SupportLevel.Planned, "Per-key RGB: 106 keys + 18 underglow LEDs, Razer 91-byte feature reports on interface 3.", Usb(0x1532, 0x0287)),
        new("Razer", "Basilisk V3", DeviceKind.Mouse, SupportLevel.Planned, "11 LEDs (logo, wheel, underglow), Razer 91-byte feature reports on interface 3.", Usb(0x1532, 0x0099)),
        new("Corsair", "iCUE LINK System Hub", DeviceKind.FanHub, SupportLevel.Planned, "LINK fans, pumps and adapters: lighting and fan speed (Corsair Bragi protocol).", Usb(0x1B1C, 0x0C3F)),
        new("ASUS", "Aura LED Controller (AULA3)", DeviceKind.Motherboard, SupportLevel.Planned, "Board LEDs, addressable (ARGB) and 12 V RGB headers, 65-byte HID reports on interface 2.", Usb(0x0B05, 0x1939)),
        new("Gainward", "GeForce RTX 5080 Phoenix", DeviceKind.Gpu, SupportLevel.Planned, "Single-zone card lighting over the GPU's I²C bus (address 0x49, PNY-style registers).", new HardwareId(Bus.Pci, 0x10DE, 0x2C02)),
    ];

    public static CatalogEntry? Find(HardwareId id) => Entries.FirstOrDefault(e => e.Ids.Contains(id));
}

/// <summary>
/// The drivers built into the app, compiled in (no plugins are loaded at runtime, so nothing
/// downloaded can run code with the app's admin rights). New drivers are added to <see cref="All"/>.
/// </summary>
public static class DriverRegistry
{
    public static IReadOnlyList<IDeviceDriver> All { get; } = [];

    public static IDeviceDriver? For(HardwareId id) => All.FirstOrDefault(d => d.Supports.Contains(id));
}
