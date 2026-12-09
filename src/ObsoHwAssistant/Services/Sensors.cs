using LibreHardwareMonitor.Hardware;

namespace ObsoHwAssistant.Services;

public sealed record Sample(
    DateTime Time,
    double? CpuTemp, double? CpuPower, double? CpuLoad,
    double? GpuTemp, double? GpuLoad,
    double? FanMax, IReadOnlyList<double> Fans);

/// <summary>
/// Reads sensors through LibreHardwareMonitorLib (needs admin + the PawnIO driver).
/// Only CPU, GPU and motherboard are enabled, which keeps each read cheap.
/// Not thread-safe: call Read() from one thread at a time.
/// </summary>
public sealed class Sensors : IDisposable
{
    readonly Computer _pc = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMotherboardEnabled = true };
    bool _open;
    public string? Error { get; private set; }

    public void Open()
    {
        try { _pc.Open(); _open = true; }
        catch (Exception e) { Error = e.Message; }
    }

    public Sample? Read()
    {
        if (!_open) return null;
        double? cpuT = null, cpuW = null, cpuL = null, gpuT = null, gpuL = null;
        var fans = new List<double>();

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
        }
        return new Sample(DateTime.Now, cpuT, cpuW, cpuL, gpuT, gpuL, fans.Count > 0 ? fans.Max() : null, fans);
    }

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
