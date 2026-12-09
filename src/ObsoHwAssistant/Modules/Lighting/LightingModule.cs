using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using ObsoHwAssistant.Core;

namespace ObsoHwAssistant.Modules.Lighting;

/// <summary>What the app is doing with one detected device.</summary>
public enum DeviceState { NoDriver, Off, Blocked, Lit, Failed }

/// <summary>
/// RGB lighting: themes, effects, the lighting engine and device drivers. Devices with a driver are
/// opened and painted by <see cref="LightingEngine"/>; devices another RGB program is using are left
/// alone and the user is told which program to close.
/// </summary>
public sealed class LightingModule(AppController app) : AppModule(app)
{
    public const string ModuleId = "lighting";
    public override string Id => ModuleId;
    public override string Name => "Lighting";
    public override string Description => "RGB themes and effects for keyboard, mouse, fans, GPU and case lights, without a heavyweight RGB suite.";

    LightingPage? _page;
    readonly DriverRegistry _drivers = Obso.HwAssistant.Drivers.BuiltInDrivers.CreateRegistry();
    LightingEngine? _engine;
    readonly Dictionary<string, ILightingDevice> _open = [];
    readonly Dictionary<string, string> _failed = [];
    readonly Dictionary<string, DeviceEntry> _openEntries = [];
    volatile IReadOnlyList<RgbApp> _conflicts = [];
    IReadOnlyList<RgbApp> _shownConflicts = [];
    int _ticks;
    // Set from SystemEvents' thread: lighting resumes only when the PC is both awake and unlocked.
    volatile bool _suspended, _locked;

    public ThemeLibrary Library { get; } = new();
    public List<FoundDevice> Devices { get; private set; } = [];
    /// <summary>Everything the last scan saw, for the hardware report.</summary>
    public SystemInventory? Inventory { get; private set; }
    public string? ScanError { get; private set; }
    /// <summary>Other RGB programs running right now.</summary>
    public IReadOnlyList<RgbApp> Conflicts => _conflicts;
    public EngineStats? Stats => _engine?.Stats;
    public event Action? DevicesChanged;

    public LightingTheme? ActiveTheme => (Library.Find(App.Settings.Lighting.ActiveThemeId) ?? Library.Themes.FirstOrDefault())?.Theme;

    protected override void OnStart()
    {
        try { Library.Load(); } catch (Exception e) { Library.Problems.Add(e.Message); }
        _engine = new LightingEngine { Fps = Math.Clamp(App.Settings.Lighting.Fps, 10, 60) };
        _engine.DeviceFailed += OnDeviceFailed;
        _engine.SetTheme(ActiveTheme);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        _ = RescanAsync();
    }

    protected override void OnStop()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        var engine = _engine;
        _engine = null;
        engine?.Dispose(); // stops the thread before the devices go away
        if (engine is null || engine.Stopped) CloseAll();
        else
        {
            // A device is stuck in a write and the thread is still in it: disposing now would pull
            // the device out from under it. Leave them; the process is going away anyway.
            Trace.TraceWarning("Lighting engine didn't stop in time; leaving {0} device(s) open.", _open.Count);
            _open.Clear();
            _openEntries.Clear();
        }
        Devices = [];
    }

    public async Task RescanAsync()
    {
        try
        {
            _conflicts = await Task.Run(FindConflicts);
            var inv = await Task.Run(DeviceScanner.Inventory);
            Inventory = inv;
            Devices = DeviceScanner.Match(inv);
            ScanError = null;
        }
        catch (Exception e) { Devices = []; ScanError = e.Message; }
        CloseMissing();
        Connect();
        DevicesChanged?.Invoke();
    }

    /// <summary>Opens every detected device that has a driver and isn't in use by another RGB program.</summary>
    void Connect()
    {
        if (_engine is null) return;
        foreach (var d in Devices)
        {
            var id = d.Entry.Id;
            if (_open.ContainsKey(id) || _failed.ContainsKey(id) || _drivers.For(d.Entry) is not { } driver) continue;
            if (!IsEnabled(d)) continue;
            if (RgbConflicts.For(d.Entry, _conflicts).Count > 0) continue;
            try
            {
                if (driver.Open(d.Entry, d.Device) is { } device) { _open[id] = device; _openEntries[id] = d.Entry; _engine.Attach(device); }
            }
            catch (Exception e) { _failed[id] = e.Message; }
        }
    }

    /// <summary>
    /// Lets go of every open device that a running RGB program now wants, so the two don't fight;
    /// it then shows as Blocked until that program is closed.
    /// </summary>
    void ReleaseBlocked(IReadOnlyList<RgbApp> running)
    {
        // Walk what's open, not the last scan: a device can be open but missing from a newer scan.
        foreach (var (id, entry) in _openEntries.ToList())
            if (RgbConflicts.For(entry, running).Count > 0) Close(id);
    }

    /// <summary>Closes open devices the latest scan no longer sees (unplugged, or the PC changed).</summary>
    void CloseMissing()
    {
        var present = Devices.Select(d => d.Entry.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _open.Keys.Where(id => !present.Contains(id)).ToList()) Close(id);
    }

    void Close(string id)
    {
        if (!_open.Remove(id, out var device)) return;
        _openEntries.Remove(id);
        _engine?.Detach(device); // waits out a frame in progress, so disposing next is safe
        try { device.Dispose(); } catch (Exception) { /* closing is best effort */ }
    }

    void CloseAll()
    {
        foreach (var d in _open.Values)
            try { d.Dispose(); } catch (Exception) { /* closing is best effort; the driver returns the device to its own mode */ }
        _open.Clear();
        _openEntries.Clear();
    }

    public DeviceState StateOf(FoundDevice d, out string detail)
    {
        var id = d.Entry.Id;
        if (_open.ContainsKey(id)) { detail = "Lit by OBSO HW Assistant."; return DeviceState.Lit; }
        if (_failed.TryGetValue(id, out var err)) { detail = $"Stopped after errors: {err}"; return DeviceState.Failed; }
        if (_drivers.For(d.Entry) is null) { detail = d.Entry.Notes; return DeviceState.NoDriver; }
        var blocking = RgbConflicts.For(d.Entry, _conflicts);
        if (blocking.Count > 0) { detail = $"{string.Join(" and ", blocking.Select(b => b.Name))} is using it. {blocking[0].Advice}"; return DeviceState.Blocked; }
        if (!IsEnabled(d)) { detail = "Driver ready. Switch it on to let OBSO HW Assistant control this device."; return DeviceState.Off; }
        detail = d.Entry.Notes;
        return DeviceState.NoDriver;
    }

    public bool HasDriver(FoundDevice d) => _drivers.For(d.Entry) is not null;

    public bool IsEnabled(FoundDevice d) => App.Settings.Lighting.EnabledDevices.Contains(d.Entry.Id);

    /// <summary>Switches OBSO's control of one device on or off.</summary>
    public void SetEnabled(FoundDevice d, bool on)
    {
        var list = App.Settings.Lighting.EnabledDevices;
        if (on && !list.Contains(d.Entry.Id)) list.Add(d.Entry.Id);
        if (!on)
        {
            list.Remove(d.Entry.Id);
            Close(d.Entry.Id);
        }
        _failed.Remove(d.Entry.Id);
        App.SettingsEdited();
        if (on) Connect();
        DevicesChanged?.Invoke();
    }

    void OnDeviceFailed(ILightingDevice device, Exception e) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            foreach (var (id, d) in _open.Where(p => ReferenceEquals(p.Value, device)).ToList())
            {
                _open.Remove(id);
                _openEntries.Remove(id);
                _failed[id] = e.Message;
                try { d.Dispose(); } catch (Exception) { /* already broken */ }
            }
            DevicesChanged?.Invoke();
        });

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) { _suspended = true; _engine?.Pause(blackout: true); }
        else if (e.Mode == PowerModes.Resume)
        {
            _suspended = false;
            // Waking up to the lock screen: stay dark until the user unlocks.
            if (!(_locked && App.Settings.Lighting.OffWhenLocked)) _engine?.Resume();
            Application.Current?.Dispatcher.BeginInvoke(() => _ = RescanAsync());
        }
    }

    void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock)
        {
            _locked = true;
            if (App.Settings.Lighting.OffWhenLocked) _engine?.Pause(blackout: true);
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock)
        {
            _locked = false;
            if (!_suspended) _engine?.Resume();
        }
    }

    static IReadOnlyList<RgbApp> FindConflicts()
    {
        var procs = Process.GetProcesses();
        try { return RgbConflicts.Running(procs.Select(p => p.ProcessName)); }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    /// <summary>Every ~15 s, re-checks which RGB programs are running (worker thread).</summary>
    public override void CollectInBackground()
    {
        if (_ticks++ % 5 == 0) _conflicts = FindConflicts();
    }

    public override void OnTick()
    {
        if (ActiveTheme is { } t) _engine?.SetSensor(SensorFor(t));
        var now = _conflicts;
        if (!now.SequenceEqual(_shownConflicts))
        {
            _shownConflicts = now;
            ReleaseBlocked(now); // a program was started: let it have the devices it wants
            Connect(); // a program was closed: devices it held are free now
            DevicesChanged?.Invoke();
        }
    }

    public void SetActive(string id)
    {
        App.Settings.Lighting.ActiveThemeId = id;
        App.SettingsEdited();
        _engine?.SetTheme(ActiveTheme);
    }

    /// <summary>Current reading for a theme's sensor key, normalised to 0..1, or null.</summary>
    public double? SensorFor(LightingTheme t)
    {
        if (t.Sensor is null || App.Monitoring.Last is not { } s) return null;
        return t.Normalize(s.Values.TryGetValue(t.Sensor, out var v) ? v : null);
    }

    /// <summary>A privacy-safe hardware summary to paste into a support request.</summary>
    public string HardwareReportText()
    {
        var inv = Inventory ?? new SystemInventory([], null, null);
        var version = typeof(LightingModule).Assembly.GetName().Version?.ToString(3) ?? "?";
        return HardwareReport.Build(inv, Devices.Select(d => (d.Entry, d.Device)), _conflicts,
            $"{Environment.OSVersion.Version}", version);
    }

    public override FrameworkElement CreatePage() => _page ??= new LightingPage(App);
}
