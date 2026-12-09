using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Obso.HwAssistant.Drivers.Asus;
using Obso.HwAssistant.Drivers.Corsair;
using Obso.HwAssistant.Drivers.Nvidia;
using Obso.HwAssistant.Drivers.Razer;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Drivers.Diagnostics;

/// <summary>
/// Read-only "driver details" for the devices the database recognised: which HID endpoints a USB
/// device has (interface, usage, report lengths) and which one our driver would pick, and for NVIDIA
/// cards what NVAPI reports and whether the I²C host would select the card. Nothing is opened for
/// reading or writing, nothing is sent to any device:
/// HID facts come from Windows' cached descriptor data, NVAPI is only asked for GPU ids.
/// <para>
/// The text is meant to be pasted into a public issue, so it holds ids and lengths only: never
/// device paths (only their "MI_xx"/"COLxx" parts), serial numbers, user or PC names.
/// </para>
/// </summary>
public static partial class HardwareProbe
{
    const ushort NvidiaVendorId = 0x10DE;

    [GeneratedRegex(@"[&#]col([0-9a-f]{2})", RegexOptions.IgnoreCase)]
    private static partial Regex CollectionPart();

    /// <summary>What a protocol's driver needs from an endpoint, and how it orders the candidates.</summary>
    sealed record HidRule(string Expectation, Func<DeviceEntry, IEnumerable<HidEndpoint>, IReadOnlyList<HidEndpoint>> Candidates, Func<HidEndpointDetails, bool> Fits);

    static HidRule? RuleFor(string protocol) => protocol switch
    {
        RazerDriver.ProtocolId => new(
            $"feature report of {RazerProtocol.ReportLength} bytes (90 + report id)",
            RazerDriver.Candidates,
            d => d.MaxFeatureReportLength >= RazerProtocol.ReportLength),
        "asus-aura-usb" => new(
            $"input and output reports of {AuraUsbProtocol.ReportLength} bytes (64 + report id)",
            AuraUsbDriver.Candidates,
            d => d.MaxInputReportLength == AuraUsbProtocol.ReportLength && d.MaxOutputReportLength == AuraUsbProtocol.ReportLength),
        "corsair-bragi" => new(
            $"usage page {BragiProtocol.UsagePage:X4}, input and output reports of at least {BragiProtocol.MinReportLength} bytes",
            (e, eps) => LinkHubDriver.Candidate(e, eps) is { } one ? [one] : [],
            d => d.MaxInputReportLength >= BragiProtocol.MinReportLength && d.MaxOutputReportLength >= BragiProtocol.MinReportLength),
        _ => null,
    };

    /// <summary>Probes every matched device and returns the report section.</summary>
    public static string Run(IEnumerable<(DeviceEntry Entry, DetectedDevice Device)> matched, IHidInspector hid, INvGpuInfoSource nvapi)
    {
        ArgumentNullException.ThrowIfNull(matched);
        ArgumentNullException.ThrowIfNull(hid);
        ArgumentNullException.ThrowIfNull(nvapi);
        var sb = new StringBuilder();
        sb.AppendLine("**Driver details** (read-only probe: nothing opened for reading or writing, nothing sent to any device)");
        var list = matched.ToList();
        if (list.Count == 0) sb.AppendLine("- no recognised devices");
        NvApiGpuList? gpus = null;
        foreach (var (entry, device) in list)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {entry.Vendor} {entry.Product} ({entry.Id}, protocol {entry.Protocol}, {Describe(device)})");
            switch (device.Id.Bus)
            {
                case Bus.Usb:
                    IReadOnlyList<HidEndpointDetails> endpoints;
                    try { endpoints = hid.Describe(device.Id.VendorId, device.Id.ProductId); }
#pragma warning disable CA1031 // the probe reports what failed and goes on
                    catch (Exception ex) { sb.AppendLine(CultureInfo.InvariantCulture, $"  - HID enumeration failed ({ex.GetType().Name})"); break; }
#pragma warning restore CA1031
                    AppendHid(sb, entry, endpoints);
                    break;
                case Bus.Pci when device.Id.VendorId == NvidiaVendorId:
                    gpus ??= ReadGpus(nvapi);
                    AppendNvidia(sb, device, gpus);
                    break;
                default:
                    sb.AppendLine("  - nothing to read without talking to the device");
                    break;
            }
        }
        return sb.ToString();
    }

    static NvApiGpuList ReadGpus(INvGpuInfoSource nvapi)
    {
        try { return nvapi.Read(); }
#pragma warning disable CA1031 // the probe reports what failed and goes on
        catch (Exception ex) { return new([], $"NVAPI failed ({ex.GetType().Name})"); }
#pragma warning restore CA1031
    }

    static string Describe(DetectedDevice d) => d.Id.Bus switch
    {
        Bus.Usb => $"USB {d.Id.VendorId:X4}:{d.Id.ProductId:X4}",
        Bus.Pci => $"PCI {d.Id.VendorId:X4}:{d.Id.ProductId:X4}" + (d.Subsystem is { } s ? $", subsystem {s}" : ""),
        _ => "SMBus",
    };

    /// <summary>
    /// "MI_00 COL03 COL01" from a device path, and nothing else of it. Collections can nest, so
    /// every COLxx of the hardware-id part is kept (the instance part after it is ignored).
    /// </summary>
    internal static string Label(HidEndpoint e)
    {
        var parts = new List<string> { e.Interface >= 0 ? $"MI_{e.Interface:X2}" : "single interface" };
        var hardwareId = e.Path.Split('#') is { Length: > 1 } segments ? segments[1] : e.Path;
        foreach (Match c in CollectionPart().Matches(hardwareId)) parts.Add("COL" + c.Groups[1].Value.ToUpperInvariant());
        return string.Join(' ', parts);
    }

    static string Ids(IReadOnlyList<byte> ids) => ids.Count == 0 ? "-" : string.Join(',', ids.Select(i => i.ToString("X2", CultureInfo.InvariantCulture)));

    static string Usages(HidEndpointDetails d)
    {
        var all = d.Usages.Count > 0 ? d.Usages : (d.Endpoint.UsagePage != 0 ? [((uint)d.Endpoint.UsagePage << 16) | d.Endpoint.Usage] : []);
        return all.Count == 0 ? "unknown" : string.Join(", ", all.Select(u => $"{u >> 16:X4}:{u & 0xFFFF:X4}"));
    }

    static void AppendHid(StringBuilder sb, DeviceEntry entry, IReadOnlyList<HidEndpointDetails> endpoints)
    {
        if (endpoints.Count == 0)
        {
            sb.AppendLine("  - no HID endpoints found");
            return;
        }
        foreach (var d in endpoints.OrderBy(x => x.Endpoint.Interface).ThenBy(x => Label(x.Endpoint), StringComparer.Ordinal))
        {
            sb.Append(CultureInfo.InvariantCulture, $"  - {Label(d.Endpoint)}: usage {Usages(d)}; report bytes in {d.MaxInputReportLength}, out {d.MaxOutputReportLength}, feature {d.MaxFeatureReportLength}");
            sb.Append(CultureInfo.InvariantCulture, $"; report ids in {Ids(d.InputReportIds)}, out {Ids(d.OutputReportIds)}, feature {Ids(d.FeatureReportIds)}");
            if (d.Problem is not null) sb.Append(CultureInfo.InvariantCulture, $" (descriptor unreadable: {d.Problem})");
            sb.AppendLine();
        }
        if (RuleFor(entry.Protocol) is not { } rule) return;

        var byEndpoint = endpoints.ToDictionary(d => d.Endpoint);
        var candidates = rule.Candidates(entry, endpoints.Select(d => d.Endpoint));
        sb.AppendLine(CultureInfo.InvariantCulture, $"  - driver needs: {rule.Expectation}");
        if (candidates.Count == 0)
        {
            sb.AppendLine("  - driver would pick: nothing (no endpoint on the configured interface)");
            return;
        }
        var pick = candidates.Select(c => byEndpoint[c]).FirstOrDefault(rule.Fits);
        sb.AppendLine(CultureInfo.InvariantCulture, $"  - driver tries, in order: {string.Join(", ", candidates.Select(c => Label(c) + (rule.Fits(byEndpoint[c]) ? "" : " (lengths don't fit)")))}");
        sb.AppendLine(pick is null
            ? "  - driver would pick: nothing (no candidate has the report lengths it needs)"
            : $"  - driver would pick: {Label(pick.Endpoint)} (if the device answers its identify query)");
    }

    static string Pair(uint packed) => $"{packed & 0xFFFF:X4}:{packed >> 16:X4}";

    static void AppendNvidia(StringBuilder sb, DetectedDevice device, NvApiGpuList gpus)
    {
        if (gpus.Problem is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - NVAPI: {gpus.Problem}");
            return;
        }
        sb.AppendLine(CultureInfo.InvariantCulture, $"  - NVAPI: {gpus.Gpus.Count} physical GPU(s)");
        for (int i = 0; i < gpus.Gpus.Count; i++)
        {
            sb.AppendLine(gpus.Gpus[i] is { } g
                ? $"  - GPU {i}: deviceId 0x{g.DeviceId:X8} ({Pair(g.DeviceId)}), subSystemId 0x{g.SubSystemId:X8} ({Pair(g.SubSystemId)}), revision 0x{g.RevisionId:X2}, extDeviceId 0x{g.ExtDeviceId:X8}"
                : $"  - GPU {i}: ids unreadable");
        }
        if (device.Subsystem is not { } sub)
        {
            sb.AppendLine("  - I2C host would pick: nothing (the scan found no subsystem id)");
            return;
        }
        int pick = NvApiI2cHost.Select(gpus.Gpus, device.Id.VendorId, device.Id.ProductId, sub.VendorId, sub.DeviceId);
        int matching = gpus.Gpus.Count(g => g is { } x && x.DeviceId == (((uint)device.Id.ProductId << 16) | device.Id.VendorId)
            && x.SubSystemId == (((uint)sub.DeviceId << 16) | sub.VendorId));
        sb.AppendLine(pick >= 0
            ? $"  - I2C host would pick: GPU {pick} (ids match the scan; the bus was not opened)"
            : matching > 1
                ? $"  - I2C host would pick: nothing ({matching} identical cards; it refuses to guess)"
                : "  - I2C host would pick: nothing (no GPU's ids match the scan)");
    }
}
