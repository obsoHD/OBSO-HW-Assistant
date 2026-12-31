using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Devices;

public enum DeviceKind { Keyboard, Mouse, Headset, Motherboard, Gpu, Memory, FanHub, LedStrip, Cooler, Mousepad, Monitor, Speaker, Other }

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
/// Optional capability of a device that can stop itself for safety (the Corsair LINK hub's cooling
/// guard, for example), including while no frames are sent. Once <see cref="TripReason"/> is set the
/// device stays stopped until it is opened again: the host should detach it, show the reason and not
/// reopen it on its own.
/// </summary>
public interface ISafetyTrip
{
    /// <summary>Why the device stopped itself, or null while it hasn't. Cheap and safe from any thread (never waits on the device).</summary>
    string? TripReason { get; }
}

/// <summary>
/// Optional capability of a device that goes back to its own built-in lighting when it isn't written
/// to for a while (the Corsair LINK hub drops out of software mode, for example). While the lights are
/// paused dark, the engine sends such a device black again at least every <see cref="KeepAliveInterval"/>
/// so it stays dark (see <see cref="LightingEngine.RenderKeepAlive"/>). Devices without it
/// keep the one black frame they were sent.
/// </summary>
public interface IKeepAlive
{
    /// <summary>Longest the device may go without a frame and still keep showing it. Constant per device.</summary>
    TimeSpan KeepAliveInterval { get; }
}

/// <summary>What a device answered to <see cref="IMatrixRowProbe.SendRow"/>.</summary>
public enum RowProbeResult
{
    /// <summary>The device acknowledged the row with an "ok" status.</summary>
    Accepted,
    /// <summary>The device answered with a failure status (failed, not supported, timeout).</summary>
    Rejected,
    /// <summary>No usable answer (still busy after the retries, or an answer to something else).</summary>
    NoAnswer,
}

/// <summary>
/// Optional capability of a keyboard driven as one rows × columns LED matrix: sends a single row,
/// including the one row just past <see cref="Rows"/>, with the driver's normal (not saved) frame
/// packet, and reports the device's reply. Used by key calibration to find out whether a keyboard has
/// one more LED row than its device entry says, and to light cells in that row. Call only from the
/// thread that paints the device (the engine does), never at the same time as <see cref="ILightingDevice.Flush"/>.
/// </summary>
public interface IMatrixRowProbe
{
    /// <summary>Rows the device is driven with.</summary>
    int Rows { get; }
    /// <summary>LEDs per row.</summary>
    int Columns { get; }
    /// <summary>
    /// Sends <paramref name="leds"/> (up to <see cref="Columns"/>) as row <paramref name="row"/>, which must be
    /// 0..<see cref="Rows"/> (so at most one row past the matrix), and waits for the device's reply.
    /// </summary>
    RowProbeResult SendRow(int row, ReadOnlySpan<Rgb> leds);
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
    /// <summary>
    /// Takes control of a matched device. Must check it really is that device before writing.
    /// Returns null if the device isn't there or doesn't answer (the host may try again later).
    /// </summary>
    /// <exception cref="DeviceRefusedException">The device answered but must not be driven; the message says why.</exception>
    ILightingDevice? Open(DeviceEntry entry, DetectedDevice device);
}

/// <summary>
/// Thrown by <see cref="IDeviceDriver.Open"/> when a device answered but the driver refuses to drive it
/// (for safety). The device is left as it was found; the host shows the message and doesn't retry.
/// </summary>
public sealed class DeviceRefusedException(string message) : Exception(message);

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
