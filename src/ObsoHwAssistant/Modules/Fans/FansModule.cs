using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using LibreHardwareMonitor.Hardware;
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
/// fan to "OBSO controls"; on exit, sleep, session end, crash or switch-off the fan goes back to
/// BIOS/hub control.
/// <para>
/// All writes happen on the <see cref="FanController"/>'s own thread (1 Hz), never on the UI thread.
/// The thread only runs while a fan is controlled or the Fans page is open; otherwise the module is
/// idle (no sensor reads at all).
/// </para>
/// </summary>
public sealed class FansModule(AppController app) : AppModule(app)
{
    public const string ModuleId = "fans";
    public override string Id => ModuleId;
    public override string Name => "Fans";
    public override string Description => "Fan curves for motherboard and hub fans, following CPU, GPU or liquid temperature, with safe fallbacks.";

    /// <summary>The page shows "stalled" when the last control tick is older than this.</summary>
    public static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(5);

    /// <summary>
    /// One motherboard header as an <see cref="IFanController"/>. Keeps the LibreHardwareMonitor
    /// control object it was made with, so a restore never silently does nothing. Refuses writes once
    /// closed (after an emergency restore or stop).
    /// </summary>
    sealed class HeaderFan(SensorHub hub, IControl control, string name) : IFanController, IFanChannelRelease
    {
        volatile bool _closed;
        double _minimum = FanCurve.MinimumDuty;
        public IControl Control { get; } = control;
        public IReadOnlyList<FanChannel> Fans { get; } = [new(name, 0)];
        /// <summary>Floor for this header: 20 %, or 70 % for a pump.</summary>
        public double Minimum { get => Volatile.Read(ref _minimum); set => Volatile.Write(ref _minimum, value); }
        public void Close() => _closed = true;
        public bool TryReadRpm(Span<int> rpm) => false; // read through ReadFans with everything else
        public int TryReadTemperatures(Span<double> celsius) => 0;
        public void SetDuty(int fan, int percent)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            hub.SetControl(Control, percent, Minimum);
        }
        public void RestoreAuto() => hub.RestoreControl(Control);
        public void RestoreAuto(int fan) => hub.RestoreControl(Control);
    }

    /// <summary>A hub's fans, with the same write guard and per-fan floor as <see cref="HeaderFan"/>. The hub driver serialises access.</summary>
    sealed class GuardedHub(IFanController inner) : IFanController
    {
        volatile bool _closed;
        readonly double[] _minimum = Enumerable.Repeat(FanCurve.MinimumDuty, inner.Fans.Count).ToArray();
        public IReadOnlyList<FanChannel> Fans => inner.Fans;
        public void SetMinimum(int fan, double value) { if ((uint)fan < (uint)_minimum.Length) Volatile.Write(ref _minimum[fan], value); }
        public void Close() => _closed = true;
        public bool TryReadRpm(Span<int> rpm) => inner.TryReadRpm(rpm);
        public int TryReadTemperatures(Span<double> celsius) => inner.TryReadTemperatures(celsius);
        public void SetDuty(int fan, int percent)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            double min = (uint)fan < (uint)_minimum.Length ? Volatile.Read(ref _minimum[fan]) : FanCurve.MinimumDuty;
            inner.SetDuty(fan, Math.Clamp(percent, (int)Math.Ceiling(min), 100));
        }
        public void RestoreAuto() => inner.RestoreAuto();
    }

    sealed record HubReading(FanHub Hub, int[] Rpm, double[] Temps, DateTime TakenUtc);

    FanController? _controller;
    SensorHub? _hub;
    FansPage? _page;
    readonly Dictionary<string, HeaderFan> _headerFans = new(StringComparer.Ordinal);
    // Adapters are closed for good by CloseAdapters (stop, emergency restore), so each start gets new
    // ones: a reused closed adapter would refuse every write after Fans off → on.
    ConditionalWeakTable<IFanController, GuardedHub> _guardedHubs = [];
    readonly object _markerGate = new();
    bool _markerSet;
    volatile FanSensors? _latest;
    volatile IReadOnlyList<HubReading> _hubReadings = [];
    volatile IReadOnlyList<FanInfo> _fans = [];
    volatile IReadOnlyList<FanSource> _sources = [];
    string _fanKey = "";
    int _restoring;
    bool _pageVisible;
    DateTime _startedUtc;

    /// <summary>Fans found in the latest reading, headers first.</summary>
    public IReadOnlyList<FanInfo> Fans => _fans;
    /// <summary>Temperatures a curve can follow, CPU and GPU first.</summary>
    public IReadOnlyList<FanSource> Sources => _sources;
    public string? SensorError => _hub?.Error;
    /// <summary>The motherboard sensors have been read at least once since the page opened, so an empty list means "none found".</summary>
    public bool HasReading => _latest is not null;
    public bool Paused => _controller?.IsPaused ?? false;
    /// <summary>Couldn't record that fans are under control, so none are taken. Shown on the page.</summary>
    public string? MarkerError { get; private set; }

    /// <summary>
    /// The app was closed last time while it controlled fans (killed, power loss, hung): fan control
    /// stays off until the user dismisses the warning. See docs/fans.md.
    /// </summary>
    public bool UncleanExit { get; private set; }

    /// <summary>The control thread is running but hasn't finished a tick for <see cref="StallAfter"/>.</summary>
    public bool Stalled
    {
        get
        {
            var c = _controller;
            if (c is null || !c.IsRunning || c.Released) return false; // released: stopped on purpose, not stalled
            var last = c.LastTickUtc ?? _startedUtc;
            if (last < _startedUtc) last = _startedUtc;
            return DateTime.UtcNow - last > StallAfter;
        }
    }

    /// <summary>Raised on the UI thread after each control tick (1 Hz while active).</summary>
    public event Action? Updated;

    public FanChannelStatus? StatusOf(string id) => _controller?.Status.FirstOrDefault(s => s.Id == id);

    protected override void OnStart()
    {
        _restoring = 0;
        StoppedForSessionEnd = false;
        _guardedHubs = [];
        _headerFans.Clear();
        UncleanExit = FanControlMarker.Exists;
        if (UncleanExit) _markerSet = true; // it's there: only the user's dismissal removes it
        _hub = App.Sensors.Acquire();
        _controller = new FanController();
        _controller.BeforeTick = Sample;
        _controller.Ticked += OnTicked;
        App.Lighting.FanHubsChanged += Sync;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        UpdateActivity();
    }

    protected override void OnStop()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        App.Lighting.FanHubsChanged -= Sync;
        var c = _controller;
        _controller = null;
        if (c is not null)
        {
            c.Ticked -= OnTicked;
            CloseAdapters();
            // Stops the thread and hands every fan back, off the UI thread (a stuck write must not freeze the app)
            if (Task.Run(c.Dispose).Wait(TimeSpan.FromSeconds(5))) ClearMarkerIfIdle(c, released: true);
            else Trace.TraceWarning("Fan control didn't stop in time; closing the sensors restores the headers.");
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
    /// Crash, exit and session-end backstop: hands every fan back to BIOS/hub control and stops writing
    /// for the rest of this run. Any thread, any number of times; returns within a few seconds and does
    /// the writes on a worker thread.
    /// </summary>
    public void EmergencyRestore()
    {
        if (Interlocked.Exchange(ref _restoring, 1) == 1) return;
        var c = _controller;
        if (c is null) return;
        try
        {
            CloseAdapters();
            if (Task.Run(c.RestoreAll).Wait(TimeSpan.FromSeconds(4))) ClearMarkerIfIdle(c, released: true);
            c.StopThread(); // nothing left for it to do
        }
#pragma warning disable CA1031 // crash path: nothing may throw from here
        catch (Exception) { }
#pragma warning restore CA1031
    }

    /// <summary>After this, no adapter writes again, even from a tick that's stuck in a driver call.</summary>
    void CloseAdapters()
    {
        foreach (var h in _headerFans.Values.ToList()) h.Close();
        foreach (var (_, g) in _guardedHubs) g.Close();
    }

    void OnSessionEnding(object? sender, SessionEndingEventArgs e) => SessionEnding();

    /// <summary>
    /// Windows started signing out or shutting down: hand every fan back now, synchronously. If the
    /// sign-out is then cancelled, fan control stays stopped for this run and the page says so.
    /// </summary>
    public void SessionEnding()
    {
        StoppedForSessionEnd = true;
        EmergencyRestore();
    }

    /// <summary>Fan control was stopped because Windows started signing out (and the app kept running).</summary>
    public bool StoppedForSessionEnd { get; private set; }

    // ---- Activity --------------------------------------------------------------------------------

    /// <summary>The Fans page tells the module when it's on screen (sampling runs while it is).</summary>
    public void SetPageVisible(bool visible)
    {
        _pageVisible = visible;
        UpdateActivity();
    }

    /// <summary>
    /// Runs the control thread only while something needs it: the page is open, a fan is (or should be)
    /// under control, or a fan still has to be handed back. UI thread.
    /// </summary>
    void UpdateActivity()
    {
        var c = _controller;
        if (c is null || c.Released) return;
        bool wantsControl = !UncleanExit && App.Settings.Fans.Channels.Any(s => s.Controlled);
        if (_pageVisible || wantsControl || !c.IsIdle)
        {
            if (!c.IsRunning) { _startedUtc = DateTime.UtcNow; c.Start(); }
        }
        else c.StopThread();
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
            catch (IOException) { readings.Add(new HubReading(h, rpm, [], DateTime.UtcNow)); }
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
        if (_controller is { } c) ClearMarkerIfIdle(c, released: false);
        // New fans showed up (first read, hub opened): apply the saved choices to them
        var key = string.Join("|", _fans.Select(f => f.Id));
        bool changed = key != _fanKey;
        _fanKey = key;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!IsRunning) return;
            if (changed) Sync();
            UpdateActivity();
            Updated?.Invoke();
        });
    }

    /// <summary>Deletes the marker once every fan has been handed back (control thread or after stop).</summary>
    void ClearMarkerIfIdle(FanController c, bool released)
    {
        lock (_markerGate)
        {
            if (!_markerSet || UncleanExit) return;
            if (!released && !c.IsIdle) return;
            try { FanControlMarker.Clear(); _markerSet = false; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* try again next tick */ }
        }
    }

    // ---- UI thread -----------------------------------------------------------------------------

    /// <summary>Makes the controller match the settings for every fan that's present. UI thread.</summary>
    void Sync()
    {
        var c = _controller;
        if (c is null || _hub is null || c.Released) return;
        var present = _fans.ToDictionary(f => f.Id, StringComparer.Ordinal);
        var hubs = App.Lighting.FanHubs;
        var wanted = new List<(FanChannelSettings S, IFanController Device, int Fan, bool Pump)>();
        if (!UncleanExit)
        {
            foreach (var s in App.Settings.Fans.Channels)
            {
                if (!s.Controlled || !present.TryGetValue(s.Id, out var info)) continue;
                if (Target(s.Id, hubs) is not var (device, fan)) continue;
                wanted.Add((s, device, fan, IsPump(s.Id, info.Name)));
            }
        }

        lock (_markerGate)
        {
            if (wanted.Count > 0 && !_markerSet)
            {
                // Recorded before the first write, so a run that ends without handing back is noticed next time
                try { FanControlMarker.Set(); _markerSet = true; MarkerError = null; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    MarkerError = $"Fan control is off: couldn't write {e.Message}";
                    wanted.Clear();
                }
            }
            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (s, device, fan, pump) in wanted)
            {
                double floor = pump ? FanCurve.PumpMinimumDuty : FanCurve.MinimumDuty;
                if (device is HeaderFan h) h.Minimum = floor;
                if (device is GuardedHub g) g.SetMinimum(fan, floor);
                var source = s.Source;
                c.Set(s.Id, device, fan, s.Curve(pump), () => Read(source), floor);
                keep.Add(s.Id);
            }
            foreach (var id in c.Ids)
                if (!keep.Contains(id)) c.Remove(id);
        }
        UpdateActivity();
    }

    (IFanController Device, int Fan)? Target(string id, IReadOnlyList<FanHub> hubs)
    {
        if (id.StartsWith("mb:", StringComparison.Ordinal))
        {
            var controlId = id[3..];
            if (!_headerFans.TryGetValue(controlId, out var h))
            {
                if (_hub!.FindControl(controlId) is not { } control) return null; // not seen yet: don't control it
                var name = _fans.FirstOrDefault(f => f.Id == id)?.Name ?? controlId;
                _headerFans[controlId] = h = new HeaderFan(_hub, control, name);
            }
            return (h, 0);
        }
        if (id.StartsWith("hub:", StringComparison.Ordinal))
        {
            int cut = id.LastIndexOf(':');
            if (!int.TryParse(id.AsSpan(cut + 1), out int fan)) return null;
            var device = id[4..cut];
            var hub = hubs.FirstOrDefault(h => h.DeviceId == device);
            if (hub is null || fan >= hub.Fans.Fans.Count) return null;
            return (_guardedHubs.GetValue(hub.Fans, f => new GuardedHub(f)), fan);
        }
        return null;
    }

    /// <summary>"This is a pump": the user's choice, else guessed from the name ("Pump", "AIO", "W_PUMP+").</summary>
    public bool IsPump(string id, string? name = null)
    {
        var s = App.Settings.Fans.Channels.FirstOrDefault(c => c.Id == id);
        return s?.IsPump ?? FanPresets.LooksLikePump(name ?? _fans.FirstOrDefault(f => f.Id == id)?.Name);
    }

    /// <summary>Saved choices for a fan (created on first use).</summary>
    public FanChannelSettings SettingsFor(string id)
    {
        var list = App.Settings.Fans.Channels;
        var s = list.FirstOrDefault(c => c.Id == id);
        if (s is null) list.Add(s = new FanChannelSettings { Id = id });
        return s;
    }

    /// <summary>The curve a fan runs (or would run): its preset or custom points, at the pump floor if it's a pump.</summary>
    public FanCurve CurveFor(string id) => SettingsFor(id).Curve(IsPump(id));

    /// <summary>Switches "OBSO controls" on or off for one fan. Off hands it back to BIOS/hub control.</summary>
    public void SetControlled(string id, bool on)
    {
        if (on && UncleanExit) return; // the warning must be dismissed first
        SettingsFor(id).Controlled = on;
        Changed();
    }

    public void SetPump(string id, bool pump)
    {
        SettingsFor(id).IsPump = pump;
        Changed();
    }

    /// <summary>The user read the unclean-exit warning: fan control may be used again.</summary>
    public void DismissUncleanExit()
    {
        lock (_markerGate)
        {
            try { FanControlMarker.Clear(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MarkerError = $"Couldn't remove the marker file: {e.Message}"; return; }
            _markerSet = false;
            UncleanExit = false;
        }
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
            s.Custom = CurveFor(id).Points.Select(p => new FanPointSetting { Celsius = p.Celsius, Duty = p.Duty }).ToList();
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
            // Hand the fans back before the machine sleeps. Pause wakes the control thread at once and it
            // does the writes (normally within milliseconds). SystemEvents raises this on the UI thread,
            // which must not block, and waiting on another thread wouldn't hold Windows back either, so
            // the hand-back isn't guaranteed to finish before suspend: see docs/fans.md ("Sleep").
            c.Pause();
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume) c.Resume();
    }

    public override FrameworkElement CreatePage() => _page ??= new FansPage(App);
}
