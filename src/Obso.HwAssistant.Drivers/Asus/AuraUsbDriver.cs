using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Drivers.Asus;

/// <summary>
/// Protocol "asus-aura-usb": the ASUS Aura USB LED controller on ASUS motherboards ("AULA" firmware).
/// <para>
/// Parameters from the device entry: <c>interface</c> (HID interface, default 2), <c>ledsPerPacket</c>
/// (default and maximum 20), <c>maxLedsPerHeader</c> (default 120), <c>argbLeds</c> (LEDs driven on each
/// ARGB header, default 60: the controller cannot tell how many are connected, so this is a setting) and
/// <c>colorOrder</c> (wire byte order such as "RGB" or "GRB", default "RGB"; it differs between boards).
/// </para>
/// </summary>
public sealed class AuraUsbDriver(IHidHost hid) : IDeviceDriver
{
    public const int DefaultInterface = 2;
    public const int DefaultArgbLeds = 60;
    /// <summary>Reads to try per query; the controller may have stale input reports queued.</summary>
    const int ReadAttempts = 8;
    const int ReadTimeoutMs = 250;

    public string Protocol => "asus-aura-usb";
    public string Name => "ASUS Aura USB";

    public ILightingDevice? Open(DeviceEntry entry, DetectedDevice device)
    {
        int iface = entry.Param("interface") ?? DefaultInterface;
        var endpoints = hid.Find(device.Id.VendorId, device.Id.ProductId)
            .Where(e => e.Interface == iface)
            // Vendor-defined collections first: that is where the LED commands go.
            .OrderBy(e => e.UsagePage >= 0xFF00 ? 0 : 1)
            .ToList();

        foreach (var ep in endpoints)
        {
            // An endpoint that can't be opened (in use, gone, access denied) is skipped; the next one may work.
            IHidDevice dev;
            try { dev = hid.Open(ep); }
#pragma warning disable CA1031 // any failure to open one endpoint just moves on to the next
            catch (Exception) { continue; }
#pragma warning restore CA1031
            AuraUsbDevice? opened = null;
            try
            {
                opened = TryOpen(entry, dev);
                return opened;
            }
            finally
            {
                if (opened is null) dev.Dispose();
            }
        }
        return null;
    }

    static AuraUsbDevice? TryOpen(DeviceEntry entry, IHidDevice dev)
    {
        if (dev.OutputReportLength != AuraUsbProtocol.ReportLength || dev.InputReportLength != AuraUsbProtocol.ReportLength) return null;

        var report = new byte[AuraUsbProtocol.ReportLength];
        var reply = new byte[AuraUsbProtocol.ReportLength];

        // Identify before any write that changes state: the two queries only read.
        AuraUsbProtocol.BuildFirmwareQuery(report);
        if (!Query(dev, report, reply, AuraUsbProtocol.ReplyFirmware)) return null;
        var firmware = AuraUsbProtocol.ParseFirmware(reply);
        if (firmware is null || !firmware.StartsWith(AuraUsbProtocol.FirmwarePrefix, StringComparison.Ordinal)) return null;

        AuraUsbProtocol.BuildConfigQuery(report);
        if (!Query(dev, report, reply, AuraUsbProtocol.ReplyConfig)) return null;
        if (AuraUsbProtocol.ParseConfig(reply) is not { } config) return null;

        int maxLeds = Math.Clamp(entry.Param("maxLedsPerHeader") ?? AuraUsbProtocol.MaxLedsPerChannel, 1, AuraUsbProtocol.MaxLedsPerChannel);
        int argbLeds = Math.Clamp(entry.Param("argbLeds") ?? DefaultArgbLeds, 1, maxLeds);
        int perPacket = entry.Param("ledsPerPacket") ?? AuraUsbProtocol.MaxLedsPerPacket;
        string? orderText = null;
        entry.Params?.TryGetValue("colorOrder", out orderText);
        var order = ColorOrder.TryParse(orderText, out var parsed) ? parsed : ColorOrder.Default;

        var name = string.IsNullOrWhiteSpace(entry.Product) ? "ASUS Aura USB" : $"{entry.Vendor} {entry.Product}".Trim();
        var device = new AuraUsbDevice(name, firmware, dev, config, argbLeds, perPacket, order);
        if (device.Zones.Count == 0) return null;
        device.Initialize();
        return device;
    }

    /// <summary>Sends a query and reads until the matching reply arrives.</summary>
    static bool Query(IHidDevice dev, byte[] report, byte[] reply, byte expected)
    {
        dev.Write(report);
        for (int i = 0; i < ReadAttempts; i++)
        {
            Array.Clear(reply);
            int n = dev.Read(reply, ReadTimeoutMs);
            if (n == 0) return false;
            if (reply[0] == AuraUsbProtocol.ReportId && reply[1] == expected) return true;
        }
        return false;
    }
}
