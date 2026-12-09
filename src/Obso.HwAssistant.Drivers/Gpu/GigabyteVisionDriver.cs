using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Gpu;

/// <summary>
/// Gigabyte single-zone GPU lighting (Eagle, Gaming OC, Vision, …). Every packet has a fixed
/// length that depends on the controller address (8 bytes at 0x32 and 0x62, otherwise 4), padded
/// with zeros; no other length is ever sent.
/// </summary>
public sealed class GigabyteVisionDriver(II2cHost? i2c) : IDeviceDriver
{
    internal const byte ModeStatic = 0x01;
    internal const byte ModeSpeed = 0x05;
    internal const byte Brightness = 0x63;

    public string Protocol => "gpu-i2c-gigabyte-vision";
    public string Name => "Gigabyte RGB Fusion GPU (I²C)";

    internal static int PacketLength(byte address) => address is 0x32 or 0x62 ? 8 : 4;

    public ILightingDevice? Open(DeviceEntry entry, DetectedDevice device)
    {
        if (GpuI2c.Addresses(entry) is not { } addresses || GpuI2c.Probe(entry) is not { } probe) return null;
        var bus = GpuI2c.OpenBus(i2c, entry, device);
        if (bus is null) return null;
        try
        {
            if (GigabyteGpu.Select(bus, addresses, probe, PacketLength, static _ => false) is not { } address) { bus.Dispose(); return null; }
            var d = new Device(bus, address, PacketLength(address), $"{entry.Vendor} {entry.Product}",
                [new LightingZone(entry.Zones is [{ Name: { Length: > 0 } n }, ..] ? n : "Card", 1)]);
            if (!d.Init()) { bus.Dispose(); return null; }
            return d;
        }
        catch
        {
            bus.Dispose();
            throw;
        }
    }

    sealed class Device(II2cBus bus, byte address, int length, string name, IReadOnlyList<LightingZone> zones)
        : I2cLightingDevice(bus, name, zones)
    {
        readonly byte[] _packet = new byte[length];
        Rgb _staged, _sent;
        bool _hasSent;

        public bool Init()
        {
            Array.Clear(_packet);
            _packet[0] = GigabyteGpu.ModeCommand;
            _packet[1] = ModeStatic;
            _packet[2] = ModeSpeed;
            _packet[3] = Brightness;
            return Bus.WriteBlock(address, _packet);
        }

        public override void SetZone(int zone, ReadOnlySpan<Rgb> leds)
        {
            if (zone != 0 || leds.IsEmpty) return;
            _staged = leds[0];
        }

        protected override bool FlushCore()
        {
            if (_hasSent && _staged == _sent) return true;
            var c = _staged;
            Array.Clear(_packet);
            _packet[0] = GigabyteGpu.ColourCommand;
            _packet[1] = c.R;
            _packet[2] = c.G;
            _packet[3] = c.B;
            bool ok = Bus.WriteBlock(address, _packet);
            _hasSent = ok;
            if (ok) _sent = c;
            return ok;
        }
    }
}
