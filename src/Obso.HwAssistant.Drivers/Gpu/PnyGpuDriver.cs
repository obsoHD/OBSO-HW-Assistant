using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Gpu;

/// <summary>
/// PNY-style single-zone GPU lighting (also used by Gainward and Palit cards): SMBus byte writes to
/// one controller address on the card's I²C bus. Facts: docs/research/signalrgb.md.
/// </summary>
/// <remarks>
/// The card can fall back to its own lighting while it is in use (seen on a Gainward RTX 5080: control
/// read 0x01, and it ignored the black it already held). So the device checks the mode every
/// <see cref="ModeCheckInterval"/>, also while the lights are off, and takes the card back if needed.
/// </remarks>
public sealed class PnyGpuDriver(II2cHost? i2c, TimeProvider? time = null) : IDeviceDriver
{
    /// <summary>How often an open card is checked for having left direct mode.</summary>
    public static readonly TimeSpan ModeCheckInterval = TimeSpan.FromSeconds(5);

    internal const byte ControlDirect = 0x00;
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
            if (!EnterDirectMode(bus, address)) { bus.Dispose(); return null; }
        }
        catch
        {
            bus.Dispose();
            throw;
        }
        string zone = entry.Zones is [{ Name: { Length: > 0 } n }, ..] ? n : "Card";
        return new Device(bus, address, $"{entry.Vendor} {entry.Product}", [new LightingZone(zone, 1)], time ?? TimeProvider.System);
    }

    static bool EnterDirectMode(II2cBus bus, byte address) =>
        bus.WriteByte(address, RegControl, ControlDirect)
        && bus.WriteByte(address, RegMode, ModeDirect)
        && bus.WriteByte(address, RegBrightness, BrightnessFull);

    sealed class Device(II2cBus bus, byte address, string name, IReadOnlyList<LightingZone> zones, TimeProvider time)
        : I2cLightingDevice(bus, name, zones), IKeepAlive
    {
        Rgb _staged, _sent;
        bool _hasSent;
        long _checkedAt = time.GetTimestamp();

        /// <summary>The engine calls <see cref="I2cLightingDevice.Flush"/> this often while the lights are off, which runs the mode check.</summary>
        public TimeSpan KeepAliveInterval => ModeCheckInterval;

        public override void SetZone(int zone, ReadOnlySpan<Rgb> leds)
        {
            if (zone != 0 || leds.IsEmpty) return;
            _staged = leds[0];
        }

        protected override bool FlushCore()
        {
            if (time.GetElapsedTime(_checkedAt) >= ModeCheckInterval)
            {
                if (!HoldDirectMode()) return false; // checked again on the next flush
                _checkedAt = time.GetTimestamp();
            }
            if (_hasSent && _staged == _sent) return true;
            var c = _staged;
            bool ok = Bus.WriteByte(address, RegRed, c.R)
                && Bus.WriteByte(address, RegGreen, c.G)
                && Bus.WriteByte(address, RegBlue, c.B);
            _hasSent = ok;
            if (ok) _sent = c;
            return ok;
        }

        /// <summary>
        /// Takes the card back if it left direct mode, so the colour is sent again. Writes nothing while
        /// the mode still holds. False if the card didn't answer.
        /// </summary>
        bool HoldDirectMode()
        {
            int control = Bus.ReadByte(address, RegControl), mode = Bus.ReadByte(address, RegMode);
            if (control < 0 && mode < 0) return false;
            // A register that can't be read says nothing about the mode (Open accepts such a card too).
            if (control is < 0 or ControlDirect && mode is < 0 or ModeDirect) return true;
            _hasSent = false;
            return EnterDirectMode(Bus, address);
        }
    }
}
