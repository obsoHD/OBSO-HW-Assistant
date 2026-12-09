namespace Obso.HwAssistant.Drivers.Razer;

/// <summary>
/// Packet building for Razer's HID feature-report protocol. Pure and allocation-free: every method
/// fills a caller-owned 91-byte buffer (report id 0 in byte 0).
/// </summary>
/// <remarks>
/// Layout: [1] status, [2] transaction id, [3..5] zero, [6] data size, [7] command class,
/// [8] command id, [9..88] arguments, [89] XOR of bytes 3..88, [90] zero.
/// </remarks>
public static class RazerProtocol
{
    /// <summary>Feature report length including the report id byte.</summary>
    public const int ReportLength = 91;
    /// <summary>Most argument bytes a packet can carry (bytes 9..88).</summary>
    public const int MaxArgs = 80;

    public const int StatusOffset = 1;
    public const int TransactionOffset = 2;
    public const int DataSizeOffset = 6;
    public const int ClassOffset = 7;
    public const int CommandOffset = 8;
    public const int ArgsOffset = 9;
    public const int ChecksumOffset = 89;

    public const byte StatusNew = 0x00;
    public const byte StatusBusy = 0x01;
    public const byte StatusOk = 0x02;
    public const byte StatusFailed = 0x03;
    public const byte StatusTimeout = 0x04;
    public const byte StatusNotSupported = 0x05;

    /// <summary>Transaction ids tried, in order, when identifying a device.</summary>
    public static ReadOnlySpan<byte> TransactionCandidates => [0x1F, 0x2F, 0x3F, 0x4F, 0x5F, 0x6F, 0x7F, 0x8F, 0x9F];

    /// <summary>First and last value of the BlackWidow V4's rolling lighting transaction id.</summary>
    public const byte RollingFirst = 0x80;
    public const byte RollingLast = 0x9F;

    // Effects for class 0x0F id 0x02 (third argument).
    public const byte EffectSpectrum = 0x03;
    public const byte EffectCustomFrame = 0x08;

    // Device modes for class 0x00 id 0x04 (first argument).
    public const byte DeviceModeHardware = 0x00;
    public const byte DeviceModeSoftware = 0x03;

    /// <summary>RGB triples one frame packet can carry: (80 args - 5 header args) / 3.</summary>
    public const int MaxLedsPerPacket = (MaxArgs - 5) / 3;

    /// <summary>XOR of bytes 3..88.</summary>
    public static byte Checksum(ReadOnlySpan<byte> report)
    {
        byte x = 0;
        for (int i = 3; i < ChecksumOffset; i++) x ^= report[i];
        return x;
    }

    /// <summary>Clears <paramref name="report"/> and writes a header. Call <see cref="Seal"/> after filling the arguments.</summary>
    public static Span<byte> Begin(Span<byte> report, byte transactionId, byte dataSize, byte commandClass, byte commandId)
    {
        if (report.Length < ReportLength) throw new ArgumentException("Report buffer too small.", nameof(report));
        report[..ReportLength].Clear();
        report[TransactionOffset] = transactionId;
        report[DataSizeOffset] = dataSize;
        report[ClassOffset] = commandClass;
        report[CommandOffset] = commandId;
        return report.Slice(ArgsOffset, MaxArgs);
    }

    /// <summary>Writes the checksum.</summary>
    public static void Seal(Span<byte> report) => report[ChecksumOffset] = Checksum(report);

    /// <summary>Serial number query (class 0x00 id 0x82); used to find the transaction id and to identify the device.</summary>
    public static void SerialQuery(Span<byte> report, byte transactionId)
    {
        Begin(report, transactionId, 0x16, 0x00, 0x82);
        Seal(report);
    }

    /// <summary>Device mode (class 0x00 id 0x04): <see cref="DeviceModeSoftware"/> or <see cref="DeviceModeHardware"/>.</summary>
    public static void DeviceMode(Span<byte> report, byte transactionId, byte mode)
    {
        var a = Begin(report, transactionId, 0x02, 0x00, 0x04);
        a[0] = mode;
        a[1] = 0x00;
        Seal(report);
    }

    /// <summary>
    /// Matrix effect (class 0x0F id 0x02), args: storage 0x00 (do not save to flash), LED 0x00 (all),
    /// effect, 0x00, 0x01 for custom frame.
    /// </summary>
    public static void Effect(Span<byte> report, byte transactionId, byte effect)
    {
        var a = Begin(report, transactionId, 0x06, 0x0F, 0x02);
        a[2] = effect;
        if (effect == EffectCustomFrame) a[4] = 0x01;
        Seal(report);
    }

    /// <summary>
    /// One custom-frame row (class 0x0F id 0x03): args 00 00 row 00 lastColumn, then
    /// <paramref name="rgb"/> (3 bytes per LED, columns 0..lastColumn).
    /// </summary>
    public static void FrameRow(Span<byte> report, byte transactionId, byte row, ReadOnlySpan<byte> rgb)
    {
        int leds = rgb.Length / 3;
        if (leds < 1 || leds > MaxLedsPerPacket || rgb.Length != leds * 3)
            throw new ArgumentException("Row must hold 1 to 25 RGB triples.", nameof(rgb));
        var a = Begin(report, transactionId, (byte)(leds * 3 + 5), 0x0F, 0x03);
        a[2] = row;
        a[4] = (byte)(leds - 1);
        rgb.CopyTo(a[5..]);
        Seal(report);
    }

    /// <summary>
    /// True if <paramref name="reply"/> is an "ok" answer to the command in <paramref name="request"/>
    /// (same transaction id, class and command).
    /// </summary>
    public static bool IsReplyTo(ReadOnlySpan<byte> reply, ReadOnlySpan<byte> request) =>
        reply.Length >= ReportLength &&
        reply[StatusOffset] == StatusOk &&
        reply[TransactionOffset] == request[TransactionOffset] &&
        reply[ClassOffset] == request[ClassOffset] &&
        reply[CommandOffset] == request[CommandOffset];
}
