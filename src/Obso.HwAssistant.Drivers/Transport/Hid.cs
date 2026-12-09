namespace Obso.HwAssistant.Drivers.Transport;

/// <summary>An open HID endpoint. Buffers include the report id as byte 0.</summary>
public interface IHidDevice : IDisposable
{
    int OutputReportLength { get; }
    int InputReportLength { get; }
    int FeatureReportLength { get; }
    /// <summary>Sends an output report (interrupt/control OUT).</summary>
    void Write(ReadOnlySpan<byte> report);
    /// <summary>Reads one input report; returns bytes read, 0 on timeout.</summary>
    int Read(Span<byte> report, int timeoutMs);
    void SetFeature(ReadOnlySpan<byte> report);
    /// <summary>Fills <paramref name="report"/> (byte 0 = report id to ask for).</summary>
    void GetFeature(Span<byte> report);
}

/// <summary>One HID top-level collection of a USB device.</summary>
/// <param name="Interface">USB interface number (the "MI_xx" part of the path), or -1 if the device has one interface.</param>
public sealed record HidEndpoint(ushort VendorId, ushort ProductId, int Interface, ushort UsagePage, ushort Usage, string Path);

/// <summary>Finds and opens HID endpoints. The real one uses HidSharp; tests use a fake.</summary>
public interface IHidHost
{
    IReadOnlyList<HidEndpoint> Find(ushort vendorId, ushort productId);
    IHidDevice Open(HidEndpoint endpoint);
}

/// <summary>
/// Facts about one HID endpoint that Windows already holds (lengths from the HID class driver's
/// parsed descriptor). Reading them sends nothing to the device.
/// </summary>
/// <param name="Usages">Usage of every top-level collection, as (page &lt;&lt; 16) | usage.</param>
/// <param name="InputReportIds">Report ids of input reports; a single 0 means the device doesn't number its reports.</param>
/// <param name="MaxInputReportLength">Longest input report in bytes, including the report id byte (Windows always counts it).</param>
public sealed record HidEndpointDetails(
    HidEndpoint Endpoint,
    int MaxInputReportLength,
    int MaxOutputReportLength,
    int MaxFeatureReportLength,
    IReadOnlyList<uint> Usages,
    IReadOnlyList<byte> InputReportIds,
    IReadOnlyList<byte> OutputReportIds,
    IReadOnlyList<byte> FeatureReportIds,
    string? Problem = null);

/// <summary>Enumerates HID endpoints without opening them. Used by the read-only hardware probe.</summary>
public interface IHidInspector
{
    IReadOnlyList<HidEndpointDetails> Describe(ushort vendorId, ushort productId);
}
