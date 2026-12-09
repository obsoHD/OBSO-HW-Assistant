using System.Buffers.Binary;

namespace Obso.HwAssistant.Drivers.Corsair;

/// <summary>A device plugged into a LINK hub port, as listed by the hub.</summary>
/// <param name="Channel">Position in the hub's child list; also the channel id used for fan speeds.</param>
/// <param name="Type">Device type byte (see <see cref="BragiProtocol.LedsForType"/>).</param>
/// <param name="Model">Model/variant byte within the type.</param>
public readonly record struct BragiChild(int Channel, byte Type, byte Model);

/// <summary>
/// Pure packet builders and parsers for Corsair's "Bragi" protocol as spoken by the iCUE LINK
/// System Hub. No I/O here, so every byte layout can be unit-tested.
/// <para>
/// Report layout (byte 0 is the HID report id, always 0): <c>00 00 &lt;device id&gt; &lt;command&gt; &lt;args…&gt;</c>.
/// Every request is answered by one input report: <c>00 ?? ?? &lt;command echo&gt; &lt;status&gt; &lt;data…&gt;</c>.
/// </para>
/// Facts come from docs/research/signalrgb.md. Offsets marked "verify on hardware" are our best
/// reading of the research and have not been checked against a real hub yet.
/// </summary>
public static class BragiProtocol
{
    // ---- Identity -------------------------------------------------------------------------
    public const ushort VendorId = 0x1B1C;
    public const ushort LinkHubProductId = 0x0C3F;
    public const ushort UsagePage = 0xFF42;
    public const ushort Usage = 0x01;
    public const int DefaultInterface = 0;
    /// <summary>The hub itself answers on device id 0x01.</summary>
    public const byte DefaultDeviceId = 0x01;
    /// <summary>Smallest report we can work with (the hub reports 512 + report id).</summary>
    public const int MinReportLength = 64;

    // ---- Commands -------------------------------------------------------------------------
    public const byte CmdSetProperty = 0x01;
    public const byte CmdGetProperty = 0x02;
    public const byte CmdCloseHandle = 0x05;
    public const byte CmdWriteEndpoint = 0x06;
    /// <summary>Continuation of a write that didn't fit in one report.</summary>
    public const byte CmdStreamEndpoint = 0x07;
    public const byte CmdReadEndpoint = 0x08;
    public const byte CmdCheckHandle = 0x09;
    public const byte CmdOpenEndpoint = 0x0D;
    public const byte CmdPing = 0x12;

    // ---- Properties -----------------------------------------------------------------------
    public const byte PropMode = 0x03;
    public const int ModeHardware = 1;
    public const int ModeSoftware = 2;

    // ---- Handles (slots the hub keeps an endpoint open on) ----------------------------------
    public const byte HandleLighting = 0;
    public const byte HandleBackground = 1;
    public const byte HandleAuxiliary = 2;

    // ---- Endpoints ------------------------------------------------------------------------
    public const byte EndpointFanRpm = 0x17;
    public const byte EndpointFanSpeeds = 0x18;
    public const byte EndpointAdapterLeds = 0x20;
    public const byte EndpointTemperatures = 0x21;
    public const byte EndpointLighting = 0x22;
    public const byte EndpointChildren = 0x36;

    // ---- Data types (2 bytes, little-endian, at the start of every endpoint write) ---------
    public const ushort DataTypeLighting = 0x0012;
    /// <summary>Fixed fan speed writes; the same value in SignalRGB and OpenRGB. Not sent yet (see <see cref="FanSpeedPayload"/>).</summary>
    public const ushort DataTypeFanSpeeds = 0x0007;

    // ---- Request layout -------------------------------------------------------------------
    public const int ReportIdOffset = 0;
    public const int DeviceIdOffset = 2;
    public const int CommandOffset = 3;
    /// <summary>First argument byte (property id, handle, …).</summary>
    public const int ArgsOffset = 4;

    /// <summary>
    /// OR-ed into the device id byte of the first packet of a lighting frame. SignalRGB's LINK hub
    /// plugin does this; OpenRGB's controller sends the plain device id (docs/research/signalrgb.md,
    /// "Corsair iCUE LINK System Hub"). TODO verify on hardware (#23): whether the flag is needed.
    /// </summary>
    public const byte LightingDeviceFlag = 0x08;
    /// <summary>
    /// Continuation packets of a lighting frame carry the plain device id: both SignalRGB and OpenRGB
    /// send them without <see cref="LightingDeviceFlag"/> (docs/research/signalrgb.md).
    /// </summary>
    public const bool LightingFlagOnContinuation = false;

    /// <summary>Write endpoint: <c>06 &lt;handle&gt; &lt;length u32 LE&gt; &lt;data type u16 LE&gt; &lt;data…&gt;</c>.</summary>
    public const int WriteHandleOffset = ArgsOffset;
    public const int WriteLengthOffset = ArgsOffset + 1;
    public const int WriteDataTypeOffset = WriteLengthOffset + 4;
    public const int WriteDataOffset = WriteDataTypeOffset + 2;
    /// <summary>
    /// The length field counts the 2 data type bytes plus the data: SignalRGB and OpenRGB both add
    /// the data type to the length (docs/research/signalrgb.md).
    /// </summary>
    public const int WriteLengthIncludesDataType = 2;

    /// <summary>Stream endpoint (continuation): <c>07 &lt;handle&gt; &lt;data…&gt;</c>.</summary>
    public const int StreamDataOffset = ArgsOffset + 1;

    /// <summary>Close handle takes a sub-command byte (0x01) before the handle (SignalRGB and OpenRGB agree).</summary>
    public const byte CloseHandleSubcommand = 0x01;

    // ---- Reply layout ---------------------------------------------------------------------
    // Offsets count from the report id byte. The read-only probe of our hub (docs/research/probe-our-rig.md)
    // shows its collection uses unnumbered reports and 513-byte input/output reports: 512 bytes plus the
    // report id byte, which our HID buffers always include at index 0. SignalRGB reads 513 bytes with the
    // id at index 0 and finds the status at 4, the data type at 5–6 and the payload from 7; OpenRGB reads
    // 512 bytes with the id stripped (hidapi drops report id 0) and finds the data type at 4 and the
    // payload from 6, i.e. the same positions. So status, data type and payload are at 4, 5 and 7.
    // TODO verify on hardware (#23): the command echo position (no source checks an echo; 3 mirrors
    // the request's command byte) and the continuation payload offset (4, as SignalRGB reads it). A wrong guess fails safely
    // (the hub doesn't open); the entry stays "planned" until a live test.
    public const int ReplyCommandOffset = 3;
    public const int ReplyStatusOffset = 4;
    public const byte StatusOk = 0x00;
    /// <summary>First read of an endpoint: data type (u16 LE) then payload.</summary>
    public const int ReplyDataTypeOffset = 5;
    public const int ReplyPayloadOffset = 7;
    /// <summary>
    /// Further reads of a long endpoint: payload from byte 4, as SignalRGB (the only source) reads it:
    /// it drops the first 4 bytes of a second read. That is where a first read has its status byte,
    /// so follow-up reads carry no status and the driver doesn't check one (neither SignalRGB nor
    /// OpenRGB does). TODO verify on hardware (#23).
    /// </summary>
    public const int ReplyContinuationPayloadOffset = 4;

    // ---- Child list (endpoint 0x36) payload ------------------------------------------------
    // Per channel an 8-byte record [?, ?, type, model, ?, ?, ?, idLength] followed by idLength bytes of
    // device id (a serial; we skip it); idLength 0 = empty port. Confirmed by OpenRGB's LINK controller.
    // TODO verify on hardware (#23): the header. OpenRGB has the records straight after <count>; we
    // expect <count> <reserved>. See docs/research/signalrgb.md, "Reply layout".
    public const int ChildCountOffset = 0;
    public const int ChildEntriesOffset = 2;
    public const int ChildRecordLength = 8;
    public const int ChildTypeOffset = 2;
    public const int ChildModelOffset = 3;
    public const int ChildIdLengthOffset = 7;

    // ---- Child device types ---------------------------------------------------------------
    public const byte TypeQxFan = 0x01;
    public const byte TypeLxFan = 0x02;
    /// <summary>
    /// RX RGB MAX (OpenRGB's device table). TODO verify on hardware (#23): OpenRGB lists the plain
    /// RX RGB as type 0x0F (8 LEDs), which we don't know yet, so it would be skipped.
    /// </summary>
    public const byte TypeRxFan = 0x03;
    public const byte TypeLsAdapter = 0x05;

    /// <summary>LEDs on a child of this type; 0 for types we don't light (or whose count comes from elsewhere, like the LS adapter).</summary>
    public static int LedsForType(byte type) => type switch
    {
        TypeQxFan => 34,
        TypeLxFan => 18,
        TypeRxFan => 8,
        _ => 0,
    };

    public static bool IsFan(byte type) => type is TypeQxFan or TypeLxFan or TypeRxFan;

    /// <summary>
    /// True for the child types we know (fans and the LS adapter). Anything else, a pump or AIO
    /// included, makes the app refuse the hub (see <see cref="LinkHubDevice"/>).
    /// </summary>
    public static bool IsKnownType(byte type) => NameForType(type) is not null;

    /// <summary>Base name for a child type, or null for types we don't know.</summary>
    public static string? NameForType(byte type) => type switch
    {
        TypeQxFan => "QX fan",
        TypeLxFan => "LX fan",
        TypeRxFan => "RX fan",
        TypeLsAdapter => "LS adapter",
        _ => null,
    };

    // ---- Builders -------------------------------------------------------------------------

    /// <summary>Clears the report and writes the header. Returns the offset of the first argument.</summary>
    public static int Begin(Span<byte> report, byte deviceId, byte command)
    {
        report.Clear();
        report[ReportIdOffset] = 0;
        report[DeviceIdOffset] = deviceId;
        report[CommandOffset] = command;
        return ArgsOffset;
    }

    public static void Ping(Span<byte> report, byte deviceId) => Begin(report, deviceId, CmdPing);

    public static void GetProperty(Span<byte> report, byte deviceId, byte property)
    {
        int o = Begin(report, deviceId, CmdGetProperty);
        report[o] = property;
        report[o + 1] = 0x00;
    }

    /// <summary>Set property: <c>01 &lt;property&gt; 00 &lt;value as 3 bytes LE&gt;</c>.</summary>
    public static void SetProperty(Span<byte> report, byte deviceId, byte property, int value)
    {
        int o = Begin(report, deviceId, CmdSetProperty);
        report[o] = property;
        report[o + 1] = 0x00;
        report[o + 2] = (byte)value;
        report[o + 3] = (byte)(value >> 8);
        report[o + 4] = (byte)(value >> 16);
    }

    public static void OpenEndpoint(Span<byte> report, byte deviceId, byte handle, byte endpoint)
    {
        int o = Begin(report, deviceId, CmdOpenEndpoint);
        report[o] = handle;
        report[o + 1] = endpoint;
    }

    public static void CloseHandle(Span<byte> report, byte deviceId, byte handle)
    {
        int o = Begin(report, deviceId, CmdCloseHandle);
        report[o] = CloseHandleSubcommand;
        report[o + 1] = handle;
    }

    public static void ReadEndpoint(Span<byte> report, byte deviceId, byte handle)
    {
        int o = Begin(report, deviceId, CmdReadEndpoint);
        report[o] = handle;
    }

    /// <summary>
    /// First packet of an endpoint write. <paramref name="data"/> is the whole payload (without the
    /// data type); as much as fits is copied. Returns the number of data bytes consumed.
    /// </summary>
    public static int WriteFirst(Span<byte> report, byte deviceId, byte handle, ushort dataType, ReadOnlySpan<byte> data)
    {
        Begin(report, deviceId, CmdWriteEndpoint);
        report[WriteHandleOffset] = handle;
        BinaryPrimitives.WriteUInt32LittleEndian(report[WriteLengthOffset..], (uint)(data.Length + WriteLengthIncludesDataType));
        BinaryPrimitives.WriteUInt16LittleEndian(report[WriteDataTypeOffset..], dataType);
        int n = Math.Min(data.Length, report.Length - WriteDataOffset);
        data[..n].CopyTo(report[WriteDataOffset..]);
        return n;
    }

    /// <summary>Continuation packet: copies as much of <paramref name="rest"/> as fits. Returns bytes consumed.</summary>
    public static int WriteContinuation(Span<byte> report, byte deviceId, byte handle, ReadOnlySpan<byte> rest)
    {
        Begin(report, deviceId, CmdStreamEndpoint);
        report[ArgsOffset] = handle;
        int n = Math.Min(rest.Length, report.Length - StreamDataOffset);
        rest[..n].CopyTo(report[StreamDataOffset..]);
        return n;
    }

    /// <summary>Device id byte used for lighting packets.</summary>
    public static byte LightingDeviceId(byte deviceId, bool first) =>
        first || LightingFlagOnContinuation ? (byte)(deviceId | LightingDeviceFlag) : deviceId;

    /// <summary>How many reports a write of <paramref name="dataLength"/> bytes takes.</summary>
    public static int PacketCount(int dataLength, int reportLength)
    {
        int first = reportLength - WriteDataOffset;
        if (dataLength <= first) return 1;
        int cont = reportLength - StreamDataOffset;
        return 1 + (dataLength - first + cont - 1) / cont;
    }

    /// <summary>
    /// Fixed-duty payload for endpoint 0x18: <c>&lt;count&gt;</c> then per fan
    /// <c>&lt;channel&gt; 00 &lt;percent&gt; 00</c> (we read the last two as a u16 LE percent). Returns its
    /// length. The same bytes as SignalRGB's plugin sends, but never tested by us.
    /// Not used yet: <see cref="LinkHubDevice.SetDuty"/> refuses until #23 verifies fan speed writes.
    /// </summary>
    internal static int FanSpeedPayload(Span<byte> payload, ReadOnlySpan<byte> channels, ReadOnlySpan<byte> percents)
    {
        const int record = 4;
        int need = 1 + channels.Length * record;
        if (payload.Length < need || percents.Length < channels.Length) throw new ArgumentException("Fan speed payload buffer too small.");
        payload[..need].Clear();
        payload[0] = (byte)channels.Length;
        for (int i = 0; i < channels.Length; i++)
        {
            int o = 1 + i * record;
            payload[o] = channels[i];
            payload[o + 1] = 0x00;
            BinaryPrimitives.WriteUInt16LittleEndian(payload[(o + 2)..], percents[i]);
        }
        return need;
    }

    // ---- Parsers --------------------------------------------------------------------------

    /// <summary>True if <paramref name="reply"/> answers <paramref name="command"/> with status OK.</summary>
    public static bool IsOk(ReadOnlySpan<byte> reply, byte command) =>
        reply.Length > ReplyStatusOffset && reply[ReplyCommandOffset] == command && reply[ReplyStatusOffset] == StatusOk;

    /// <summary>
    /// Parses the child list. Returns false if the payload ends mid-list (the hub sends the rest in a
    /// second read). Empty ports are skipped. Device ids (serials) are never kept.
    /// </summary>
    public static bool TryParseChildren(ReadOnlySpan<byte> payload, List<BragiChild> into)
    {
        into.Clear();
        if (payload.Length <= ChildCountOffset) return false;
        int count = payload[ChildCountOffset];
        int p = ChildEntriesOffset;
        for (int channel = 0; channel < count; channel++)
        {
            if (p + ChildRecordLength > payload.Length) return false;
            var rec = payload.Slice(p, ChildRecordLength);
            int idLength = rec[ChildIdLengthOffset];
            p += ChildRecordLength;
            if (idLength == 0) continue; // empty port
            if (p + idLength > payload.Length) return false;
            p += idLength;
            into.Add(new BragiChild(channel, rec[ChildTypeOffset], rec[ChildModelOffset]));
        }
        return true;
    }

    /// <summary>
    /// Parses the readings of endpoints 0x17 (RPM) and 0x21 (temperature, 0.1 °C):
    /// <c>&lt;count&gt;</c> then per channel <c>&lt;status&gt; &lt;value i16 LE&gt;</c>, status 0 = valid.
    /// Invalid channels get <see cref="int.MinValue"/>. Returns the number of channels written.
    /// Count and 3-byte records with the value in bytes 1–2 match SignalRGB's plugin.
    /// TODO verify on hardware (#23): that a non-zero first byte means "no reading".
    /// </summary>
    public static int ParseReadings(ReadOnlySpan<byte> payload, Span<int> values)
    {
        const int record = 3;
        if (payload.Length < 1) return 0;
        int count = Math.Min(payload[0], (payload.Length - 1) / record);
        count = Math.Min(count, values.Length);
        for (int i = 0; i < count; i++)
        {
            int o = 1 + i * record;
            values[i] = payload[o] == 0 ? BinaryPrimitives.ReadInt16LittleEndian(payload[(o + 1)..]) : int.MinValue;
        }
        return count;
    }

    /// <summary>
    /// Parses endpoint 0x20 (LEDs on 3-pin adapter sections): <c>&lt;count&gt;</c> then per section
    /// <c>&lt;LED count u16 LE&gt;</c>. Unconfirmed: SignalRGB reads this endpoint differently (it looks
    /// for "sections, 0, LED count" groups). TODO verify on hardware (#23): layout, and how sections map to adapters
    /// when there's more than one LS adapter (we split them evenly in child order).
    /// </summary>
    public static void ParseAdapterSections(ReadOnlySpan<byte> payload, List<int> sections)
    {
        sections.Clear();
        if (payload.Length < 1) return;
        int count = Math.Min(payload[0], (payload.Length - 1) / 2);
        for (int i = 0; i < count; i++)
            sections.Add(BinaryPrimitives.ReadUInt16LittleEndian(payload[(1 + i * 2)..]));
    }
}
