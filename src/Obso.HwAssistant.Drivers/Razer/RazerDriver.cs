using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Drivers.Razer;

/// <summary>
/// The "razer-hid" protocol: Razer keyboards and mice driven with 91-byte feature reports.
/// </summary>
/// <remarks>
/// Device entry parameters:
/// <list type="bullet">
/// <item><c>interface</c>: USB interface of the control endpoint (default 3).</item>
/// <item><c>rows</c>, <c>rowLength</c>: LED matrix size (keyboards). Without them the device is one
/// row whose length is the sum of the entry's zones (mice).</item>
/// <item><c>transactionId</c>: "rolling" for models that want a 0x80..0x9F counter on lighting packets.</item>
/// <item><c>resetDeviceMode</c>: "true" to put the device in hardware mode when it is opened. Software
/// mode is never used: in it the device leaves its buttons and wheel to Razer's own software (#75).</item>
/// </list>
/// The whole matrix is exposed as a single zone, row-major. A keyboard's zone is called
/// "Keys and underglow" (for the BlackWidow V4: 7 x 23 = 161 LEDs, some positions unused).
/// </remarks>
public sealed class RazerDriver : IDeviceDriver
{
    public const string ProtocolId = "razer-hid";
    const int DefaultInterface = 3;

    readonly IHidHost _hid;
    readonly Action<int> _sleep;

    public RazerDriver(IHidHost hid) : this(hid, Thread.Sleep) { }

    /// <summary>For tests: <paramref name="sleep"/> replaces the wait between a command and its reply.</summary>
    internal RazerDriver(IHidHost hid, Action<int> sleep)
    {
        _hid = hid;
        _sleep = sleep;
    }

    public string Protocol => ProtocolId;
    public string Name => "Razer (HID)";

    public ILightingDevice? Open(DeviceEntry entry, DetectedDevice device)
    {
        if (device.Id.Bus != Bus.Usb) return null;
        var layout = Layout(entry);
        if (layout is null) return null;
        foreach (var endpoint in Candidates(entry, _hid.Find(device.Id.VendorId, device.Id.ProductId)))
        {
            IHidDevice hid;
            try { hid = _hid.Open(endpoint); }
            catch (Exception) { continue; }
            var opened = RazerDevice.Open(hid, layout, _sleep);
            if (opened is not null) return opened;
        }
        return null;
    }

    /// <summary>
    /// The endpoints <see cref="Open"/> tries, in order: the entry's interface, generic desktop and
    /// consumer collections first. The first one with a feature report of
    /// <see cref="RazerProtocol.ReportLength"/> bytes that answers is used.
    /// </summary>
    internal static List<HidEndpoint> Candidates(DeviceEntry entry, IEnumerable<HidEndpoint> endpoints)
    {
        int iface = entry.Param("interface") ?? DefaultInterface;
        return endpoints
            .Where(e => e.Interface == iface)
            .OrderBy(e => e.UsagePage is 0x0001 or 0x000C ? 0 : 1)
            .ToList();
    }

    internal static RazerLayout? Layout(DeviceEntry entry)
    {
        int rows, rowLength;
        string zoneName;
        if (entry.Param("rows") is { } r && entry.Param("rowLength") is { } len)
        {
            rows = r;
            rowLength = len;
            zoneName = entry.Kind == DeviceKind.Keyboard ? "Keys and underglow" : "LEDs";
        }
        else
        {
            rows = 1;
            rowLength = entry.Zones?.Sum(z => z.Leds) ?? 0;
            zoneName = entry.Zones is [var only] ? only.Name : entry.Product;
        }
        if (rows is < 1 or > 32 || rowLength < 1 || rowLength > RazerProtocol.MaxLedsPerPacket) return null;

        return new RazerLayout(
            $"{entry.Vendor} {entry.Product}",
            entry.Kind,
            zoneName,
            rows,
            rowLength,
            RollingTransactionId: Text(entry, "transactionId") == "rolling",
            ResetDeviceMode: Text(entry, "resetDeviceMode") == "true");
    }

    static string? Text(DeviceEntry entry, string name) =>
        entry.Params is not null && entry.Params.TryGetValue(name, out var s) ? s.Trim().ToLowerInvariant() : null;
}
