using System.Text;

namespace Obso.HwAssistant.Sdk.Devices;

/// <summary>
/// A privacy-safe summary of a PC's RGB-relevant hardware, for asking for device support. It holds
/// only maker/model ids and names: never serial numbers, Windows device paths, user or PC names.
/// </summary>
public static class HardwareReport
{
    /// <summary>USB vendors that make RGB gear, so the report lists their devices and not every USB stick.</summary>
    public static IReadOnlyDictionary<ushort, string> RgbVendors { get; } = new Dictionary<ushort, string>
    {
        [0x1532] = "Razer", [0x1B1C] = "Corsair", [0x0B05] = "ASUS", [0x046D] = "Logitech", [0x1038] = "SteelSeries",
        [0x0951] = "Kingston/HyperX", [0x03F0] = "HP/HyperX", [0x1462] = "MSI", [0x048D] = "ITE (Gigabyte RGB Fusion)",
        [0x26CE] = "ASRock", [0x1E71] = "NZXT", [0x2516] = "Cooler Master", [0x0CF2] = "Lian Li (ENE)", [0x264A] = "Thermaltake",
        [0x3842] = "EVGA", [0x1E7D] = "Roccat", [0x320F] = "Glorious", [0x31E3] = "Wooting", [0x1044] = "Gigabyte",
    };

    /// <summary>GPU chip vendors, used only when the scan couldn't tell the device class.</summary>
    static readonly HashSet<ushort> GpuVendors = [0x10DE, 0x1002, 0x8086];

    public static string Build(SystemInventory inv, IEnumerable<(DeviceEntry Entry, DetectedDevice Device)> matched, IEnumerable<RgbApp> running, string windows, string appVersion)
    {
        var sb = new StringBuilder();
        sb.AppendLine("### Hardware report (OBSO HW Assistant " + appVersion + ")");
        sb.AppendLine();
        sb.AppendLine($"- Windows: {windows}");
        sb.AppendLine($"- Motherboard: {Clean(inv.BoardMaker) ?? "unknown"} {Clean(inv.BoardModel) ?? ""}".TrimEnd());
        sb.AppendLine();
        sb.AppendLine("**Graphics cards** (chip id, then card maker:model subsystem id)");
        // These vendors also make audio, USB and chipset functions: only list real display adapters.
        var gpus = inv.Devices.Where(d => d.Id.Bus == Bus.Pci && (d.PnpClass is { } c
            ? c.Equals("Display", StringComparison.OrdinalIgnoreCase)
            : GpuVendors.Contains(d.Id.VendorId))).ToList();
        if (gpus.Count == 0) sb.AppendLine("- none found");
        foreach (var g in gpus)
            sb.AppendLine($"- {Clean(g.Name)}: PCI {g.Id.VendorId:X4}:{g.Id.ProductId:X4}, subsystem {(g.Subsystem?.ToString() ?? "unknown")}");
        sb.AppendLine();
        sb.AppendLine("**USB devices from RGB makers**");
        var usb = inv.Devices.Where(d => d.Id.Bus == Bus.Usb && RgbVendors.ContainsKey(d.Id.VendorId))
            .GroupBy(d => d.Id).Select(g => g.First()).OrderBy(d => d.Id.VendorId).ThenBy(d => d.Id.ProductId).ToList();
        if (usb.Count == 0) sb.AppendLine("- none found");
        foreach (var u in usb)
            sb.AppendLine($"- {RgbVendors[u.Id.VendorId]}: USB {u.Id.VendorId:X4}:{u.Id.ProductId:X4} ({Clean(u.Name)})");
        sb.AppendLine();
        sb.AppendLine("**Already recognised**");
        var m = matched.ToList();
        if (m.Count == 0) sb.AppendLine("- nothing");
        foreach (var (e, _) in m) sb.AppendLine($"- {e.Vendor} {e.Product} ({e.Id}, {e.Support.ToString().ToLowerInvariant()})");
        sb.AppendLine();
        var r = running.ToList();
        sb.AppendLine($"**Other RGB software running:** {(r.Count == 0 ? "none" : string.Join(", ", r.Select(a => a.Name)))}");
        return sb.ToString();
    }

    /// <summary>Keeps names to one short line of plain text.</summary>
    static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > 80 ? t[..80] : t;
    }
}
