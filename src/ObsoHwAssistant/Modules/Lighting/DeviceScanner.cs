using System.Globalization;
using System.Management;
using System.Text.RegularExpressions;
using Obso.HwAssistant.Sdk.Devices;

namespace ObsoHwAssistant.Modules.Lighting;

public sealed record FoundDevice(CatalogEntry Entry, DetectedDevice Device);

/// <summary>
/// Finds catalog devices that are plugged in, from Windows' device list (read-only: nothing is
/// opened or written to).
/// </summary>
public static partial class DeviceScanner
{
    [GeneratedRegex(@"^(?:USB|HID)\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex UsbId();

    [GeneratedRegex(@"^PCI\\VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex PciId();

    public static List<FoundDevice> Scan()
    {
        var found = new Dictionary<HardwareId, FoundDevice>();
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\\\VID_%' OR PNPDeviceID LIKE 'PCI\\\\VEN_%'");
        using var results = searcher.Get();
        foreach (var o in results)
        {
            using (o)
            {
                var path = o["PNPDeviceID"] as string ?? "";
                HardwareId? id = null;
                if (UsbId().Match(path) is { Success: true } u) id = new HardwareId(Bus.Usb, Hex(u.Groups[1].Value), Hex(u.Groups[2].Value));
                else if (PciId().Match(path) is { Success: true } p) id = new HardwareId(Bus.Pci, Hex(p.Groups[1].Value), Hex(p.Groups[2].Value));
                if (id is not { } hid || found.ContainsKey(hid) || DeviceCatalog.Find(hid) is not { } entry) continue;
                found[hid] = new FoundDevice(entry, new DetectedDevice(hid, o["Name"] as string ?? entry.Product, path));
            }
        }
        return found.Values.OrderBy(f => f.Entry.Kind).ThenBy(f => f.Entry.Vendor, StringComparer.Ordinal).ToList();
    }

    static ushort Hex(string s) => ushort.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}
