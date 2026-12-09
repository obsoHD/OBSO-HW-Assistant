using System.Globalization;
using System.Text.RegularExpressions;
using HidSharp;

namespace Obso.HwAssistant.Drivers.Transport;

/// <summary>HID access through HidSharp (no extra driver needed; uses Windows' own HID stack).</summary>
public sealed partial class HidSharpHost : IHidHost, IHidInspector
{
    [GeneratedRegex(@"[&#]mi_([0-9a-f]{2})", RegexOptions.IgnoreCase)]
    private static partial Regex InterfacePattern();

    public IReadOnlyList<HidEndpoint> Find(ushort vendorId, ushort productId) =>
        DeviceList.Local.GetHidDevices(vendorId, productId).Select(d => Endpoint(d, vendorId, productId)).ToList();

    static HidEndpoint Endpoint(HidDevice d, ushort vendorId, ushort productId)
    {
        int iface = InterfacePattern().Match(d.DevicePath) is { Success: true } m ? int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : -1;
        ushort page = 0, usage = 0;
        try
        {
            var items = d.GetReportDescriptor().DeviceItems;
            if (items.Count > 0 && items[0].Usages.GetAllValues().FirstOrDefault() is var u and not 0)
            { page = (ushort)(u >> 16); usage = (ushort)(u & 0xFFFF); }
        }
        catch (Exception) { /* some collections can't be described; they're matched by interface only */ }
        return new HidEndpoint(vendorId, productId, iface, page, usage, d.DevicePath);
    }

    /// <summary>
    /// Read-only: never opens a stream. HidSharp takes the lengths from Windows' parsed descriptor
    /// (HidP_GetCaps) and rebuilds the descriptor from the same cached data.
    /// </summary>
    public IReadOnlyList<HidEndpointDetails> Describe(ushort vendorId, ushort productId)
    {
        var list = new List<HidEndpointDetails>();
        foreach (var d in DeviceList.Local.GetHidDevices(vendorId, productId))
        {
            var endpoint = Endpoint(d, vendorId, productId);
            int maxIn = -1, maxOut = -1, maxFeature = -1;
            List<uint> usages = [];
            List<byte> inIds = [], outIds = [], featureIds = [];
            string? problem = null;
            try
            {
                maxIn = d.GetMaxInputReportLength();
                maxOut = d.GetMaxOutputReportLength();
                maxFeature = d.GetMaxFeatureReportLength();
                var descriptor = d.GetReportDescriptor();
                foreach (var item in descriptor.DeviceItems)
                    if (item.Usages.GetAllValues().FirstOrDefault() is var u and not 0) usages.Add(u);
                inIds = descriptor.InputReports.Select(r => r.ReportID).Distinct().Order().ToList();
                outIds = descriptor.OutputReports.Select(r => r.ReportID).Distinct().Order().ToList();
                featureIds = descriptor.FeatureReports.Select(r => r.ReportID).Distinct().Order().ToList();
            }
#pragma warning disable CA1031 // a collection Windows can't describe is reported, not fatal
            catch (Exception ex) { problem = ex.GetType().Name; }
#pragma warning restore CA1031
            list.Add(new HidEndpointDetails(endpoint, maxIn, maxOut, maxFeature, usages, inIds, outIds, featureIds, problem));
        }
        return list;
    }

    public IHidDevice Open(HidEndpoint endpoint)
    {
        var dev = DeviceList.Local.GetHidDevices(endpoint.VendorId, endpoint.ProductId).FirstOrDefault(d => d.DevicePath == endpoint.Path)
            ?? throw new IOException("The device was unplugged.");
        var stream = dev.Open();
        // A hung device must fail the frame, not freeze the engine (or the UI thread waiting to detach it).
        stream.WriteTimeout = 500;
        stream.ReadTimeout = 500;
        return new Device(dev, stream);
    }

    /// <summary>Reuses one buffer per direction, so sending frames allocates nothing.</summary>
    sealed class Device(HidDevice info, HidStream stream) : IHidDevice
    {
        byte[] _out = [], _in = [], _feature = [];

        public int OutputReportLength => info.GetMaxOutputReportLength();
        public int InputReportLength => info.GetMaxInputReportLength();
        public int FeatureReportLength => info.GetMaxFeatureReportLength();

        static byte[] Fit(ref byte[] buf, int length)
        {
            if (buf.Length < length) buf = new byte[length];
            return buf;
        }

        public void Write(ReadOnlySpan<byte> report)
        {
            var b = Fit(ref _out, report.Length);
            report.CopyTo(b);
            stream.Write(b, 0, report.Length);
        }

        public int Read(Span<byte> report, int timeoutMs)
        {
            stream.ReadTimeout = timeoutMs;
            var b = Fit(ref _in, report.Length);
            try
            {
                int n = stream.Read(b, 0, report.Length);
                b.AsSpan(0, n).CopyTo(report);
                return n;
            }
            catch (TimeoutException) { return 0; }
        }

        public void SetFeature(ReadOnlySpan<byte> report)
        {
            var b = Fit(ref _feature, report.Length);
            report.CopyTo(b);
            stream.SetFeature(b, 0, report.Length);
        }

        public void GetFeature(Span<byte> report)
        {
            var b = Fit(ref _feature, report.Length);
            report.CopyTo(b);
            stream.GetFeature(b, 0, report.Length);
            b.AsSpan(0, report.Length).CopyTo(report);
        }

        public void Dispose() => stream.Dispose();
    }
}
