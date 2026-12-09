using System.Globalization;
using System.IO;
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

/// <summary>A motherboard fan header LibreHardwareMonitor can drive (a Control sensor), with its paired fan speed.</summary>
/// <param name="Id">The Control sensor's identifier, e.g. "/lpc/nct6798d/0/control/1".</param>
/// <param name="Name">Header name from LibreHardwareMonitor, e.g. "Fan #2" or "CPU Fan".</param>
/// <param name="Chip">The Super I/O chip, e.g. "Nuvoton NCT6798D".</param>
/// <param name="Rpm">Paired fan speed, if the chip reports one.</param>
/// <param name="Duty">Current duty, percent, if reported.</param>
/// <param name="Software">True while the header is under software (our) control.</param>
public sealed record HeaderReading(string Id, string Name, string Chip, double? Rpm, double? Duty, bool Software);

/// <summary>A temperature that can drive a fan curve.</summary>
public sealed record TempReading(string Id, string Name, double Celsius);

/// <summary>What fan control needs, read in one go (1 Hz).</summary>
public sealed record FanSensors(DateTime TakenUtc, double? CpuTemp, double? GpuTemp, IReadOnlyList<TempReading> BoardTemps, IReadOnlyList<HeaderReading> Headers);

/// <summary>
/// Reads sensors through LibreHardwareMonitorLib (needs admin and the PawnIO driver). One instance is
/// shared by every module that needs sensors (LibreHardwareMonitor's driver access is process-wide,
/// so two open instances would close each other's driver); all calls are serialised by a lock.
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
    readonly object _lock = new();
    readonly Dictionary<string, IControl> _controls = new(StringComparer.Ordinal);
    readonly Dictionary<IHardware, long> _updatedAt = new(ReferenceEqualityComparer.Instance);
    /// <summary>Monitors (every 3 s) and Fans (every 1 s) share the hardware: a part updated this recently isn't read again.</summary>
    const long MinUpdateGapMs = 500;
    bool _open, _tried;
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

    /// <summary>Drive temperatures and health; can be changed while open.</summary>
    public bool IncludeDrives
    {
        get { lock (_lock) return _pc.IsStorageEnabled; }
        set { lock (_lock) _pc.IsStorageEnabled = value; }
    }

    /// <summary>Opens the sensors once (slow: loads the driver). Later calls do nothing. Worker thread only.</summary>
    public void EnsureOpen()
    {
        lock (_lock)
        {
            if (_tried) return;
            _tried = true;
            try { _pc.Open(); _open = true; Error = null; }
            catch (Exception e) { Error = e.Message; }
        }
    }

    public Sample? Read()
    {
        lock (_lock) return ReadLocked();
    }

    Sample? ReadLocked()
    {
        if (!_open) return null;
        double? cpuT = null, cpuW = null, cpuL = null, gpuT = null, gpuL = null;
        var fans = new List<double>();
        var values = new Dictionary<string, double>(256);
        var catalog = new List<SensorInfo>(Shortcuts);

        foreach (var hw in _pc.Hardware)
        {
            UpdateFresh(hw);
            foreach (var sub in hw.SubHardware) UpdateFresh(sub);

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

    /// <summary>
    /// Updates only what fan control needs (CPU, GPU, motherboard) and lists the fan headers that can
    /// be driven. Null if the sensors aren't open.
    /// </summary>
    public FanSensors? ReadFans()
    {
        lock (_lock)
        {
            if (!_open) return null;
            double? cpuT = null, gpuT = null;
            var board = new List<TempReading>();
            var headers = new List<HeaderReading>();
            _controls.Clear();
            foreach (var hw in _pc.Hardware)
            {
                switch (hw.HardwareType)
                {
                    case HardwareType.Cpu:
                        UpdateFresh(hw);
                        cpuT = Find(hw, SensorType.Temperature, "Core (Tctl/Tdie)", "CPU Package", "Core Average") ?? cpuT;
                        break;
                    case HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel:
                        if (gpuT is null || hw.HardwareType != HardwareType.GpuIntel)
                        {
                            UpdateFresh(hw);
                            gpuT = Find(hw, SensorType.Temperature, "GPU Core", "GPU Hot Spot") ?? gpuT;
                        }
                        break;
                    case HardwareType.Motherboard:
                        UpdateFresh(hw);
                        foreach (var sub in hw.SubHardware)
                        {
                            UpdateFresh(sub);
                            foreach (var s in sub.Sensors)
                            {
                                if (s.SensorType == SensorType.Temperature && s.Value is { } v && float.IsFinite(v) && v is > 0 and < 150)
                                    board.Add(new TempReading(s.Identifier.ToString(), s.Name, v));
                                if (s.SensorType == SensorType.Control && s.Control is { } c)
                                {
                                    var id = s.Identifier.ToString();
                                    _controls[id] = c;
                                    // Fan and Control sensors of one Super I/O share the channel index
                                    var fan = sub.Sensors.FirstOrDefault(f => f.SensorType == SensorType.Fan && f.Index == s.Index);
                                    double? rpm = fan?.Value is { } r && float.IsFinite(r) ? r : null;
                                    double? duty = s.Value is { } d && float.IsFinite(d) ? d : null;
                                    headers.Add(new HeaderReading(id, s.Name, sub.Name, rpm, duty, c.ControlMode == ControlMode.Software));
                                }
                            }
                        }
                        break;
                }
            }
            return new FanSensors(DateTime.UtcNow, cpuT, gpuT, board, headers);
        }
    }

    /// <summary>Sets a header (from <see cref="ReadFans"/>) to a fixed duty. Throws if the header is gone.</summary>
    public IControl? FindControl(string id)
    {
        lock (_lock) return _open && _controls.TryGetValue(id, out var c) ? c : null;
    }

    /// <summary>
    /// Sets a header to a fixed duty, never below <paramref name="minimum"/> (20 % for fans, 70 % for
    /// pumps) or the chip's own minimum.
    /// </summary>
    public void SetControl(IControl control, int percent, double minimum)
    {
        ArgumentNullException.ThrowIfNull(control);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(!_open, this);
            float floor = (float)Math.Clamp(minimum, Obso.HwAssistant.Sdk.Devices.IFanController.MinimumDutyPercent, 100);
            float min = Math.Max(control.MinSoftwareValue, floor);
            float max = Math.Min(control.MaxSoftwareValue, 100);
            if (max < min) { min = floor; max = 100; } // no useful range reported: percent is the LHM convention
            control.SetSoftware(Math.Clamp(percent, min, max));
        }
    }

    /// <summary>
    /// Hands a header back to the BIOS (the mode LibreHardwareMonitor saw before our first write this
    /// session). After <see cref="Dispose"/> there is nothing to do: closing already restored it.
    /// </summary>
    public void RestoreControl(IControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        lock (_lock)
        {
            if (_open) control.SetDefault();
        }
    }

    void UpdateFresh(IHardware hw)
    {
        long now = Environment.TickCount64;
        if (_updatedAt.TryGetValue(hw, out var at) && now - at < MinUpdateGapMs) return;
        hw.Update();
        _updatedAt[hw] = now;
    }

    /// <summary>Closing also makes LibreHardwareMonitor return every header it changed to its default mode.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_open) _pc.Close();
            _open = false;
            _controls.Clear();
            _updatedAt.Clear();
        }
    }
}
