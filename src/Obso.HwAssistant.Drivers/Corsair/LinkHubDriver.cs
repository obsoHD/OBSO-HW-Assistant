using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using static Obso.HwAssistant.Drivers.Corsair.BragiProtocol;

namespace Obso.HwAssistant.Drivers.Corsair;

/// <summary>
/// Corsair "Bragi" protocol driver for the iCUE LINK System Hub. Device entry parameters:
/// <c>interface</c> (USB interface, default 0), <c>deviceId</c> (default 0x01) and
/// <c>lsAdapterLeds</c> (LEDs per LS adapter when the hub doesn't report them, default 0).
/// </summary>
public sealed class LinkHubDriver(IHidHost hid) : IDeviceDriver
{
    public string Protocol => "corsair-bragi";
    public string Name => "Corsair iCUE LINK";

    public ILightingDevice? Open(DeviceEntry entry, DetectedDevice device)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(device);
        if (device.Id.Bus != Bus.Usb) return null;

        int iface = entry.Param("interface") ?? DefaultInterface;
        byte deviceId = (byte)(entry.Param("deviceId") ?? DefaultDeviceId);
        int lsLeds = Math.Clamp(entry.Param("lsAdapterLeds") ?? 0, 0, 1024);

        // TODO: with two hubs on one PC this takes the first; match on device.InstancePath when that matters.
        var endpoint = hid.Find(device.Id.VendorId, device.Id.ProductId)
            .FirstOrDefault(e => e.UsagePage == UsagePage && (e.Interface == iface || e.Interface == -1));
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

        var hub = new LinkHubDevice(h, $"{entry.Vendor} {entry.Product}", entry.Kind, deviceId, lsLeds);
        // Nothing that changes the hub's state is sent until it has answered as a Bragi device.
        if (!hub.Identify())
        {
            hub.Dispose();
            return null;
        }
        try
        {
            hub.Initialize();
        }
        catch (IOException)
        {
            hub.Dispose();
            return null;
        }
        return hub;
    }
}
