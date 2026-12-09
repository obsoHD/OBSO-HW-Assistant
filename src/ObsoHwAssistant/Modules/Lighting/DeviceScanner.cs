using System.Globalization;
using System.IO;
using System.Management;
using System.Reflection;
using System.Text.RegularExpressions;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace ObsoHwAssistant.Modules.Lighting;

public sealed record FoundDevice(DeviceEntry Entry, DetectedDevice Device);

/// <summary>
/// Reads what's in the PC from Windows' device list and the motherboard's WMI data (read-only:
/// nothing is opened or written to), and loads the built-in device database.
/// </summary>
public static partial class DeviceScanner
{
    [GeneratedRegex(@"^(?:USB|HID)\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex UsbId();

    // SUBSYS_ddddvvvv: subsystem device id first, then the subsystem (card maker) vendor id
    [GeneratedRegex(@"^PCI\\VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})(?:&SUBSYS_([0-9A-F]{4})([0-9A-F]{4}))?", RegexOptions.IgnoreCase)]
    private static partial Regex PciId();

    static DeviceDatabase? _database;
    static readonly List<string> _databaseProblems = [];

    /// <summary>The device database built into the app (devices/*.json in the repo).</summary>
    public static DeviceDatabase Database => _database ??= LoadDatabase();
    public static IReadOnlyList<string> DatabaseProblems => _databaseProblems;

    static DeviceDatabase LoadDatabase()
    {
        var db = new DeviceDatabase();
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("ObsoHwAssistant.devices.", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            try
            {
                using var s = asm.GetManifestResourceStream(name)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                db.Add(DeviceDatabase.Parse(ms.ToArray()));
            }
            catch (Exception e) { _databaseProblems.Add($"{name}: {e.Message}"); }
        }
        return db;
    }

    static readonly Dictionary<string, KeyLayout?> _layouts = new(StringComparer.Ordinal);

    /// <summary>
    /// The built-in key-geometry file an entry names (devices/layouts/&lt;id&gt;.json in the repo), or
    /// null if it has none or the file is missing or invalid (the problem is added to
    /// <see cref="DatabaseProblems"/>; the device then gets a plain grid). UI thread.
    /// </summary>
    public static KeyLayout? LayoutFor(DeviceEntry entry)
    {
        if (entry.Layout is not { } id) return null;
        if (_layouts.TryGetValue(id, out var cached)) return cached;
        KeyLayout? layout = null;
        var name = $"ObsoHwAssistant.layouts.{id}.json";
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
            if (s is null) _databaseProblems.Add($"{entry.Id}: layout '{id}' is missing.");
            else
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                layout = KeyLayoutFile.Parse(ms.ToArray());
            }
        }
        catch (Exception e) { _databaseProblems.Add($"{name}: {e.Message}"); }
        _layouts[id] = layout;
        return layout;
    }

    public static SystemInventory Inventory()
    {
        var devices = new Dictionary<(HardwareId, SubsystemId?), DetectedDevice>();
        using (var searcher = new ManagementObjectSearcher(
            "SELECT Name, PNPDeviceID, PNPClass FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\\\VID_%' OR PNPDeviceID LIKE 'PCI\\\\VEN_%'"))
        using (var results = searcher.Get())
        {
            foreach (var o in results)
            {
                using (o)
                {
                    var path = o["PNPDeviceID"] as string ?? "";
                    var name = o["Name"] as string ?? "";
                    var pnpClass = o["PNPClass"] as string; // e.g. "Display"; the report lists only those as GPUs
                    DetectedDevice? d = null;
                    if (UsbId().Match(path) is { Success: true } u)
                        d = new DetectedDevice(new HardwareId(Bus.Usb, Hex(u.Groups[1].Value), Hex(u.Groups[2].Value)), name, path, PnpClass: pnpClass);
                    else if (PciId().Match(path) is { Success: true } p)
                        d = new DetectedDevice(new HardwareId(Bus.Pci, Hex(p.Groups[1].Value), Hex(p.Groups[2].Value)), name, path,
                            p.Groups[3].Success ? new SubsystemId(Hex(p.Groups[4].Value), Hex(p.Groups[3].Value)) : null, pnpClass);
                    if (d is not null) devices.TryAdd((d.Id, d.Subsystem), d);
                }
            }
        }
        string? maker = null, model = null;
        using (var board = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
        using (var results = board.Get())
        {
            foreach (var o in results)
            {
                using (o) { maker ??= (o["Manufacturer"] as string)?.Trim(); model ??= (o["Product"] as string)?.Trim(); }
            }
        }
        return new SystemInventory(devices.Values.ToList(), maker, model);
    }

    public static List<FoundDevice> Match(SystemInventory inv) =>
        Database.Match(inv).Select(m => new FoundDevice(m.Entry, m.Device))
            .OrderBy(f => f.Entry.Kind).ThenBy(f => f.Entry.Vendor, StringComparer.Ordinal).ToList();

    static ushort Hex(string s) => ushort.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}
