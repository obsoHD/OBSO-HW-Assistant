namespace Obso.HwAssistant.Drivers.Transport;

/// <summary>
/// An I²C/SMBus bus (e.g. a graphics card's, through the GPU driver's API). Implementations must only
/// be handed to a driver after the device database matched the exact hardware.
/// </summary>
public interface II2cBus : IDisposable
{
    /// <summary>Human-readable bus name for logs.</summary>
    string Name { get; }
    /// <summary>Writes raw bytes to an address with no register byte. Returns false on a NAK/error.</summary>
    bool WriteBlock(byte address, ReadOnlySpan<byte> data);
    /// <summary>Reads raw bytes with no register byte. Returns bytes read, or -1 on error.</summary>
    int ReadBlock(byte address, Span<byte> data);
    bool WriteByte(byte address, byte reg, byte value);
    /// <summary>Returns the byte, or -1 on error.</summary>
    int ReadByte(byte address, byte reg);
}

/// <summary>Finds the I²C bus that belongs to one PCI device (by chip and subsystem ids).</summary>
public interface II2cHost
{
    II2cBus? OpenForPci(ushort vendorId, ushort deviceId, ushort subsystemVendorId, ushort subsystemDeviceId);
}
