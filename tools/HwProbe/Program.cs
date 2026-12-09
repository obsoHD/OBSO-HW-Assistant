using System.Globalization;
using System.Management;
using System.Reflection;
using System.Text.RegularExpressions;
using Obso.HwAssistant.Drivers.Diagnostics;
using Obso.HwAssistant.Drivers.Nvidia;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;

// Read-only: lists what Windows and NVAPI already know about the recognised devices. Nothing is
// opened for writing and nothing is sent to any device (see HardwareProbe).
var database = new DeviceDatabase();
var asm = Assembly.GetExecutingAssembly();
foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("HwProbe.devices.", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
{
    using var s = asm.GetManifestResourceStream(name)!;
    using var ms = new MemoryStream();
    s.CopyTo(ms);
    database.Add(DeviceDatabase.Parse(ms.ToArray()));
}

var matched = database.Match(Scan.Inventory());
Console.Write(HardwareProbe.Run(matched, new HidSharpHost(), new NvApiGpuInfo()));

/// <summary>The app's device scan (ObsoHwAssistant DeviceScanner.Inventory), cut down to USB and PCI ids.</summary>
static partial class Scan
{
    [GeneratedRegex(@"^(?:USB|HID)\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex UsbId();

    [GeneratedRegex(@"^PCI\\VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})(?:&SUBSYS_([0-9A-F]{4})([0-9A-F]{4}))?", RegexOptions.IgnoreCase)]
    private static partial Regex PciId();

    public static SystemInventory Inventory()
    {
        var devices = new Dictionary<(HardwareId, SubsystemId?), DetectedDevice>();
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, PNPDeviceID, PNPClass FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\\\VID_%' OR PNPDeviceID LIKE 'PCI\\\\VEN_%'");
        using var results = searcher.Get();
        foreach (var o in results)
        {
            using (o)
            {
                var path = o["PNPDeviceID"] as string ?? "";
                var name = o["Name"] as string ?? "";
                DetectedDevice? d = null;
                if (UsbId().Match(path) is { Success: true } u)
                    d = new DetectedDevice(new HardwareId(Bus.Usb, Hex(u.Groups[1].Value), Hex(u.Groups[2].Value)), name, path);
                else if (PciId().Match(path) is { Success: true } p)
                    d = new DetectedDevice(new HardwareId(Bus.Pci, Hex(p.Groups[1].Value), Hex(p.Groups[2].Value)), name, path,
                        p.Groups[3].Success ? new SubsystemId(Hex(p.Groups[4].Value), Hex(p.Groups[3].Value)) : null);
                if (d is not null) devices.TryAdd((d.Id, d.Subsystem), d);
            }
        }
        // Board-matched (SMBus) entries aren't probed, so the board name isn't read.
        return new SystemInventory(devices.Values.ToList(), null, null);
    }

    static ushort Hex(string s) => ushort.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}
