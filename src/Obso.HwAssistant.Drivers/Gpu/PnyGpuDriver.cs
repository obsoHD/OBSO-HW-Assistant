using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Gpu;

/// <summary>
/// PNY-style single-zone GPU lighting (also used by Gainward and Palit cards): SMBus byte writes to
/// one controller address on the card's I²C bus. Facts: docs/research/signalrgb.md.
/// </summary>
public sealed class PnyGpuDriver(II2cHost? i2c) : IDeviceDriver
{
    internal const byte RegControl = 0xE0;
    internal const byte RegMode = 0x60;
    internal const byte RegRed = 0x6C;
    internal const byte RegGreen = 0x6D;
    internal const byte RegBlue = 0x6E;
    internal const byte RegBrightness = 0x6F;
    internal const byte ModeDirect = 0x01;
    internal const byte BrightnessFull = 0x64;

    public string Protocol => "gpu-i2c-pny";
    public string Name => "PNY / Gainward GPU (I²C)";

    public ILightingDevice? Open(DeviceEntry entry, DetectedDevice device)
    {
        if (GpuI2c.Address(entry) is not { } address) return null;
        var bus = GpuI2c.OpenBus(i2c, entry, device);
        if (bus is null) return null;
        try
        {
            // Identify before writing anything: the controller must answer a register read.
            if (bus.ReadByte(address, RegControl) < 0 && bus.ReadByte(address, RegMode) < 0) { bus.Dispose(); return null; }
            if (!bus.WriteByte(address, RegControl, 0x00)
                || !bus.WriteByte(address, RegMode, ModeDirect)
                || !bus.WriteByte(address, RegBrightness, BrightnessFull))
            { bus.Dispose(); return null; }
        }
        catch
        {
            bus.Dispose();
            throw;
        }
        string zone = entry.Zones is [{ Name: { Length: > 0 } n }, ..] ? n : "Card";
        return new Device(bus, address, $"{entry.Vendor} {entry.Product}", [new LightingZone(zone, 1)]);
    }

    sealed class Device(II2cBus bus, byte address, string name, IReadOnlyList<LightingZone> zones)
        : I2cLightingDevice(bus, name, zones)
    {
        Rgb _staged, _sent;
        bool _hasSent;

        public override void SetZone(int zone, ReadOnlySpan<Rgb> leds)
        {
            if (zone != 0 || leds.IsEmpty) return;
            _staged = leds[0];
        }

        protected override bool FlushCore()
        {
            if (_hasSent && _staged == _sent) return true;
            var c = _staged;
            bool ok = Bus.WriteByte(address, RegRed, c.R)
                && Bus.WriteByte(address, RegGreen, c.G)
                && Bus.WriteByte(address, RegBlue, c.B);
            _hasSent = ok;
            if (ok) _sent = c;
            return ok;
        }
    }
}
