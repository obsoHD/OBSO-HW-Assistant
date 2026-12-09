using System.Globalization;
using LibreHardwareMonitor.Hardware;

namespace ObsoHwAssistant.Modules.Monitoring;

/// <summary>
/// One reading of the machine. The named fields drive the charts, the tray and lighting; Values
/// holds every sensor by id for the dashboard tiles (only kept on the latest sample).
/// </summary>
public sealed record Sample(
    DateTime Time,
    double? CpuTemp, double? CpuPower, double? CpuLoad,
    double? GpuTemp, double? GpuLoad,
    double? FanMax, IReadOnlyList<double> Fans,
    IReadOnlyDictionary<string, double> Values)
{
    public static readonly IReadOnlyDictionary<string, double> NoValues = new Dictionary<string, double>();
}

/// <summary>A sensor the user can pin to the dashboard.</summary>
public sealed record SensorInfo(string Id, string Hardware, string Name, string Kind, string Unit);

/// <summary>
/// Reads sensors through LibreHardwareMonitorLib (needs admin and the PawnIO driver).
/// Not thread-safe: call Read() from one thread at a time.
/// </summary>
public sealed class SensorHub : IDisposable
{
    /// <summary>Shortcut ids that always exist, whatever the hardware.</summary>
    public static readonly IReadOnlyList<SensorInfo> Shortcuts =
    [
        new("cpu.temp", "CPU", "Temperature", "Temperature", "°C"),
        new("cpu.power", "CPU", "Package power", "Power", "W"),
        new("cpu.load", "CPU", "Total load", "Load", "%"),
        new("gpu.temp", "GPU", "Core temperature", "Temperature", "°C"),
        new("gpu.load", "GPU", "Core load", "Load", "%"),
        new("fan.max", "Fans", "Fastest fan", "Fan", "RPM"),
    ];

    readonly Computer _pc;
    bool _open;
    public string? Error { get; private set; }
    /// <summary>Every sensor seen in the last read, shortcuts first.</summary>
    public IReadOnlyList<SensorInfo> Catalog { get; private set; } = Shortcuts;

    public SensorHub(bool includeDrives)
    {
        _pc = new Computer
        {
            IsCpuEnabled = true, IsGpuEnabled = true, IsMotherboardEnabled = true,
            IsMemoryEnabled = true, IsNetworkEnabled = true, IsStorageEnabled = includeDrives,
        };
    }

    public void Open()
    {
        try { _pc.Open(); _open = true; Error = null; }
        catch (Exception e) { Error = e.Message; }
    }

    public Sample? Read()
    {
        if (!_open) return null;
        double? cpuT = null, cpuW = null, cpuL = null, gpuT = null, gpuL = null;
        var fans = new List<double>();
        var values = new Dictionary<string, double>(256);
        var catalog = new List<SensorInfo>(Shortcuts);

        foreach (var hw in _pc.Hardware)
        {
            hw.Update();
            foreach (var sub in hw.SubHardware) sub.Update();

            switch (hw.HardwareType)
            {
                case HardwareType.Cpu:
                    cpuT = Find(hw, SensorType.Temperature, "Core (Tctl/Tdie)", "CPU Package", "Core Average");
                    cpuW = Find(hw, SensorType.Power, "Package", "CPU Package");
                    cpuL = Find(hw, SensorType.Load, "CPU Total");
                    break;
                case HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel:
                    // Prefer the discrete card if there's more than one GPU
                    if (gpuT is null || hw.HardwareType != HardwareType.GpuIntel)
                    {
                        gpuT = Find(hw, SensorType.Temperature, "GPU Core", "GPU Hot Spot") ?? gpuT;
                        gpuL = Find(hw, SensorType.Load, "GPU Core", "D3D 3D") ?? gpuL;
                    }
                    break;
                case HardwareType.Motherboard:
                    foreach (var sub in hw.SubHardware)
                        foreach (var s in sub.Sensors)
                            if (s.SensorType == SensorType.Fan && s.Value is > 0)
                                fans.Add(s.Value.Value);
                    break;
            }

            Collect(hw, hw.Name, values, catalog);
            foreach (var sub in hw.SubHardware) Collect(sub, hw.Name, values, catalog);
        }

        double? fanMax = fans.Count > 0 ? fans.Max() : null;
        Put(values, "cpu.temp", cpuT); Put(values, "cpu.power", cpuW); Put(values, "cpu.load", cpuL);
        Put(values, "gpu.temp", gpuT); Put(values, "gpu.load", gpuL); Put(values, "fan.max", fanMax);
        Catalog = catalog;
        return new Sample(DateTime.Now, cpuT, cpuW, cpuL, gpuT, gpuL, fanMax, fans, values);
    }

    static void Put(Dictionary<string, double> d, string key, double? v) { if (v is { } x) d[key] = x; }

    static void Collect(IHardware hw, string top, Dictionary<string, double> values, List<SensorInfo> catalog)
    {
        foreach (var s in hw.Sensors)
        {
            var id = s.Identifier.ToString();
            catalog.Add(new SensorInfo(id, top, s.Name, s.SensorType.ToString(), UnitOf(s.SensorType)));
            if (s.Value is { } v && float.IsFinite(v)) values[id] = v;
        }
    }

    public static string UnitOf(SensorType t) => t switch
    {
        SensorType.Temperature => "°C",
        SensorType.Power => "W",
        SensorType.Load or SensorType.Control or SensorType.Level or SensorType.Humidity => "%",
        SensorType.Fan => "RPM",
        SensorType.Clock => "MHz",
        SensorType.Voltage => "V",
        SensorType.Current => "A",
        SensorType.Data => "GB",
        SensorType.SmallData => "MB",
        SensorType.Throughput => "B/s",
        SensorType.Flow => "L/h",
        SensorType.Frequency => "Hz",
        SensorType.Energy => "mWh",
        SensorType.TimeSpan => "s",
        _ => "",
    };

    /// <summary>Human formatting for a value in a given unit.</summary>
    public static string Format(double v, string unit) => unit switch
    {
        "B/s" => v >= 1e9 ? $"{v / 1e9:0.0} GB/s" : v >= 1e6 ? $"{v / 1e6:0.0} MB/s" : v >= 1e3 ? $"{v / 1e3:0} KB/s" : $"{v:0} B/s",
        "RPM" => $"{v.ToString("N0", CultureInfo.CurrentCulture)}",
        "°C" => $"{v:0}°",
        "V" => $"{v:0.000} V",
        "MHz" => $"{v:0} MHz",
        "" => $"{v:0.##}",
        _ => $"{v:0.#} {unit}",
    };

    static double? Find(IHardware hw, SensorType type, params string[] names)
    {
        foreach (var name in names)
            foreach (var s in hw.Sensors)
                if (s.SensorType == type && s.Name == name && s.Value is { } v && v > 0)
                    return v;
        return null;
    }

    public void Dispose()
    {
        if (_open) _pc.Close();
        _open = false;
    }
}
