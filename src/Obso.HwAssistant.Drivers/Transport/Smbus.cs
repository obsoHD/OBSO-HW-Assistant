namespace Obso.HwAssistant.Drivers.Transport;

/// <summary>
/// The motherboard's SMBus (on AMD boards the chipset's FCH SMBus controller, on Intel the PCH's).
/// An I²C bus plus the SMBus block transactions that motherboard lighting controllers use.
/// <para>
/// Implementations must space transactions (OpenRGB waits 1 ms after each write to an ASRock
/// controller) and must share the bus with other users of it (sensor readers) through the usual
/// system-wide SMBus lock, so a driver never has to sleep on the lighting thread.
/// </para>
/// </summary>
public interface ISmbusBus : II2cBus
{
    /// <summary>
    /// SMBus "block write": <c>reg, count, data…</c> (0–32 data bytes). Returns false on a NAK or
    /// any other error.
    /// </summary>
    bool WriteBlockData(byte address, byte reg, ReadOnlySpan<byte> data);

    /// <summary>
    /// SMBus "block read" of <paramref name="reg"/>: the device answers with a count, then that
    /// many bytes. Copies up to <paramref name="data"/>'s length and returns the count the device
    /// sent, or -1 on error.
    /// </summary>
    int ReadBlockData(byte address, byte reg, Span<byte> data);
}

/// <summary>
/// Opens the motherboard's SMBus. Only ever called for a device entry matched by board maker and
/// model, and only for the single address that entry names.
/// </summary>
public interface ISmbusHost
{
    /// <summary>The board's main SMBus, or null if it can't be reached (no kernel driver, no access).</summary>
    ISmbusBus? OpenBoardSmbus();
}
