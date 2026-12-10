using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using static Obso.HwAssistant.Drivers.Corsair.BragiProtocol;

namespace Obso.HwAssistant.Drivers.Corsair;

/// <summary>
/// Corsair "Bragi" protocol driver for the iCUE LINK System Hub. Device entry parameters:
/// <c>interface</c> (USB interface, default 0), <c>deviceId</c> (default 0x01) and
/// <c>lsAdapterLeds</c> (LEDs per LS adapter when the hub doesn't report them, default 0).
/// </summary>
/// <param name="hid">USB HID devices.</param>
/// <param name="allowUntested">
/// Read at each open: true keeps a hub the cooling guard would otherwise refuse (children we don't
/// know, such as pumps, or fan speeds it can't read). The app wires it to <c>lighting.allowUntestedDrivers</c>.
/// </param>
public sealed class LinkHubDriver(IHidHost hid, Func<bool>? allowUntested = null) : IDeviceDriver
{
    public string Protocol => "corsair-bragi";
    public string Name => "Corsair iCUE LINK";

    /// <summary>How often the cooling guard reads fan speeds (tests shorten it).</summary>
    internal TimeSpan CoolingCheckInterval { get; init; } = LinkHubDevice.DefaultCoolingCheckInterval;

    /// <summary>Also run the cooling guard on a timer while no frames are sent (tests turn it off).</summary>
    internal bool CoolingTimer { get; init; } = true;

    /// <summary>Gap between frames after which a frame first re-enters software mode (tests change it).</summary>
    internal TimeSpan RearmAfter { get; init; } = LinkHubDevice.DefaultRearmAfter;

    /// <exception cref="DeviceRefusedException">The cooling guard refused the hub; it was left in (or handed back to) hardware mode.</exception>
    public ILightingDevice? Open(DeviceEntry entry, DetectedDevice device)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(device);
        if (device.Id.Bus != Bus.Usb) return null;

        byte deviceId = (byte)(entry.Param("deviceId") ?? DefaultDeviceId);
        int lsLeds = Math.Clamp(entry.Param("lsAdapterLeds") ?? 0, 0, 1024);

        // TODO: with two hubs on one PC this takes the first; match on device.InstancePath when that matters.
        var endpoint = Candidate(entry, hid.Find(device.Id.VendorId, device.Id.ProductId));
        if (endpoint is null) return null;

        IHidDevice h;
        try { h = hid.Open(endpoint); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        if (h.OutputReportLength < MinReportLength || h.InputReportLength < MinReportLength)
        {
            h.Dispose();
            return null;
        }

        var hub = new LinkHubDevice(h, $"{entry.Vendor} {entry.Product}", entry.Kind, deviceId, lsLeds, CoolingCheckInterval, CoolingTimer, RearmAfter);
        // Nothing that changes the hub's state is sent until it has answered as a Bragi device.
        if (!hub.Identify())
        {
            hub.Dispose();
            return null;
        }
        bool kept = false;
        string? refusal = null;
        try
        {
            refusal = hub.Initialize(allowUntested: allowUntested?.Invoke() ?? false);
            kept = refusal is null;
        }
        catch (IOException)
        {
            // Stopped answering part-way: treated like a hub that isn't there, so it is tried again later.
        }
        finally
        {
            // Any failure, IOException or not: Dispose hands the hub back if it was switched to software mode.
            if (!kept) hub.Dispose();
        }
        if (refusal is not null) throw new DeviceRefusedException(refusal);
        return kept ? hub : null;
    }

    /// <summary>
    /// The endpoint <see cref="Open"/> uses: the first collection with usage page <see cref="UsagePage"/>
    /// on the entry's interface. Its input and output reports must be at least <see cref="MinReportLength"/> bytes.
    /// </summary>
    internal static HidEndpoint? Candidate(DeviceEntry entry, IEnumerable<HidEndpoint> endpoints)
    {
        int iface = entry.Param("interface") ?? DefaultInterface;
        return endpoints.FirstOrDefault(e => e.UsagePage == UsagePage && (e.Interface == iface || e.Interface == -1));
    }
}
