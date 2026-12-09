using Obso.HwAssistant.Drivers.Transport;

namespace Obso.HwAssistant.Drivers.Gpu;

/// <summary>
/// Gigabyte RGB Fusion GPU controllers (issue #30): fixed-length block writes with no register byte.
/// Different models put the controller at different addresses, so a device entry lists the candidate
/// addresses and they are probed in order; nothing outside that list is ever touched.
/// Every constant here and in the two Gigabyte drivers is listed with its source in
/// docs/research/signalrgb.md ("GPU: Gigabyte RTX 3060 Ti cards").
/// </summary>
internal static class GigabyteGpu
{
    internal const byte ProbeCommand = 0xAB;
    internal const byte ModeCommand = 0x88;
    internal const byte ColourCommand = 0x40;
    internal const int ProbeReplyLength = 4;
    internal const int MaxPacket = 8;

    /// <summary>Controller ids a valid probe reply carries in its second byte.</summary>
    internal static bool KnownController(byte id) => id is 0x10 or 0x11 or 0x12 or 0x14;

    /// <summary>
    /// Picks the controller address. With probing, every listed address is probed in order and the
    /// first whose reply is valid wins; there are no exceptions. An entry with probing off is only
    /// accepted when it lists exactly one address, so an unidentified write can never be a guess
    /// between several addresses.
    /// </summary>
    public static byte? Select(II2cBus bus, byte[] addresses, bool probe, Func<byte, int> packetLength)
    {
        if (!probe)
            return addresses.Length == 1 ? addresses[0] : null;

        Span<byte> packet = stackalloc byte[MaxPacket];
        Span<byte> reply = stackalloc byte[ProbeReplyLength];
        foreach (var address in addresses)
        {
            int length = packetLength(address);
            packet.Clear();
            packet[0] = ProbeCommand;
            if (!bus.WriteBlock(address, packet[..length])) continue;
            reply.Clear();
            if (bus.ReadBlock(address, reply) != ProbeReplyLength) continue;
            if (reply[0] == ProbeCommand && KnownController(reply[1])) return address;
        }
        return null;
    }
}
