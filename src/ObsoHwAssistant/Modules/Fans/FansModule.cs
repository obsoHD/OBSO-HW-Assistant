using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Fans;
using ObsoHwAssistant.Core;
using ObsoHwAssistant.Modules.Lighting;
using ObsoHwAssistant.Modules.Monitoring;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Modules.Fans;

/// <summary>Where a fan is connected.</summary>
public enum FanKind { Header, Hub }

/// <summary>A fan the app can drive, as found in the latest reading.</summary>
public sealed record FanInfo(string Id, string Name, string Where, FanKind Kind, double? Rpm, double? Duty);

/// <summary>A temperature a curve can follow.</summary>
public sealed record FanSource(string Id, string Name, double? Celsius);

/// <summary>
/// Fan control with curves: motherboard headers (LibreHardwareMonitor Control sensors) and fans on
/// open hubs that implement <see cref="IFanController"/>. Nothing is driven until the user switches a
/// fan to "OBSO controls"; on exit, sleep, crash or switch-off the fan goes back to BIOS/hub control.
/// <para>
/// All writes happen on the <see cref="FanController"/>'s own thread (1 Hz), never on the UI thread.
/// </para>
/// </summary>
public sealed class FansModule(AppController app) : AppModule(app)
{
    public const string ModuleId = "fans";
    public override string Id => ModuleId;
    public override string Name => "Fans";
    public override string Description => "Fan curves for motherboard and hub fans, following CPU, GPU or liquid temperature, with safe fallbacks.";

    /// <summary>Header channel adapter: one LibreHardwareMonitor Control sensor as an <see cref="IFanController"/>.</summary>
    sealed class HeaderFan(SensorHub hub, string controlId, string name) : IFanController, IFanChannelRelease
    {
        public string ControlId { get; } = controlId;
        public IReadOnlyList<FanChannel> Fans { get; } = [new(name, 0)];
        public bool TryReadRpm(Span<int> rpm) => false; // read through ReadFans with everything else
        public int TryReadTemperatures(Span<double> celsius) => 0;
        public void SetDuty(int fan, int percent) => hub.SetHeaderDuty(ControlId, Math.Clamp(percent, IFanController.MinimumDutyPercent, 100));
        public void RestoreAuto() => hub.RestoreHeader(ControlId);
        public void RestoreAuto(int fan) => hub.RestoreHeader(ControlId);
    }

    sealed record HubReading(FanHub Hub, int[] Rpm, double[] Temps, DateTime TakenUtc);

    FanController? _controller;
    SensorHub? _hub;
    FansPage? _page;
    readonly Dictionary<string, HeaderFan> _headerFans = new(StringComparer.Ordinal);
    volatile FanSensors? _latest;
    volatile IReadOnlyList<HubReading> _hubReadings = [];
    volatile IReadOnlyList<FanInfo> _fans = [];
    volatile IReadOnlyList<FanSource> _sources = [];
    string _fanKey = "";
    int _restoring;

    /// <summary>Fans found in the latest reading, headers first.</summary>
    public IReadOnlyList<FanInfo> Fans => _fans;
    /// <summary>Temperatures a curve can follow, CPU and GPU first.</summary>
    public IReadOnlyList<FanSource> Sources => _sources;
    public string? SensorError => _hub?.Error;
    public bool Paused => _controller?.IsPaused ?? false;

    /// <summary>Raised on the UI thread after each control tick (1 Hz).</summary>
    public event Action? Updated;

    public FanChannelStatus? StatusOf(string id) => _controller?.Status.FirstOrDefault(s => s.Id == id);

    protected override void OnStart()
    {
        _restoring = 0;
        _hub = App.Sensors.Acquire();
        _controller = new FanController();
        _controller.BeforeTick = Sample;
        _controller.Ticked += OnTicked;
        App.Lighting.FanHubsChanged += Sync;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _controller.Start();
    }

    protected override void OnStop()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        App.Lighting.FanHubsChanged -= Sync;
        var c = _controller;
        _controller = null;
        if (c is not null)
        {
            c.Ticked -= OnTicked;
            // Stops the thread and hands every fan back, off the UI thread (a stuck USB write must not freeze the app)
            if (!Task.Run(c.Dispose).Wait(TimeSpan.FromSeconds(5)))
                Trace.TraceWarning("Fan control didn't stop in time; closing the sensors restores the headers.");
        }
        _headerFans.Clear();
        _hub = null;
        App.Sensors.Release(); // closing LibreHardwareMonitor also restores every header it changed
        _latest = null;
        _hubReadings = [];
        _fans = [];
        _sources = [];
        _fanKey = "";
    }

    /// <summary>
    /// Crash and exit backstop: hands every fan back to BIOS/hub control and stops writing. Any thread,
    /// any number of times; waits at most a few seconds.
    /// </summary>
    public void EmergencyRestore()
    {
        if (Interlocked.Exchange(ref _restoring, 1) == 1) return;
        var c = _controller;
        if (c is null) return;
        try { Task.Run(c.RestoreAll).Wait(TimeSpan.FromSeconds(4)); }
#pragma warning disable CA1031 // crash path: nothing may throw from here
        catch (Exception) { }
#pragma warning restore CA1031
    }

    // ---- Control thread ------------------------------------------------------------------------

    /// <summary>Reads every sensor fan control needs (control thread, 1 Hz).</summary>
    void Sample()
    {
        var hub = _hub;
        if (hub is null) return;
        hub.EnsureOpen();
        _latest = hub.ReadFans();

        var readings = new List<HubReading>();
        foreach (var h in App.Lighting.FanHubs)
        {
            var rpm = new int[h.Fans.Fans.Count];
            var temps = new double[16];
            try
            {
                if (!h.Fans.TryReadRpm(rpm)) Array.Fill(rpm, -1);
                int n = h.Fans.TryReadTemperatures(temps);
                readings.Add(new HubReading(h, rpm, n < 0 ? [] : temps[..Math.Min(n, temps.Length)], DateTime.UtcNow));
            }
            catch (ObjectDisposedException) { /* closed by Lighting just now */ }
            catch (System.IO.IOException) { readings.Add(new HubReading(h, rpm, [], DateTime.UtcNow)); }
        }
        _hubReadings = readings;
        Catalog();
    }

    void Catalog()
    {
        var latest = _latest;
        var fans = new List<FanInfo>();
        var sources = new List<FanSource>
        {
            new("cpu.temp", "CPU", latest?.CpuTemp),
            new("gpu.temp", "GPU", latest?.GpuTemp),
        };
        if (latest is not null)
        {
            foreach (var h in latest.Headers)
                fans.Add(new FanInfo("mb:" + h.Id, h.Name, $"Motherboard · {h.Chip}", FanKind.Header, h.Rpm, h.Duty));
            foreach (var t in latest.BoardTemps)
                sources.Add(new FanSource(t.Id, $"Board: {t.Name}", t.Celsius));
        }
        foreach (var r in _hubReadings)
        {
            for (int i = 0; i < r.Hub.Fans.Fans.Count; i++)
                fans.Add(new FanInfo($"hub:{r.Hub.DeviceId}:{i}", r.Hub.Fans.Fans[i].Name, r.Hub.Name, FanKind.Hub, r.Rpm[i] >= 0 ? r.Rpm[i] : null, StatusOf($"hub:{r.Hub.DeviceId}:{i}")?.Duty));
            for (int i = 0; i < r.Temps.Length; i++)
                if (double.IsFinite(r.Temps[i]))
                    sources.Add(new FanSource($"hub:{r.Hub.DeviceId}:temp:{i}", $"{r.Hub.Name}: probe {i + 1}", r.Temps[i]));
        }
        _fans = fans;
        _sources = sources;
    }

    /// <summary>Latest reading of a source, with its time, for the safety rules. Called on the control thread.</summary>
    TemperatureReading? Read(string source)
    {
        if (source.StartsWith("hub:", StringComparison.Ordinal))
        {
            // hub:<device>:temp:<i>
            int cut = source.LastIndexOf(":temp:", StringComparison.Ordinal);
            if (cut < 0 || !int.TryParse(source.AsSpan(cut + 6), out int probe)) return null;
            var device = source[4..cut];
            var r = _hubReadings.FirstOrDefault(x => x.Hub.DeviceId == device);
            return r is not null && probe < r.Temps.Length && double.IsFinite(r.Temps[probe]) ? new TemperatureReading(r.Temps[probe], r.TakenUtc) : null;
        }
        if (_latest is not { } s) return null;
        double? v = source switch
        {
            "cpu.temp" => s.CpuTemp,
            "gpu.temp" => s.GpuTemp,
            _ => s.BoardTemps.FirstOrDefault(t => t.Id == source)?.Celsius,
        };
        return v is { } c ? new TemperatureReading(c, s.TakenUtc) : null;
    }

    void OnTicked()
    {
        // New fans showed up (first read, hub opened): apply the saved choices to them
        var key = string.Join("|", _fans.Select(f => f.Id));
        bool changed = key != _fanKey;
        _fanKey = key;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!IsRunning) return;
            if (changed) Sync();
            Updated?.Invoke();
        });
    }

    // ---- UI thread -----------------------------------------------------------------------------

    /// <summary>Makes the controller match the settings for every fan that's present. UI thread.</summary>
    void Sync()
    {
        var c = _controller;
        if (c is null || _hub is null) return;
        var present = _fans.ToDictionary(f => f.Id, StringComparer.Ordinal);
        var hubs = App.Lighting.FanHubs;
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in App.Settings.Fans.Channels)
        {
            if (!s.Controlled || !present.ContainsKey(s.Id)) continue;
            if (Target(s.Id, hubs) is not var (device, fan)) continue;
            wanted.Add(s.Id);
            var source = s.Source;
            c.Set(s.Id, device, fan, s.Curve(), () => Read(source));
        }
        foreach (var id in c.Ids)
            if (!wanted.Contains(id)) c.Remove(id);
    }

    (IFanController Device, int Fan)? Target(string id, IReadOnlyList<FanHub> hubs)
    {
        if (id.StartsWith("mb:", StringComparison.Ordinal))
        {
            var control = id[3..];
            if (!_headerFans.TryGetValue(control, out var h))
            {
                var name = _fans.FirstOrDefault(f => f.Id == id)?.Name ?? control;
                _headerFans[control] = h = new HeaderFan(_hub!, control, name);
            }
            return (h, 0);
        }
        if (id.StartsWith("hub:", StringComparison.Ordinal))
        {
            int cut = id.LastIndexOf(':');
            if (!int.TryParse(id.AsSpan(cut + 1), out int fan)) return null;
            var device = id[4..cut];
            var hub = hubs.FirstOrDefault(h => h.DeviceId == device);
            return hub is not null && fan < hub.Fans.Fans.Count ? (hub.Fans, fan) : null;
        }
        return null;
    }

    /// <summary>Saved choices for a fan (created on first use).</summary>
    public FanChannelSettings SettingsFor(string id)
    {
        var list = App.Settings.Fans.Channels;
        var s = list.FirstOrDefault(c => c.Id == id);
        if (s is null) list.Add(s = new FanChannelSettings { Id = id });
        return s;
    }

    /// <summary>Switches "OBSO controls" on or off for one fan. Off hands it back to BIOS/hub control.</summary>
    public void SetControlled(string id, bool on)
    {
        SettingsFor(id).Controlled = on;
        Changed();
    }

    public void SetSource(string id, string source)
    {
        SettingsFor(id).Source = source;
        Changed();
    }

    public void SetPreset(string id, FanPreset preset)
    {
        var s = SettingsFor(id);
        if (preset == FanPreset.Custom && s.Custom.Count < FanCurve.MinPoints)
            s.Custom = s.Curve().Points.Select(p => new FanPointSetting { Celsius = p.Celsius, Duty = p.Duty }).ToList();
        s.Preset = preset;
        Changed();
    }

    /// <summary>Applies edited custom points. Returns the problem if they don't make a valid curve (nothing changes then).</summary>
    public string? SetCustom(string id, IReadOnlyList<FanCurvePoint> points)
    {
        try { _ = new FanCurve(points); }
        catch (FanCurveException e) { return e.Message; }
        var s = SettingsFor(id);
        s.Custom = points.Select(p => new FanPointSetting { Celsius = p.Celsius, Duty = p.Duty }).ToList();
        s.Preset = FanPreset.Custom;
        Changed();
        return null;
    }

    void Changed()
    {
        Sync();
        App.SettingsEdited();
    }

    // ---- Sleep ---------------------------------------------------------------------------------

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        var c = _controller;
        if (c is null) return;
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            // Hand the fans back before the machine sleeps; the BIOS owns them across sleep and wake.
            // This is SystemEvents' own thread, so waiting here doesn't block the UI.
            c.Pause();
            var until = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < until && !c.PauseApplied) Thread.Sleep(20);
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume) c.Resume();
    }

    public override FrameworkElement CreatePage() => _page ??= new FansPage(App);
}
