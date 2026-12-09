using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Gpu;

/// <summary>
/// Gigabyte AORUS multi-zone GPU lighting (Master, Elite): one colour per zone, zone index in the
/// packet, always 8-byte packets. Up to 8 zones; 4 when the entry doesn't list them.
/// TODO: per-LED variants of these controllers are out of scope.
/// </summary>
public sealed class GigabyteMasterDriver(II2cHost? i2c) : IDeviceDriver
{
    internal const int PacketLength = 8;
    internal const int MaxZones = 8;
    internal const int DefaultZones = 4;
    internal const byte ModeStatic = 0x01;
    internal const byte ModeSpeed = 0x06;
    internal const byte Brightness = 0x63;
    internal const byte ModeFlags = 0x08;

    public string Protocol => "gpu-i2c-gigabyte-master";
    public string Name => "Gigabyte AORUS GPU (I²C)";

    public ILightingDevice? Open(DeviceEntry entry, DetectedDevice device)
    {
        if (GpuI2c.Addresses(entry) is not { } addresses || GpuI2c.Probe(entry) is not { } probe) return null;
        if (entry.Zones is { Count: > MaxZones }) return null;
        LightingZone[] zones = entry.Zones is { Count: > 0 } list
            ? [.. list.Select(z => new LightingZone(z.Name, 1))]
            : [.. Enumerable.Range(1, DefaultZones).Select(i => new LightingZone($"Zone {i}", 1))];

        var bus = GpuI2c.OpenBus(i2c, entry, device);
        if (bus is null) return null;
        try
        {
            if (GigabyteGpu.Select(bus, addresses, probe, static _ => PacketLength) is not { } address)
            { bus.Dispose(); return null; }
            var d = new Device(bus, address, $"{entry.Vendor} {entry.Product}", zones);
            if (!d.Init()) { bus.Dispose(); return null; }
            return d;
        }
        catch
        {
            bus.Dispose();
            throw;
        }
    }

    sealed class Device(II2cBus bus, byte address, string name, LightingZone[] zones)
        : I2cLightingDevice(bus, name, zones)
    {
        readonly byte[] _packet = new byte[PacketLength];
        readonly Rgb[] _staged = new Rgb[zones.Length];
        readonly Rgb[] _sent = new Rgb[zones.Length];
        readonly bool[] _hasSent = new bool[zones.Length];

        public bool Init()
        {
            for (int z = 0; z < _staged.Length; z++)
            {
                Array.Clear(_packet);
                _packet[0] = GigabyteGpu.ModeCommand;
                _packet[1] = ModeStatic;
                _packet[2] = ModeSpeed;
                _packet[3] = Brightness;
                _packet[4] = ModeFlags;
                // The mode packet numbers zones from 1 (SignalRGB and OpenRGB agree); the colour
                // packet below uses the 0-based index, as SignalRGB does. See docs/research/signalrgb.md.
                _packet[5] = (byte)(z + 1);
                if (!Bus.WriteBlock(address, _packet)) return false;
            }
            return true;
        }

        public override void SetZone(int zone, ReadOnlySpan<Rgb> leds)
        {
            if ((uint)zone >= (uint)_staged.Length || leds.IsEmpty) return;
            _staged[zone] = leds[0];
        }

        protected override bool FlushCore()
        {
            bool ok = true;
            for (int z = 0; z < _staged.Length; z++)
            {
                var c = _staged[z];
                if (_hasSent[z] && c == _sent[z]) continue;
                Array.Clear(_packet);
                _packet[0] = GigabyteGpu.ColourCommand;
                _packet[1] = c.R;
                _packet[2] = c.G;
                _packet[3] = c.B;
                _packet[4] = (byte)z;
                bool sent = Bus.WriteBlock(address, _packet);
                _hasSent[z] = sent;
                if (sent) _sent[z] = c;
                ok &= sent;
            }
            return ok;
        }
    }
}
