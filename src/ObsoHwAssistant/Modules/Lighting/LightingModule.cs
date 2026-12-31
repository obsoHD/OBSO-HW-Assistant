using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Obso.HwAssistant.Drivers.Diagnostics;
using Obso.HwAssistant.Drivers.Nvidia;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using ObsoHwAssistant.Core;

namespace ObsoHwAssistant.Modules.Lighting;

/// <summary>An open device that also drives fans (e.g. the Corsair iCUE LINK hub).</summary>
/// <param name="DeviceId">Device database id.</param>
/// <param name="Name">Name to show.</param>
/// <param name="Fans">The open driver itself; the driver serialises access internally.</param>
public sealed record FanHub(string DeviceId, string Name, IFanController Fans);

/// <summary>What the app is doing with one detected device.</summary>
public enum DeviceState { NoDriver, Off, Blocked, Lit, Failed }

/// <summary>
/// RGB lighting: themes, effects, the lighting engine and device drivers. Devices with a driver are
/// opened and painted by <see cref="LightingEngine"/>; devices another RGB program is using are left
/// alone and the user is told which program to close.
/// <para>
/// Threading: all of this class's state (<c>_open</c>, <c>_openEntries</c>, <c>_opening</c>,
/// <c>_failed</c>, <see cref="Devices"/>) lives on the UI thread. Opening and disposing devices talks
/// to hardware and can take a second or more, so that work runs on one background worker
/// (<see cref="DeviceWorker"/>) one job at a time, and its results are handed back to the UI thread.
/// </para>
/// </summary>
public sealed class LightingModule(AppController app) : AppModule(app)
{
    public const string ModuleId = "lighting";
    public override string Id => ModuleId;
    public override string Name => "Lighting";
    public override string Description => "RGB themes and effects for keyboard, mouse, fans, GPU and case lights, without a heavyweight RGB suite.";

    /// <summary>How long stopping the module waits for opens and closes still in progress.</summary>
    static readonly TimeSpan StopWait = TimeSpan.FromSeconds(3);

    LightingPage? _page;
    readonly DriverRegistry _drivers = Obso.HwAssistant.Drivers.BuiltInDrivers.CreateRegistry(() => app.Settings.Lighting.AllowUntestedDrivers);
    readonly DeviceWorker _worker = new();
    // Read by the worker to notice that the module stopped while a device was opening.
    volatile LightingEngine? _engine;
    readonly Dictionary<string, ILightingDevice> _open = [];
    readonly Dictionary<string, string> _failed = [];
    readonly Dictionary<string, DeviceEntry> _openEntries = [];
    /// <summary>
    /// Devices whose open is queued or running, so a second Connect doesn't open them again. Each has a
    /// ticket that is cancelled when the device stops being wanted before the open has run.
    /// </summary>
    readonly Dictionary<string, PendingOpen> _opening = new(StringComparer.Ordinal);
    volatile IReadOnlyList<RgbApp> _conflicts = [];
    IReadOnlyList<RgbApp> _shownConflicts = [];
    /// <summary>Windows Dynamic Lighting as last read: the global switch and each LampArray device's own switch.</summary>
    volatile DynamicLightingState _dynamicLighting = DynamicLightingState.None;
    DynamicLightingState _shownDynamicLighting = DynamicLightingState.None;
    /// <summary>What the keep-off guard stopped or closed in the last poll, for a notice on the UI thread.</summary>
    volatile IReadOnlyList<string> _keptOff = [];
    int _ticks;
    // Set from SystemEvents' thread (sleep, lock) and the UI thread (screen): lighting runs only while
    // none of the reasons to be dark applies. See UpdateDark.
    volatile bool _suspended, _locked, _screenOff;
    readonly Lock _darkGate = new();
    bool? _darkApplied;

    public ThemeLibrary Library { get; } = new();
    public List<FoundDevice> Devices { get; private set; } = [];
    /// <summary>Everything the last scan saw, for the hardware report.</summary>
    public SystemInventory? Inventory { get; private set; }
    public string? ScanError { get; private set; }
    /// <summary>Other RGB programs running right now.</summary>
    public IReadOnlyList<RgbApp> Conflicts => _conflicts;

    /// <summary>True if Windows' Dynamic Lighting drives this device, so OBSO leaves it alone.</summary>
    public bool DynamicLightingControls(DeviceEntry entry)
    {
        var dl = _dynamicLighting;
        return DynamicLighting.Controls(entry, dl.Global, dl.Devices);
    }

    /// <summary>Detected devices with a usable driver that Windows' Dynamic Lighting drives.</summary>
    public IReadOnlyList<FoundDevice> DevicesHeldByDynamicLighting() =>
        Devices.Where(d => UsableDriver(d.Entry) is not null && DynamicLightingControls(d.Entry)).ToList();
    public EngineStats? Stats => _engine?.Stats;
    public event Action? DevicesChanged;

    volatile FanHub[] _fanHubs = [];
    /// <summary>
    /// Open devices that drive fans, for the Fans module. Snapshot, safe to read from any thread;
    /// rebuilt on the UI thread whenever a device is kept open or let go, always before its dispose is
    /// queued, so fan control lets go first. Disposing a device hands its fans back to the device, and
    /// calls on it then throw ObjectDisposedException.
    /// </summary>
    public IReadOnlyList<FanHub> FanHubs => _fanHubs;
    /// <summary>Raised on the UI thread when <see cref="FanHubs"/> changes.</summary>
    public event Action? FanHubsChanged;

    /// <summary>UI thread: rebuilds <see cref="FanHubs"/> from the open devices and tells the Fans module if it changed.</summary>
    void PublishFanHubs()
    {
        var hubs = _open.Where(p => p.Value is IFanController f && f.Fans.Count > 0)
            .Select(p => new FanHub(p.Key, _openEntries.TryGetValue(p.Key, out var e) ? $"{e.Vendor} {e.Product}" : p.Value.Name, (IFanController)p.Value))
            .ToArray();
        if (hubs.Length == _fanHubs.Length && hubs.Zip(_fanHubs).All(z => ReferenceEquals(z.First.Fans, z.Second.Fans))) return;
        _fanHubs = hubs;
        FanHubsChanged?.Invoke();
    }

    public LightingTheme? ActiveTheme => (Library.Find(App.Settings.Lighting.ActiveThemeId) ?? Library.Themes.FirstOrDefault())?.Theme;

    // Per-game theme in use right now (UI thread), or null. See ApplyGameTheme.
    string? _gameThemeId;
    readonly GameThemeOverride _gameOverride = new();
    /// <summary>The theme the running game asked for, while it runs.</summary>
    public LightingTheme? GameTheme => _gameThemeId is { } id ? Library.Find(id)?.Theme : null;
    /// <summary>What the lights show: the game's theme while one with a theme runs, else the active theme.</summary>
    public LightingTheme? EffectiveTheme => _composed ?? GameTheme ?? ActiveTheme;

    // A theme the effect gallery is showing on the devices while its edits settle, before it is saved
    // (UI thread). Cleared by any explicit pick (SetActive).
    LightingTheme? _composed;

    /// <summary>
    /// Shows a theme composed in the effect gallery on the devices at once, without saving it (UI
    /// thread). Like a pick, it wins over a running game's theme. Save it with <see cref="SaveComposed"/>.
    /// </summary>
    public void ShowComposed(LightingTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        _gameOverride.UserPicked();
        _gameThemeId = null;
        _composed = theme;
        _engine?.SetTheme(theme);
        if (SensorFor(theme) is { } v) _engine?.SetSensor(v);
    }

    /// <summary>Saves a composed theme into the user's themes folder and makes it the active theme. Throws <see cref="ThemeException"/>.</summary>
    public void SaveComposed(LightingTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        Library.Install(System.Text.Encoding.UTF8.GetBytes(ThemeFile.Serialize(theme)));
        SetActive(theme.Id);
    }

    /// <summary>The open device for a detected one, or null (UI thread).</summary>
    public ILightingDevice? OpenDevice(FoundDevice d) => _open.TryGetValue(d.Entry.Id, out var device) ? device : null;

    /// <summary>Open devices in the order the engine paints (and arranges) them.</summary>
    public IReadOnlyList<ILightingDevice> EngineDevices => _engine?.Devices ?? [];

    /// <summary>Asks the engine to keep a copy of each frame for the stage (cheap; off while the page is hidden).</summary>
    public void MirrorFrames(bool on)
    {
        if (_engine is { } e && e.MirrorFrames != on) e.MirrorFrames = on;
    }

    /// <summary>The colours last sent to one zone, see <see cref="LightingEngine.CopyFrame"/>. No allocation.</summary>
    public bool CopyFrame(ILightingDevice device, int zone, Span<Rgb> into) => _engine?.CopyFrame(device, zone, into) ?? false;

    // ── Key calibration (#60) ──────────────────────────────────────────────────

    /// <summary>
    /// The open device of a keyboard that can be calibrated (it has a built-in key layout whose matrix
    /// is the one the device is driven with, and OBSO is lighting it), or null. UI thread.
    /// </summary>
    public ILightingDevice? CalibratableDevice(FoundDevice d)
    {
        if (d.Entry.Kind != DeviceKind.Keyboard || DeviceScanner.BuiltInLayoutFor(d.Entry) is not { } layout) return null;
        return OpenDevice(d) is { } device && device.Zones.Count > 0 && device.Zones[0].LedCount == layout.Matrix.Rows * layout.Matrix.Cols ? device : null;
    }

    /// <summary>True when the keyboard's driver can try one LED row past its built-in layout (see <see cref="IMatrixRowProbe"/>).</summary>
    public bool CanProbeExtraRow(FoundDevice d) =>
        CalibratableDevice(d) is IMatrixRowProbe p && DeviceScanner.BuiltInLayoutFor(d.Entry) is { } l && p.Rows == l.Matrix.Rows && p.Columns == l.Matrix.Cols;

    /// <summary>
    /// Sends the row past the keyboard's matrix once, black, and returns the device's answer (null if it
    /// can't be probed). Runs on the device worker, between frames; nothing is saved on the device.
    /// </summary>
    public Task<RowProbeResult?> ProbeExtraRowAsync(FoundDevice d)
    {
        var engine = _engine;
        if (engine is null || !CanProbeExtraRow(d) || CalibratableDevice(d) is not { } device) return Task.FromResult<RowProbeResult?>(null);
        var done = new TaskCompletionSource<RowProbeResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _worker.Post(() =>
        {
            try { done.SetResult(engine.ProbeExtraRow(device)); }
            catch (Exception e) { done.SetException(e); }
        });
        return done.Task;
    }

    /// <summary>
    /// Starts lighting one matrix cell of the keyboard at a time instead of the theme (see
    /// <see cref="LightingEngine.BeginCalibration"/>). Other devices keep the theme. False if the
    /// keyboard isn't lit by OBSO or a calibration is already running.
    /// </summary>
    public bool BeginCalibration(FoundDevice d, bool extraRow) =>
        _engine is { } e && CalibratableDevice(d) is { } device && e.BeginCalibration(device, extraRow && CanProbeExtraRow(d));

    /// <summary>The cell to light (row * columns + column; the extra row continues after the last); -1 for none.</summary>
    public void SetCalibrationCell(int index) => _engine?.SetCalibrationCell(index);

    /// <summary>Ends a calibration: the keyboard goes back to the theme.</summary>
    public void EndCalibration() => _engine?.EndCalibration();

    /// <summary>Which layout a keyboard uses and whether it was calibrated on this PC.</summary>
    public static ChosenLayout LayoutOf(FoundDevice d) => DeviceScanner.ChosenLayoutFor(d.Entry);

    /// <summary>
    /// Saves a calibrated layout for this PC (%APPDATA%\ObsoHwAssistant\layouts, through SafeFile) and
    /// uses it at once. Throws <see cref="System.IO.IOException"/> or <see cref="KeyLayoutException"/> if it can't.
    /// </summary>
    public void SaveCalibratedLayout(FoundDevice d, KeyLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (DeviceScanner.BuiltInLayoutFor(d.Entry) is not { } shipped || shipped.Id != layout.Id)
            throw new KeyLayoutException("This layout isn't for that keyboard.");
        KeyLayoutOverrides.Save(Services.AppSettings.Root, DeviceScanner.UserLayoutsFolder, layout);
        LayoutChanged(d.Entry);
    }

    /// <summary>Removes the layout calibrated on this PC, so the built-in one is used again.</summary>
    public void ResetLayout(FoundDevice d)
    {
        if (d.Entry.Layout is not { } id || !KeyLayoutFile.IsValidId(id)) return;
        KeyLayoutOverrides.Delete(Services.AppSettings.Root, DeviceScanner.UserLayoutsFolder, id);
        LayoutChanged(d.Entry);
    }

    /// <summary>A keyboard's layout file changed: read it again and give open devices that use it their new positions.</summary>
    void LayoutChanged(DeviceEntry entry)
    {
        if (entry.Layout is not { } id) return;
        DeviceScanner.ForgetChosenLayout(id);
        if (_engine is { } engine)
            foreach (var (openId, openEntry) in _openEntries)
                if (openEntry.Layout == id && _open.TryGetValue(openId, out var device))
                    engine.SetGeometry(device, DeviceGeometry.For(openEntry, device.Zones, DeviceScanner.LayoutFor(openEntry)));
        DevicesChanged?.Invoke();
    }

    /// <summary>Set while the Lighting page is open, so a game can be picked up and given a theme.</summary>
    public bool WatchGames { get; set; }
    /// <summary>Game detection is needed: a game has a theme, or the page wants to show the running game.</summary>
    public bool WantsGames => WatchGames || App.Settings.Lighting.GameThemes.Count > 0;

    protected override void OnStart()
    {
        try { Library.Load(); } catch (Exception e) { Library.Problems.Add(e.Message); }
        _engine = new LightingEngine { Fps = Math.Clamp(App.Settings.Lighting.Fps, 10, 60) };
        _engine.DeviceFailed += OnDeviceFailed;
        _gameThemeId = null;
        _composed = null;
        _gameOverride.Reset();
        _engine.SetTheme(ActiveTheme);
        _engine.SetLockState(ReadLockState());
        _lockPoll ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => _engine?.SetLockState(ReadLockState()), Dispatcher.CurrentDispatcher);
        _lockPoll.Start();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        App.SystemWindow.ScreenChanged += OnScreenChanged;
        _screenOff = !App.SystemWindow.ScreenOn;
        lock (_darkGate) _darkApplied = null;
        UpdateDark();
        ApplySchedule();
        _ = RescanAsync();
    }

    protected override void OnStop()
    {
        _lockPoll?.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        // Fan control lets go of hub fans before any device is disposed
        _fanHubs = [];
        FanHubsChanged?.Invoke();
        App.SystemWindow.ScreenChanged -= OnScreenChanged;
        var engine = _engine;
        _engine = null; // opens that finish from now on see this and dispose their device
        engine?.Dispose(); // stops the thread before the devices go away
        if (engine is null || engine.Stopped)
        {
            foreach (var d in _open.Values) _worker.Post(() => DisposeQuietly(d));
        }
        else
        {
            // A device is stuck in a write and the thread is still in it: disposing now would pull
            // the device out from under it. Leave them; the process is going away anyway.
            Trace.TraceWarning("Lighting engine didn't stop in time; leaving {0} device(s) open.", _open.Count);
        }
        _open.Clear();
        _openEntries.Clear();
        foreach (var id in _opening.Keys.ToList()) CancelOpen(id); // queued opens are skipped, not run
        Devices = [];
        // Give queued opens and closes a moment to finish, so devices are handed back to their own mode.
        if (!_worker.WaitIdle(StopWait))
            Trace.TraceWarning("Lighting devices were still opening or closing after {0} s.", StopWait.TotalSeconds);
    }

    public async Task RescanAsync()
    {
        try
        {
            await Task.Run(PollConflicts);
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

    /// <summary>
    /// True if this device should be opened right now: it has a usable driver, the user switched it
    /// on, no other RGB program wants it, and the module is running.
    /// </summary>
    bool Wanted(FoundDevice d) =>
        _engine is not null && UsableDriver(d.Entry) is not null && IsEnabled(d) && RgbConflicts.For(d.Entry, _conflicts).Count == 0
        && !DynamicLightingControls(d.Entry);

    /// <summary>
    /// The driver for an entry, or null if there is none or it must not be used yet. An entry whose
    /// support is still "planned" is never opened, even when a driver exists and the user switched the
    /// device on: its driver hasn't been tested on real hardware. The hidden developer setting
    /// <see cref="Services.LightingSettings.AllowUntestedDrivers"/> lifts this for hardware tests (and
    /// also lets the Corsair LINK hub driver keep a hub with children it doesn't know, which its cooling
    /// guard otherwise refuses).
    /// </summary>
    IDeviceDriver? UsableDriver(DeviceEntry entry)
    {
        if (entry.Support == SupportLevel.Planned && !App.Settings.Lighting.AllowUntestedDrivers) return null;
        return _drivers.For(entry);
    }

    /// <summary>
    /// Queues an open for every detected device that is wanted and isn't open, opening or failed.
    /// Returns at once; each device is attached when its open finishes (see <see cref="Opened"/>).
    /// <para>
    /// Each queued open carries a <see cref="PendingOpen"/> ticket. Switching the device off,
    /// another RGB program claiming it, the device disappearing from a scan, or the module stopping
    /// cancels the ticket (<see cref="CancelOpen"/>); the worker then skips <c>driver.Open</c>
    /// entirely, or, if the open was already running, disposes the device right there. This logic
    /// lives in the WPF app, which has no test project; the rules are kept small so they can be read
    /// and checked here.
    /// </para>
    /// </summary>
    void Connect()
    {
        if (_engine is null) return;
        foreach (var d in Devices)
        {
            var id = d.Entry.Id;
            if (_open.ContainsKey(id) || _opening.ContainsKey(id) || _failed.ContainsKey(id)) continue;
            if (!Wanted(d) || UsableDriver(d.Entry) is not { } driver) continue;

            var ticket = new PendingOpen(d.Entry);
            _opening[id] = ticket;
            var found = d;
            var engine = _engine;
            _worker.Post(() =>
            {
                // Worker thread: talk to the hardware, then hand the result to the UI thread.
                if (ticket.Cancelled || !ReferenceEquals(engine, _engine)) return; // no longer wanted: don't touch the device
                ILightingDevice? device = null;
                string? error = null;
                try { device = driver.Open(found.Entry, found.Device); }
                catch (Exception e) { error = e.Message; } // a DeviceRefusedException too: shown as failed, not retried on each rescan
                if (ticket.Cancelled || !ReferenceEquals(engine, _engine))
                {
                    // Cancelled or stopped while opening: hand the device straight back.
                    if (device is not null) DisposeQuietly(device);
                    return;
                }
                OnUi(() => Opened(found, engine, ticket, device, error), orElse: () => { if (device is not null) DisposeQuietly(device); });
            });
        }
    }

    /// <summary>UI thread: an open finished. Keeps the device if it is still wanted, else lets it go.</summary>
    void Opened(FoundDevice d, LightingEngine engine, PendingOpen ticket, ILightingDevice? device, string? error)
    {
        var id = d.Entry.Id;
        // Cancelled after the worker's last check: the ticket is no longer the current one.
        bool current = _opening.TryGetValue(id, out var now) && ReferenceEquals(now, ticket) && !ticket.Cancelled;
        if (current) _opening.Remove(id);
        if (!current || !ReferenceEquals(engine, _engine) || (error is null && !Wanted(d)))
        {
            if (device is not null) _worker.Post(() => DisposeQuietly(device));
        }
        else if (error is not null) _failed[id] = error;
        else if (device is not null)
        {
            _open[id] = device;
            _openEntries[id] = d.Entry;
            // Cheap: allocates zone buffers, works out where each LED sits and wakes the engine thread.
            engine.Attach(device, BrightnessOf(d) / 100.0, DeviceGeometry.For(d.Entry, device.Zones, DeviceScanner.LayoutFor(d.Entry)));
        }
        PublishFanHubs();
        DevicesChanged?.Invoke();
    }

    /// <summary>Cancels a queued or running open of <paramref name="id"/>, if any (UI thread).</summary>
    void CancelOpen(string id)
    {
        if (_opening.Remove(id, out var ticket)) ticket.Cancel();
    }

    /// <summary>
    /// Lets go of every open device that a running RGB program now wants, so the two don't fight;
    /// it then shows as Blocked until that program is closed.
    /// </summary>
    void ReleaseBlocked(IReadOnlyList<RgbApp> running)
    {
        // Walk what's open, not the last scan: a device can be open but missing from a newer scan.
        foreach (var (id, entry) in _openEntries.ToList())
            if (RgbConflicts.For(entry, running).Count > 0 || DynamicLightingControls(entry)) Close(id);
        foreach (var (id, ticket) in _opening.ToList())
            if (RgbConflicts.For(ticket.Entry, running).Count > 0 || DynamicLightingControls(ticket.Entry)) CancelOpen(id);
    }

    /// <summary>Closes open devices the latest scan no longer sees (unplugged, or the PC changed).</summary>
    void CloseMissing()
    {
        var present = Devices.Select(d => d.Entry.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _open.Keys.Where(id => !present.Contains(id)).ToList()) Close(id);
        foreach (var id in _opening.Keys.Where(id => !present.Contains(id)).ToList()) CancelOpen(id);
    }

    /// <summary>
    /// Stops using the device now and disposes it in the background. On the UI thread it is taken out
    /// of the engine's frame list (cheap, so no later frame writes to it) and any open still queued is
    /// cancelled; the worker then waits out a frame that may still be using it and disposes it, so the
    /// UI never waits on a device write.
    /// </summary>
    void Close(string id)
    {
        CancelOpen(id);
        if (!_open.Remove(id, out var device)) return;
        _openEntries.Remove(id);
        PublishFanHubs(); // before the dispose is queued, so fan control lets go first
        var engine = _engine;
        engine?.Remove(device);
        _worker.Post(() =>
        {
            engine?.WaitForFrame();
            DisposeQuietly(device);
        });
    }

    static void DisposeQuietly(ILightingDevice device)
    {
        try { device.Dispose(); } catch (Exception) { /* closing is best effort; the driver returns the device to its own mode */ }
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread, or <paramref name="orElse"/> here if the app is shutting down.</summary>
    static void OnUi(Action action, Action? orElse = null)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) { orElse?.Invoke(); return; }
        dispatcher.BeginInvoke(action);
    }

    public DeviceState StateOf(FoundDevice d, out string detail)
    {
        var id = d.Entry.Id;
        if (_open.ContainsKey(id)) { detail = "Lit by OBSO HW Assistant."; return DeviceState.Lit; }
        if (_failed.TryGetValue(id, out var err)) { detail = $"Stopped after errors: {err}"; return DeviceState.Failed; }
        if (_drivers.For(d.Entry) is not null && UsableDriver(d.Entry) is null)
        {
            detail = d.Entry.Kind == DeviceKind.FanHub
                ? "Driver written, waiting for a hardware test (#23). Not used yet because it could change fan control."
                : "Driver written, waiting for a hardware test. Not used yet.";
            return DeviceState.NoDriver;
        }
        if (UsableDriver(d.Entry) is null) { detail = d.Entry.Notes; return DeviceState.NoDriver; }
        var blocking = RgbConflicts.For(d.Entry, _conflicts);
        if (blocking.Count > 0) { detail = BlockedText(blocking); return DeviceState.Blocked; }
        if (DynamicLightingControls(d.Entry))
        {
            detail = "Windows' Dynamic Lighting is lighting this device, so OBSO HW Assistant leaves it alone. Turn it off in the note above, or in Settings → Personalisation → Dynamic Lighting.";
            return DeviceState.Blocked;
        }
        if (!IsEnabled(d)) { detail = "Driver ready. Switch it on to let OBSO HW Assistant control this device."; return DeviceState.Off; }
        if (_opening.ContainsKey(id)) { detail = "Connecting…"; return DeviceState.Off; }
        detail = d.Entry.Notes;
        return DeviceState.NoDriver;
    }

    /// <summary>
    /// "SignalRGB is controlling this device. To light it here: …" with each program's exact steps, for a
    /// device row. The device is picked up by the next conflict check (~15 s) after the program closes.
    /// </summary>
    public static string BlockedText(IReadOnlyList<RgbApp> blocking)
    {
        if (blocking.Count == 1)
            return $"{blocking[0].Name} is controlling this device, so OBSO HW Assistant leaves it alone. " +
                   $"To light it here: {blocking[0].Advice} It's picked up within about 15 seconds.";
        // Several programs: the steps for each are in the banner above the list
        return $"{string.Join(" and ", blocking.Select(b => b.Name))} are controlling this device, so OBSO HW Assistant leaves it alone. " +
               "To light it here, close all of them (steps for each are in the box above). It's picked up within about 15 seconds.";
    }

    /// <summary>Detected devices with a usable driver that <paramref name="app"/> would fight over.</summary>
    public IReadOnlyList<FoundDevice> DevicesHeldBy(RgbApp app) =>
        Devices.Where(d => UsableDriver(d.Entry) is not null && app.Controls(d.Entry)).ToList();

    /// <summary>True if the device has a driver the app may use (so the page offers an on/off switch).</summary>
    public bool HasDriver(FoundDevice d) => UsableDriver(d.Entry) is not null;

    public bool IsEnabled(FoundDevice d) => App.Settings.Lighting.EnabledDevices.Contains(d.Entry.Id);

    /// <summary>Switches OBSO's control of one device on or off. Returns at once; the device opens or closes in the background.</summary>
    public void SetEnabled(FoundDevice d, bool on)
    {
        var list = App.Settings.Lighting.EnabledDevices;
        if (on && !list.Contains(d.Entry.Id)) list.Add(d.Entry.Id);
        if (!on)
        {
            list.Remove(d.Entry.Id);
            Close(d.Entry.Id); // also cancels an open that is queued or running
        }
        _failed.Remove(d.Entry.Id);
        App.SettingsEdited();
        if (on) Connect();
        DevicesChanged?.Invoke();
    }

    /// <summary>The device's own brightness, 0..100 %.</summary>
    public int BrightnessOf(FoundDevice d) =>
        App.Settings.Lighting.DeviceBrightness.TryGetValue(d.Entry.Id, out var p) ? Math.Clamp(p, 0, 100) : 100;

    /// <summary>Sets one device's brightness (UI thread). Applies to the next frame; saved a moment later.</summary>
    public void SetBrightness(FoundDevice d, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        var map = App.Settings.Lighting.DeviceBrightness;
        if (percent == 100) map.Remove(d.Entry.Id); else map[d.Entry.Id] = percent;
        if (_open.TryGetValue(d.Entry.Id, out var device)) _engine?.SetDeviceBrightness(device, percent / 100.0);
        App.SaveSoon();
    }

    static string ConnectedKey(DeviceEntry entry, string zone) => $"{entry.Id}/{zone}";

    /// <summary>What the user said is plugged into a zone, or null to work it out.</summary>
    public ConnectedPart? ConnectedTo(DeviceEntry entry, string zone) =>
        App.Settings.Lighting.Connected.TryGetValue(ConnectedKey(entry, zone), out var s) ? ConnectedPart.Parse(s) : null;

    /// <summary>Remembers what is plugged into a zone (UI thread); null goes back to working it out. Changes only the picture.</summary>
    public void SetConnected(DeviceEntry entry, string zone, ConnectedPart? part)
    {
        var map = App.Settings.Lighting.Connected;
        if (part is { } p) map[ConnectedKey(entry, zone)] = p.ToString(); else map.Remove(ConnectedKey(entry, zone));
        App.SaveSoon();
    }

    void OnDeviceFailed(ILightingDevice device, Exception e) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            // The engine already detached it. A device that stopped itself for safety was dropped on its
            // first failed frame; DropTripped may also have got to it first, in which case it is no longer in _open.
            // TripReason is volatile: read it once so the reason and the safety flag agree.
            string? trip = device is ISafetyTrip safety ? safety.TripReason : null;
            foreach (var id in _open.Where(p => ReferenceEquals(p.Value, device)).Select(p => p.Key).ToList())
                MarkFailedSafely(id, trip ?? e.Message, safetyTrip: trip is not null);
            DevicesChanged?.Invoke();
        });

    /// <summary>
    /// UI thread, every tick: lets go of open devices that stopped themselves for safety (the LINK
    /// hub's cooling guard). The guard also runs on its own timer while the lights are paused (locked,
    /// screen off, switched off), when no frame would ever fail and tell the engine, so without this
    /// poll the device would keep showing as lit. Reading <see cref="ISafetyTrip.TripReason"/> never
    /// waits on the device.
    /// </summary>
    void DropTripped()
    {
        List<(string Id, string Why)>? tripped = null;
        foreach (var (id, device) in _open)
            if (device is ISafetyTrip { TripReason: { } why }) (tripped ??= []).Add((id, why));
        if (tripped is null) return;
        foreach (var (id, why) in tripped) MarkFailedSafely(id, why, safetyTrip: true);
        DevicesChanged?.Invoke();
    }

    /// <summary>MarkFailed for the UI tick and dispatcher callbacks: one device's failure to close or notify must not stop the others or escape.</summary>
    void MarkFailedSafely(string id, string reason, bool safetyTrip)
    {
#pragma warning disable CA1031 // a bad device or notification must not throw out of the UI tick or stop the other devices
        try { MarkFailed(id, reason, safetyTrip); }
        catch (Exception e)
        {
            _failed[id] = reason; // still show it as failed so it is not reopened
            Trace.TraceError("Lighting: marking {0} failed threw: {1}", id, e);
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// UI thread: stops using a device that failed or stopped itself, disposes it in the background and
    /// shows it as Failed with <paramref name="reason"/>. Connect skips failed devices, so it is not
    /// reopened by a rescan; only switching it off and on again (<see cref="SetEnabled"/>) clears that.
    /// </summary>
    void MarkFailed(string id, string reason, bool safetyTrip)
    {
        string name = _openEntries.TryGetValue(id, out var entry) ? $"{entry.Vendor} {entry.Product}" : id;
        try
        {
            Close(id); // out of the engine (a no-op if it already dropped it), fan control lets go, then dispose
        }
        finally
        {
            _failed[id] = reason;
            if (safetyTrip) App.Notify($"{name}: {reason}"); // the user hears of a safety stop even if closing failed
        }
    }

    /// <summary>
    /// Why the lights are dark right now, if they are: asleep, locked (if the user wants that), or the
    /// screen is off (if the user wants that). Every event that changes one of these calls
    /// <see cref="UpdateDark"/>, which decides from all of them together, so e.g. the screen coming
    /// back on at the lock screen keeps the lights off while "off when locked" is on.
    /// </summary>
    bool ShouldBeDark()
    {
        var s = App.Settings.Lighting;
        return s.LightsOff || _suspended || (_locked && s.OffWhenLocked) || (_screenOff && s.OffWhenScreenOff);
    }

    /// <summary>Pauses (blacked out) or resumes the engine to match <see cref="ShouldBeDark"/>. Any thread.</summary>
    void UpdateDark()
    {
        lock (_darkGate)
        {
            var engine = _engine;
            if (engine is null) return;
            bool dark = ShouldBeDark();
            if (_darkApplied == dark) return;
            _darkApplied = dark;
            if (dark) engine.Pause(blackout: true); else engine.Resume();
        }
    }

    /// <summary>True unless the user switched the lights off (tray menu or hotkey).</summary>
    public bool LightsOn => !App.Settings.Lighting.LightsOff;

    /// <summary>Switches all lights off or back on (UI thread). Remembered across restarts.</summary>
    public void SetLightsOn(bool on)
    {
        App.Settings.Lighting.LightsOff = !on;
        App.SettingsEdited();
        UpdateDark();
    }

    public void ToggleLights() => SetLightsOn(!LightsOn);

    /// <summary>True while the lights are dark: switched off, asleep, locked or the screen is off.</summary>
    public bool IsDark => _engine is not null && ShouldBeDark();

    /// <summary>The "off when locked / screen off" settings changed (UI thread).</summary>
    public void DarkSettingsChanged()
    {
        App.SettingsEdited();
        UpdateDark();
    }

    /// <summary>
    /// Sets the engine's global brightness from the dimming schedule. Runs every tick (3 s), which is
    /// soon enough for a schedule in minutes, and when the schedule is edited.
    /// </summary>
    void ApplySchedule()
    {
        if (_engine is not { } engine) return;
        var s = App.Settings.Lighting;
        double b = 1;
        if (s.DimEnabled && DimSchedule.TryParseTime(s.DimFrom, out var from) && DimSchedule.TryParseTime(s.DimUntil, out var until))
            b = new DimSchedule(from, until).BrightnessAt(TimeOnly.FromDateTime(DateTime.Now), Math.Clamp(s.DimPercent, 0, 100) / 100.0);
        engine.GlobalBrightness = b;
    }

    /// <summary>True while the dimming schedule is dimming the lights.</summary>
    public bool IsDimmed => _engine is { } e && e.GlobalBrightness < 1;

    /// <summary>The dimming schedule was edited (UI thread).</summary>
    public void ScheduleChanged()
    {
        App.SaveSoon(); // the slider fires on every step: no app-wide refresh
        ApplySchedule();
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) { _suspended = true; UpdateDark(); }
        else if (e.Mode == PowerModes.Resume)
        {
            _suspended = false;
            // Waking up to the lock screen stays dark until the user unlocks (if they want that).
            // Devices can come back from sleep showing their own lighting, so when the lights stay dark
            // the blackout is sent again rather than assumed to still hold: now, and once more after the
            // rescan, for devices that were still reconnecting when the first one went out.
            ReapplyDark();
            Application.Current?.Dispatcher.BeginInvoke(() => _ = RescanThenReapplyDarkAsync());
        }
    }

    /// <summary>
    /// After wake: rescans, then sends the dark/lit state again. A failure is logged, never thrown: this
    /// runs as a fire-and-forget dispatcher job, where an exception would end the app.
    /// </summary>
    async Task RescanThenReapplyDarkAsync()
    {
#pragma warning disable CA1031 // a failed post-wake rescan must not crash the app; the next scan or wake tries again
        try
        {
            await RescanAsync();
            ReapplyDark();
        }
        catch (Exception e) { Trace.TraceError("Lighting: rescan after wake failed: {0}", e); }
#pragma warning restore CA1031
    }

    /// <summary>Sends the current dark/lit state to the engine again, even if it hasn't changed. Any thread.</summary>
    void ReapplyDark()
    {
        lock (_darkGate)
        {
            _darkApplied = null;
            UpdateDark();
        }
    }

    void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock) { _locked = true; UpdateDark(); }
        else if (e.Reason is SessionSwitchReason.SessionUnlock) { _locked = false; UpdateDark(); }
    }

    void OnScreenChanged(bool on)
    {
        _screenOff = !on;
        UpdateDark();
    }

    static List<RunningProcess> ListProcesses()
    {
        var procs = Process.GetProcesses();
        try { return procs.Select(p => new RunningProcess(p.Id, p.ProcessName)).ToList(); }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    /// <summary>
    /// Worker thread: which RGB programs are running and whether Windows' Dynamic Lighting is on. While
    /// a takeover is active (and the user wants it), it also kicks the keep-off guard, which runs as its
    /// own background task: stopping a service can take seconds, and the shared tick (fans, sensors)
    /// must never wait for it. When the guard has stopped something, it re-checks the conflicts so the
    /// next tick picks the devices up again.
    /// </summary>
    void PollConflicts()
    {
        var running = ListProcesses();
        // Only while OBSO's lighting runs: with it off, the other program may have its devices
        if (_engine is not null && App.Settings.Lighting.KeepOthersOff)
            App.Takeover.KickKeepOff(running, done =>
            {
                _keptOff = done;
                _conflicts = RgbConflicts.Running(ListProcesses().Select(p => p.Name));
            });
        _conflicts = RgbConflicts.Running(running.Select(p => p.Name));
        try { _dynamicLighting = new DynamicLightingState(new Services.DynamicLightingRegistry().Read(), Services.DynamicLightingRegistry.Devices()); }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { _dynamicLighting = DynamicLightingState.None; }
    }

    /// <summary>Every ~15 s, re-checks which RGB programs are running (worker thread).</summary>
    public override void CollectInBackground()
    {
        if (_ticks++ % 5 == 0) PollConflicts();
    }

    /// <summary>Re-checks conflicts now (after a takeover or hand-back) and lets devices go or picks them up.</summary>
    public async Task RefreshConflictsAsync()
    {
        if (_engine is null) return; // Lighting is off: nothing to update
        await Task.Run(PollConflicts);
        if (_engine is null) return;
        ApplyConflicts();
        DevicesChanged?.Invoke(); // the takeover list changed even if the conflicts didn't
    }

    /// <summary>UI thread: acts on a changed conflict picture.</summary>
    void ApplyConflicts()
    {
        if (_keptOff is { Count: > 0 } kept)
        {
            _keptOff = [];
            App.Notify($"Stopped again: {string.Join(", ", kept)}. OBSO has taken over from it; hand back on the Lighting page.");
        }
        var now = _conflicts;
        var dl = _dynamicLighting;
        if (now.SequenceEqual(_shownConflicts) && dl.SameAs(_shownDynamicLighting)) return;
        _shownConflicts = now;
        _shownDynamicLighting = dl;
        ReleaseBlocked(now); // a program was started: let it have the devices it wants
        Connect(); // a program was closed: devices it held are free now
        DevicesChanged?.Invoke();
    }

    /// <summary>
    /// Polls Caps, Num and Scroll Lock four times a second for the lock-key effect. Only the toggle
    /// state of those three keys is read (GetKeyState), never key presses: no hook, no raw input.
    /// </summary>
    DispatcherTimer? _lockPoll;

    static LockKeys ReadLockState()
    {
        const int VkCapital = 0x14, VkNumLock = 0x90, VkScroll = 0x91;
        var locks = LockKeys.None;
        if ((GetKeyState(VkCapital) & 1) != 0) locks |= LockKeys.CapsLock;
        if ((GetKeyState(VkNumLock) & 1) != 0) locks |= LockKeys.NumLock;
        if ((GetKeyState(VkScroll) & 1) != 0) locks |= LockKeys.ScrollLock;
        return locks;
    }

    [DllImport("user32.dll")] static extern short GetKeyState(int virtualKey);

    public override void OnTick()
    {
        DropTripped();
        ApplySchedule();
        ApplyGameTheme();
        if (EffectiveTheme is { } t) _engine?.SetSensor(SensorFor(t));
        ApplyConflicts();
    }

    /// <summary>
    /// The user picked a theme (gallery, tray, hotkey). It is shown even while a game with its own
    /// theme runs, until that game exits.
    /// </summary>
    public void SetActive(string id)
    {
        _gameOverride.UserPicked();
        _gameThemeId = null;
        _composed = null;
        var s = App.Settings.Lighting;
        s.ActiveThemeId = id;
        s.RecentThemes.Remove(id);
        s.RecentThemes.Insert(0, id);
        if (s.RecentThemes.Count > Services.LightingSettings.MaxRecentThemes)
            s.RecentThemes.RemoveRange(Services.LightingSettings.MaxRecentThemes, s.RecentThemes.Count - Services.LightingSettings.MaxRecentThemes);
        App.SettingsEdited();
        _engine?.SetTheme(EffectiveTheme);
    }

    /// <summary>A game's settings key: its exe name in lower case, no ".exe", no path. See <see cref="GameThemes.Key"/>.</summary>
    public static string? GameKey(string? exe) => GameThemes.Key(exe);

    /// <summary>Gives a game (by exe name) its own theme, or removes it with null. Applies at once if it is running.</summary>
    public void SetGameTheme(string exe, string? themeId)
    {
        if (GameKey(exe) is not { } key) return;
        var map = App.Settings.Lighting.GameThemes;
        if (themeId is null) map.Remove(key); else map[key] = themeId;
        App.SettingsEdited();
        if (themeId is not null) _gameOverride.GameThemeSet(key); // setting it for the running game shows it now
        ApplyGameTheme();
    }

    /// <summary>
    /// Switches to the running game's theme, or back to the active theme when it closes (UI thread,
    /// every tick: game detection runs every 3 s anyway).
    /// </summary>
    void ApplyGameTheme()
    {
        var key = GameKey(App.Game?.Exe);
        string? mapped = key is not null && App.Settings.Lighting.GameThemes.TryGetValue(key, out var themeId)
            && Library.Find(themeId) is not null ? themeId : null;
        var id = _gameOverride.Update(key, mapped); // null after an explicit pick, until the game changes
        if (id == _gameThemeId) return;
        _gameThemeId = id;
        _engine?.SetTheme(EffectiveTheme);
    }

    /// <summary>Switches to the next (+1) or previous (-1) theme in the library, wrapping around.</summary>
    public void StepTheme(int direction)
    {
        var themes = Library.Themes;
        if (themes.Count == 0) return;
        int i = themes.FindIndex(t => t.Theme.Id == EffectiveTheme?.Id); // from what the lights show
        int next = ((i < 0 ? 0 : i + direction) % themes.Count + themes.Count) % themes.Count;
        SetActive(themes[next].Theme.Id);
    }

    /// <summary>Recently used themes that still exist, most recent first, the active one included.</summary>
    public IReadOnlyList<LightingTheme> RecentThemes()
    {
        var ids = new List<string>();
        if (EffectiveTheme is { } a) ids.Add(a.Id);
        ids.AddRange(App.Settings.Lighting.RecentThemes);
        return ids.Distinct().Select(id => Library.Find(id)?.Theme).OfType<LightingTheme>()
            .Take(Services.LightingSettings.MaxRecentThemes).ToList();
    }

    /// <summary>Current reading for a theme's sensor key, normalised to 0..1, or null.</summary>
    public double? SensorFor(LightingTheme t)
    {
        if (t.Sensor is null || App.Monitoring.Last is not { } s) return null;
        return t.Normalize(s.Values.TryGetValue(t.Sensor, out var v) ? v : null);
    }

    /// <summary>
    /// A privacy-safe hardware summary to paste into a support request. Call on the UI thread: it
    /// snapshots the module's state there, then builds the report (HID enumeration, NVAPI) on a worker.
    /// </summary>
    public Task<string> HardwareReportTextAsync()
    {
        var inv = Inventory ?? new SystemInventory([], null, null);
        var matched = Devices.Select(d => (d.Entry, d.Device)).ToList();
        var conflicts = _conflicts;
        return Task.Run(() => BuildHardwareReport(inv, matched, conflicts));
    }

    static string BuildHardwareReport(SystemInventory inv, List<(DeviceEntry Entry, DetectedDevice Device)> matched, IReadOnlyList<RgbApp> conflicts)
    {
        var version = typeof(LightingModule).Assembly.GetName().Version?.ToString(3) ?? "?";
        var report = HardwareReport.Build(inv, matched, conflicts, $"{Environment.OSVersion.Version}", version);
        // Read-only: lists HID endpoints and NVAPI's GPU ids; nothing is opened for reading or writing,
        // nothing is sent to any device.
        string details;
        try { details = HardwareProbe.Run(matched, new HidSharpHost(), new NvApiGpuInfo()); }
        catch (Exception ex) { details = $"**Driver details:** probe failed ({ex.GetType().Name})"; }
        return report + Environment.NewLine + details;
    }

    public override FrameworkElement CreatePage() => _page ??= new LightingPage(App);

    /// <summary>Windows Dynamic Lighting's switches, as read from the registry.</summary>
    sealed record DynamicLightingState(int? Global, IReadOnlyList<(string Key, int? Enabled)> Devices)
    {
        public static readonly DynamicLightingState None = new(null, []);
        public bool SameAs(DynamicLightingState o) => Global == o.Global && Devices.SequenceEqual(o.Devices);
    }

    /// <summary>A queued open: set <see cref="Cancelled"/> on the UI thread, read on the worker.</summary>
    sealed class PendingOpen(DeviceEntry entry)
    {
        volatile bool _cancelled;
        public DeviceEntry Entry { get; } = entry;
        public bool Cancelled => _cancelled;
        public void Cancel() => _cancelled = true;
    }

    /// <summary>
    /// Runs device opens and closes one at a time, in the order they were posted, on a pool thread:
    /// each job is chained after the previous one. One at a time keeps a close and a later re-open of
    /// the same device from overlapping, and stops two drivers talking to hardware at once. Jobs never
    /// throw out of here.
    /// </summary>
    sealed class DeviceWorker
    {
        readonly Lock _gate = new();
        Task _last = Task.CompletedTask;

        public void Post(Action job)
        {
            lock (_gate)
            {
                _last = _last.ContinueWith(_ =>
                {
                    try { job(); }
                    catch (Exception e) { Trace.TraceError("Lighting device job failed: {0}", e); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        /// <summary>Waits until every job posted so far has finished, or the timeout passes. Returns true if idle.</summary>
        public bool WaitIdle(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                Task last;
                lock (_gate) last = _last;
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !last.Wait(left)) return false;
                lock (_gate) if (ReferenceEquals(last, _last)) return true; // nothing new was posted meanwhile
            }
        }
    }
}
