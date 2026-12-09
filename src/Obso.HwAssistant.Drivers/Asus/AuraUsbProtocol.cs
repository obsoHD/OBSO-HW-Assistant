using System.Text;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Asus;

/// <summary>What the controller reports about its outputs (reply to the 0xB0 configuration query).</summary>
/// <param name="ArgbHeaders">Addressable (5 V ARGB) headers, driven as channels 0..n-1.</param>
/// <param name="BoardLeds">LEDs on the board itself.</param>
/// <param name="RgbHeaders">12 V RGB headers. Each acts as one LED after the board LEDs.</param>
public readonly record struct AuraUsbConfig(int ArgbHeaders, int BoardLeds, int RgbHeaders)
{
    /// <summary>LEDs on the shared board channel: board LEDs, then one per 12 V header.</summary>
    public int BoardChannelLeds => BoardLeds + RgbHeaders;
}

/// <summary>
/// Byte order of one LED on the wire. Each field says which source component (0 = R, 1 = G, 2 = B)
/// goes into that wire position, e.g. GRB = (1, 0, 2).
/// </summary>
public readonly record struct ColorOrder(byte First, byte Second, byte Third)
{
    public static readonly ColorOrder Default = new(0, 1, 2);

    /// <summary>Parses a permutation of "RGB" such as "GRB" (case-insensitive).</summary>
    public static bool TryParse(string? text, out ColorOrder order)
    {
        order = Default;
        if (text is null) return false;
        var s = text.Trim();
        if (s.Length != 3) return false;
        Span<byte> idx = stackalloc byte[3];
        int seen = 0;
        for (int i = 0; i < 3; i++)
        {
            int c = char.ToUpperInvariant(s[i]) switch { 'R' => 0, 'G' => 1, 'B' => 2, _ => -1 };
            if (c < 0 || (seen & (1 << c)) != 0) return false;
            seen |= 1 << c;
            idx[i] = (byte)c;
        }
        order = new ColorOrder(idx[0], idx[1], idx[2]);
        return true;
    }

    static byte Pick(Rgb c, byte component) => component switch { 0 => c.R, 1 => c.G, _ => c.B };

    /// <summary>Writes one LED (3 bytes) in this order.</summary>
    public void Pack(Rgb c, Span<byte> dest)
    {
        dest[0] = Pick(c, First);
        dest[1] = Pick(c, Second);
        dest[2] = Pick(c, Third);
    }

    public override string ToString()
    {
        const string names = "RGB";
        return string.Concat(names[First], names[Second], names[Third]);
    }
}

/// <summary>
/// Packet builders and reply parsers for the ASUS Aura USB LED controller ("AULA", USB 0B05:1939 and
/// relatives). Pure functions over caller-owned buffers: nothing here allocates per frame.
/// <para>
/// Every report is 65 bytes. Byte 0 is the report id 0xEC, byte 1 the command. Replies are indexed
/// the same way: offsets below count from the report id byte (byte 0 = 0xEC, byte 1 = reply code),
/// because the HID layer hands us the input report with its id in front.
/// </para>
/// </summary>
public static class AuraUsbProtocol
{
    public const int ReportLength = 65;
    public const byte ReportId = 0xEC;

    // Commands (byte 1 of an output report)
    public const byte CommandFirmware = 0x82;
    public const byte CommandConfig = 0xB0;
    public const byte CommandDirectMode = 0x35;
    public const byte CommandDirectFrame = 0x40;
    public const byte CommandInit = 0x52;

    // Reply codes (byte 1 of an input report)
    public const byte ReplyFirmware = 0x02;
    public const byte ReplyConfig = 0x30;

    /// <summary>Firmware name: ASCII, bytes 2..17, NUL-padded, e.g. "AULA3-AR42-0222".</summary>
    public const int FirmwareOffset = 2;
    public const int FirmwareLength = 16;
    /// <summary>Every Aura USB LED controller firmware name starts with this.</summary>
    public const string FirmwarePrefix = "AULA";

    // Configuration table reply (byte indices including the report id byte)
    public const int ConfigArgbHeadersIndex = 6;
    public const int ConfigBoardLedsIndex = 31;
    public const int ConfigRgbHeadersIndex = 33;

    /// <summary>Direct frame header: id, command, channel(+apply), start, count. Colours follow.</summary>
    public const int FrameHeaderLength = 5;
    public const int MaxLedsPerPacket = (ReportLength - FrameHeaderLength) / 3; // 20
    /// <summary>Set on the channel byte of the last packet of a channel: latch the colours.</summary>
    public const byte ApplyFlag = 0x80;

    /// <summary>Board LEDs and 12 V headers share this direct channel.</summary>
    public const byte BoardChannel = 4;
    /// <summary>ARGB headers use channels 0..3, below the board channel.</summary>
    public const int MaxArgbHeaders = BoardChannel;
    public const int MaxLedsPerChannel = 120;

    static void Begin(Span<byte> report, byte command)
    {
        if (report.Length < ReportLength) throw new ArgumentException($"Reports are {ReportLength} bytes.", nameof(report));
        report[..ReportLength].Clear();
        report[0] = ReportId;
        report[1] = command;
    }

    /// <summary>EC 82: ask for the firmware name.</summary>
    public static void BuildFirmwareQuery(Span<byte> report) => Begin(report, CommandFirmware);

    /// <summary>EC B0: ask for the configuration table.</summary>
    public static void BuildConfigQuery(Span<byte> report) => Begin(report, CommandConfig);

    /// <summary>EC 52 53 00 01: setup sent once before switching channels to direct mode.</summary>
    public static void BuildInit(Span<byte> report)
    {
        Begin(report, CommandInit);
        report[2] = 0x53;
        report[3] = 0x00;
        report[4] = 0x01;
    }

    /// <summary>EC 35 ch 00 00 FF: put one channel in direct (software-driven) mode.</summary>
    public static void BuildDirectMode(Span<byte> report, byte channel)
    {
        Begin(report, CommandDirectMode);
        report[2] = channel;
        report[3] = 0x00;
        report[4] = 0x00;
        report[5] = 0xFF;
    }

    /// <summary>
    /// EC 40 ch[|80] start count RGB...: colours for up to <see cref="MaxLedsPerPacket"/> LEDs of one channel,
    /// starting at LED <paramref name="start"/>. <paramref name="apply"/> marks the channel's last packet.
    /// </summary>
    public static void BuildDirectFrame(Span<byte> report, byte channel, int start, ReadOnlySpan<Rgb> leds, bool apply, ColorOrder order)
    {
        if (leds.Length is < 1 or > MaxLedsPerPacket) throw new ArgumentOutOfRangeException(nameof(leds), $"1-{MaxLedsPerPacket} LEDs per packet.");
        if (start is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(start));
        Begin(report, CommandDirectFrame);
        report[2] = apply ? (byte)(channel | ApplyFlag) : channel;
        report[3] = (byte)start;
        report[4] = (byte)leds.Length;
        for (int i = 0; i < leds.Length; i++)
            order.Pack(leds[i], report.Slice(FrameHeaderLength + i * 3, 3));
    }

    /// <summary>The firmware name from a 0x82 reply, or null if this isn't one.</summary>
    public static string? ParseFirmware(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < FirmwareOffset + FirmwareLength || reply[0] != ReportId || reply[1] != ReplyFirmware) return null;
        var raw = reply.Slice(FirmwareOffset, FirmwareLength);
        int n = raw.IndexOf((byte)0);
        if (n < 0) n = raw.Length;
        raw = raw[..n];
        foreach (var b in raw)
            if (b is < 0x20 or > 0x7E) return null;
        return Encoding.ASCII.GetString(raw);
    }

    /// <summary>Header and LED counts from a 0xB0 reply, or null if this isn't one.</summary>
    public static AuraUsbConfig? ParseConfig(ReadOnlySpan<byte> reply)
    {
        if (reply.Length <= ConfigRgbHeadersIndex || reply[0] != ReportId || reply[1] != ReplyConfig) return null;
        return new AuraUsbConfig(reply[ConfigArgbHeadersIndex], reply[ConfigBoardLedsIndex], reply[ConfigRgbHeadersIndex]);
    }
}
