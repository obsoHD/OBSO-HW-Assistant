namespace Obso.HwAssistant.Drivers.Asrock;

/// <summary>Which register layout an ASRock SMBus lighting controller speaks, from its firmware major version.</summary>
public enum PolychromeVariant
{
    /// <summary>Unknown or absent firmware: never written to.</summary>
    Unknown,
    /// <summary>Firmware 1.x, "ASR RGB LED". Recognised but not driven (no zone map in the research).</summary>
    AsrLed,
    /// <summary>Firmware 2.x, Polychrome V1.</summary>
    V1,
    /// <summary>Firmware 3.x, Polychrome V2.</summary>
    V2,
}

/// <summary>
/// Register map and pure logic for ASRock's Polychrome SMBus lighting controller. No I/O here.
/// Facts (no code) come from OpenRGB's ASRock SMBus controllers; see docs/research/asrock-polychrome.md.
/// </summary>
public static class PolychromeProtocol
{
    /// <summary>The only address the controller has been seen at (OpenRGB probes nothing else).</summary>
    public const byte Address = 0x6A;

    // ---- Registers (same numbers in V1 and V2 unless noted) ------------------------------
    /// <summary>Firmware version: SMBus block read of exactly 2 bytes, major then minor.</summary>
    public const byte RegFirmwareVersion = 0x00;
    public const byte RegMode = 0x30;
    /// <summary>V1: zone select. V2: LED select.</summary>
    public const byte RegSelect = 0x31;
    /// <summary>V1: "set all" (0 = only the selected zone). V2: "additional LED count".</summary>
    public const byte RegSetAllOrLedCount = 0x32;
    /// <summary>
    /// Zone configuration: block read of 6 LED counts. Writable on V1 (ARGB size), which we never do:
    /// it changes the controller's stored configuration.
    /// </summary>
    public const byte RegZoneConfig = 0x33;
    /// <summary>V2 colour register: R, G, B. (V1 has no colour register; colours go to the mode's register.)</summary>
    public const byte RegV2Color = 0x34;
    /// <summary>ARGB colour order (GRB reversing). Stored setting: never written.</summary>
    public const byte RegArgbGrb = 0x35;

    /// <summary>Static mode: one colour per zone. The same value in V1 and V2.</summary>
    public const byte ModeStatic = 0x11;

    /// <summary>Zones the controller reports (indices 0–5). Index 5 is the addressable header.</summary>
    public const int ZoneCount = 6;
    public const int ZoneAddressable = 5;
    /// <summary>V2 LED-select value for the addressable header (the whole header takes one colour).</summary>
    public const byte V2AddressableSelect = 0x19;

    /// <summary>Firmware block read length.</summary>
    public const int VersionLength = 2;

    /// <summary>Registers this driver ever writes, per variant. Anything else (flash/config) is refused.</summary>
    public static bool IsWritable(PolychromeVariant variant, byte register) => variant switch
    {
        PolychromeVariant.V1 => register is RegMode or RegSelect or RegSetAllOrLedCount or ModeStatic,
        PolychromeVariant.V2 => register is RegMode or RegSelect or RegSetAllOrLedCount or RegV2Color,
        _ => false,
    };

    /// <summary>
    /// The variant for a firmware block read. <paramref name="count"/> is what the read returned;
    /// anything but exactly 2 bytes is <see cref="PolychromeVariant.Unknown"/>.
    /// </summary>
    public static PolychromeVariant VariantFor(int count, ReadOnlySpan<byte> version)
    {
        if (count != VersionLength || version.Length < VersionLength) return PolychromeVariant.Unknown;
        return version[0] switch
        {
            1 => PolychromeVariant.AsrLed,
            2 => PolychromeVariant.V1,
            3 => PolychromeVariant.V2,
            _ => PolychromeVariant.Unknown,
        };
    }

    /// <summary>Zone names. The onboard zones (2–4) are in a different order in V1 and V2.</summary>
    public static string ZoneName(PolychromeVariant variant, int zone) => (variant, zone) switch
    {
        (_, 0) => "RGB LED 1 header",
        (_, 1) => "RGB LED 2 header",
        (PolychromeVariant.V1, 2) => "PCH",
        (PolychromeVariant.V1, 3) => "IO cover",
        (PolychromeVariant.V1, 4) => "Audio",
        (PolychromeVariant.V2, 2) => "Audio",
        (PolychromeVariant.V2, 3) => "PCH",
        (PolychromeVariant.V2, 4) => "IO cover",
        (_, ZoneAddressable) => "Addressable header",
        _ => $"Zone {zone}",
    };

    /// <summary>
    /// V2 only: the first LED-select value for <paramref name="zone"/>. Like OpenRGB, LEDs of the
    /// present non-addressable zones are numbered one after another in zone order (zones reporting
    /// 0 LEDs take no numbers); the addressable header always uses <see cref="V2AddressableSelect"/>.
    /// </summary>
    public static int V2FirstLed(ReadOnlySpan<byte> zoneLeds, int zone)
    {
        if (zone == ZoneAddressable) return V2AddressableSelect;
        int index = 0;
        for (int z = 0; z < zone; z++) index += zoneLeds[z];
        return index;
    }

    /// <summary>
    /// Parses the "zones" parameter: space-separated zone indices 0–5, no repeats. Null if missing,
    /// empty or invalid. Bit n set = zone n may be lit.
    /// </summary>
    public static int? ZoneMask(string? text)
    {
        if (text is null) return null;
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > ZoneCount) return null;
        int mask = 0;
        foreach (var p in parts)
        {
            if (p.Length != 1 || p[0] is < '0' or > '5') return null;
            int bit = 1 << (p[0] - '0');
            if ((mask & bit) != 0) return null;
            mask |= bit;
        }
        return mask;
    }
}
