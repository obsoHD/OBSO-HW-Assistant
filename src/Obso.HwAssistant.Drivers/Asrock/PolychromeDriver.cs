using Obso.HwAssistant.Drivers.Gpu;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using static Obso.HwAssistant.Drivers.Asrock.PolychromeProtocol;

namespace Obso.HwAssistant.Drivers.Asrock;

/// <summary>
/// ASRock Polychrome motherboard lighting over the board's SMBus ("asrock-polychrome"). Facts and the
/// safety plan: docs/research/asrock-polychrome.md.
/// <para>
/// Safety: only the address the entry names (and only 0x6A, the controller's known address); the
/// firmware version is read before anything is written and unknown firmware is refused; only the
/// mode, select and colour registers are ever written, never the zone configuration or colour-order
/// registers. Every zone is put in static mode and given one colour.
/// </para>
/// <para>
/// The app has no SMBus host yet, so <see cref="BuiltInDrivers"/> registers this driver with a null
/// host and <see cref="Open"/> returns null.
/// </para>
/// </summary>
public sealed class PolychromeDriver(ISmbusHost? smbus, TimeProvider? time = null) : IDeviceDriver
{
    public string Protocol => "asrock-polychrome";
    public string Name => "ASRock Polychrome (SMBus)";

    public ILightingDevice? Open(DeviceEntry entry, DetectedDevice device)
    {
        if (smbus is null || device.Id.Bus != Bus.Smbus || entry.Match.Board is null) return null;
        if (entry.Params is not { } p
            || !p.TryGetValue("smbusAddress", out var a) || !GpuI2c.TryParseAddress(a.Trim(), out var address)
            || address != PolychromeProtocol.Address
            || ZoneMask(p.GetValueOrDefault("zones")) is not { } mask)
            return null;

        var bus = smbus.OpenBoardSmbus();
        if (bus is null) return null;
        try
        {
            var dev = Identify(bus, address, mask, $"{entry.Vendor} {entry.Product}", time ?? TimeProvider.System);
            if (dev is null) bus.Dispose();
            return dev;
        }
        catch
        {
            bus.Dispose();
            throw;
        }
    }

    static PolychromeDevice? Identify(ISmbusBus bus, byte address, int mask, string name, TimeProvider time)
    {
        // 1. Identify: the firmware version must read back as exactly 2 bytes with a known major.
        Span<byte> buf = stackalloc byte[32];
        buf.Clear();
        var variant = VariantFor(bus.ReadBlockData(address, RegFirmwareVersion, buf), buf);
        if (variant is not (PolychromeVariant.V1 or PolychromeVariant.V2)) return null;

        // 2. Zone configuration: 6 LED counts. A zone reporting 0 LEDs isn't there.
        buf.Clear();
        if (bus.ReadBlockData(address, RegZoneConfig, buf) != ZoneCount) return null;
        var leds = buf[..ZoneCount].ToArray();

        var zones = new List<int>();
        for (int z = 0; z < ZoneCount; z++)
        {
            if ((mask & (1 << z)) == 0 || leds[z] == 0) continue;
            // V2 numbers onboard LEDs in one sequence below the addressable header's select value.
            if (variant == PolychromeVariant.V2 && z != ZoneAddressable && V2FirstLed(leds, z) + leds[z] > V2AddressableSelect) continue;
            zones.Add(z);
        }
        if (zones.Count == 0) return null;

        var dev = new PolychromeDevice(bus, address, variant, name, zones.ToArray(), leds, time);
        return dev.EnterStatic() ? dev : null;
    }
}

/// <summary>An opened Polychrome controller. Each zone is one colour.</summary>
internal sealed class PolychromeDevice : I2cLightingDevice
{
    /// <summary>
    /// Shortest gap between colour updates on V1. Colours are written only when they change and at
    /// most this often.
    /// </summary>
    public static readonly TimeSpan MinWriteIntervalV1 = TimeSpan.FromMilliseconds(100);
    /// <summary>
    /// Shortest gap between colour updates on V2, which OpenRGB marks as saving its state on every
    /// update: a slow rate limits wear until we know what the save stores.
    /// </summary>
    public static readonly TimeSpan MinWriteIntervalV2 = TimeSpan.FromSeconds(1);

    readonly ISmbusBus _bus;
    readonly byte _address;
    readonly PolychromeVariant _variant;
    readonly int[] _zoneIds;
    readonly byte[] _zoneLeds;
    readonly Rgb[] _staged, _sent;
    readonly bool[] _hasSent;
    readonly byte[] _one = new byte[1];
    readonly byte[] _rgb = new byte[3];
    readonly TimeProvider _time;
    readonly long _minTicks;
    long _lastWrite;
    bool _wrote;

    public PolychromeDevice(ISmbusBus bus, byte address, PolychromeVariant variant, string name, int[] zoneIds, byte[] zoneLeds, TimeProvider time)
        : base(bus, name, BuildZones(variant, zoneIds), DeviceKind.Motherboard, "the lighting controller stopped answering on the SMBus.")
    {
        _bus = bus;
        _address = address;
        _variant = variant;
        _zoneIds = zoneIds;
        _zoneLeds = zoneLeds;
        _staged = new Rgb[zoneIds.Length];
        _sent = new Rgb[zoneIds.Length];
        _hasSent = new bool[zoneIds.Length];
        _time = time;
        WriteInterval = variant == PolychromeVariant.V2 ? MinWriteIntervalV2 : MinWriteIntervalV1;
        _minTicks = (long)(WriteInterval.TotalSeconds * time.TimestampFrequency);
    }

    public PolychromeVariant Variant => _variant;
    /// <summary>Shortest gap between colour updates for this controller's variant.</summary>
    public TimeSpan WriteInterval { get; }

    static LightingZone[] BuildZones(PolychromeVariant variant, int[] ids)
    {
        var z = new LightingZone[ids.Length];
        for (int i = 0; i < ids.Length; i++) z[i] = new LightingZone(ZoneName(variant, ids[i]), 1);
        return z;
    }

    /// <summary>Puts the lit zones in static mode. False if any write failed.</summary>
    internal bool EnterStatic()
    {
        if (_variant == PolychromeVariant.V2)
            // V2 has one mode for the whole controller; the zero-length LED-count write follows it as in OpenRGB.
            return Write(RegMode, ModeStatic) && Write(RegSetAllOrLedCount, ReadOnlySpan<byte>.Empty);
        foreach (int z in _zoneIds)
            if (!Write(RegSetAllOrLedCount, 0x00) || !Write(RegSelect, (byte)z) || !Write(RegMode, ModeStatic)) return false;
        return true;
    }

    public override void SetZone(int zone, ReadOnlySpan<Rgb> leds)
    {
        if ((uint)zone >= (uint)_staged.Length || leds.IsEmpty) return;
        _staged[zone] = leds[0];
    }

    protected override bool FlushCore()
    {
        bool changed = false, black = true;
        for (int i = 0; i < _staged.Length; i++)
        {
            var c = _staged[i];
            if (!_hasSent[i] || c != _sent[i]) changed = true;
            if (c.R != 0 || c.G != 0 || c.B != 0) black = false;
        }
        if (!changed) return true;
        long now = _time.GetTimestamp();
        // Held back frames are sent on a later Flush. An all-black frame is never held back: the
        // engine sends a single one when lighting pauses, and the board must go dark.
        if (!black && _wrote && now - _lastWrite < _minTicks) return true;
        _lastWrite = now;
        _wrote = true;

        bool ok = true;
        for (int i = 0; i < _staged.Length; i++)
        {
            if (_hasSent[i] && _staged[i] == _sent[i]) continue;
            var c = _staged[i];
            if (WriteColour(_zoneIds[i], c)) { _sent[i] = c; _hasSent[i] = true; }
            else { _hasSent[i] = false; ok = false; }
        }
        return ok;
    }

    bool WriteColour(int zone, Rgb c)
    {
        _rgb[0] = c.R;
        _rgb[1] = c.G;
        _rgb[2] = c.B;
        if (_variant == PolychromeVariant.V1)
            // V1: select the zone, then the colour goes to the register numbered like the zone's mode.
            return Write(RegSelect, (byte)zone) && Write(ModeStatic, _rgb);

        // V2: select each LED of the zone, then write its colour.
        int first = V2FirstLed(_zoneLeds, zone);
        int count = zone == ZoneAddressable ? 1 : _zoneLeds[zone];
        for (int led = 0; led < count; led++)
            if (!Write(RegSelect, (byte)(first + led)) || !Write(RegV2Color, _rgb)) return false;
        return true;
    }

    bool Write(byte register, byte value)
    {
        _one[0] = value;
        return Write(register, _one);
    }

    bool Write(byte register, ReadOnlySpan<byte> data)
    {
        // Last line of defence: configuration and colour-order registers are stored settings.
        if (!IsWritable(_variant, register))
            throw new InvalidOperationException($"Refusing to write Polychrome register 0x{register:X2}.");
        return _bus.WriteBlockData(_address, register, data);
    }
}
