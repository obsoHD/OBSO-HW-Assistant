using System.Diagnostics;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>Live numbers from the engine, for the UI and the soak test.</summary>
public readonly record struct EngineStats(long Frames, double LastFrameMs, double MaxFrameMs, int Devices, bool Paused);

/// <summary>
/// Drives every open lighting device from one background thread.
/// <list type="bullet">
/// <item>Each zone is rendered into a buffer allocated once, when its device is attached, so a frame
/// allocates nothing. Memory stays flat no matter how long it runs.</item>
/// <item>Animated themes run at <see cref="Fps"/>; still ones (static, sensor) are refreshed twice a second.</item>
/// <item>No thread until the first device is attached. After that the thread sleeps while there is
/// nothing to paint and ends on <see cref="Dispose"/>.</item>
/// <item>A device that keeps failing is dropped and reported through <see cref="DeviceFailed"/>
/// (raised on the engine thread) instead of stalling the others. A device that stopped itself for
/// safety (<see cref="ISafetyTrip"/>) is dropped on its first failed frame.</item>
/// <item>Paused dark (<see cref="Pause"/> with blackout), devices that fall back to their own lighting
/// when not written to (<see cref="IKeepAlive"/>) are sent black again at their interval.</item>
/// </list>
/// Devices are disposed by whoever opened them, not by the engine: once <see cref="Detach"/> has
/// returned (or <see cref="Remove"/> and then <see cref="WaitForFrame"/>, or <see cref="Dispose"/> has returned with <see cref="Stopped"/> true) the engine no
/// longer touches the device and it may be disposed.
/// </summary>
public sealed class LightingEngine : IDisposable
{
    /// <summary>
    /// Consecutive failed frames before a device is dropped: about a second for an animated theme at
    /// 30 fps, about 15 seconds for a still theme, which is refreshed twice a second. Black frames sent
    /// to an <see cref="IKeepAlive"/> device count too.
    /// </summary>
    public const int MaxFailures = 30;
    const double StillInterval = 0.5;
    /// <summary>Shortest wait of the engine thread while paused dark, so it never spins.</summary>
    const double MinPausedWait = 0.05;

    sealed class Slot(ILightingDevice device, Rgb[][] buffers, DeviceGeometry geometry)
    {
        public readonly ILightingDevice Device = device;
        public readonly Rgb[][] Buffers = buffers;
        // Second buffer per zone for drawing a layer before it is blended in; allocated with the slot.
        public readonly Rgb[][] Scratch = [.. buffers.Select(b => new Rgb[b.Length])];
        // Copy of the last frame sent, for the UI (MirrorFrames); read and written under ShownLock.
        public readonly Rgb[][] Shown = [.. buffers.Select(b => new Rgb[b.Length])];
        public readonly Lock ShownLock = new();
        public int Failures;
        // Engine clock seconds of the last black frame sent to this device while paused dark; NaN = none
        // since it was attached. Read and written under _frameLock.
        public double DarkAt = double.NaN;
        public double Brightness = 1; // per device, 0..1; written from any thread with Volatile
        // Written under _gate only. Placement null = arranged automatically.
        public DeviceGeometry Geometry = geometry;
        public Placement? Fixed;
        // Replaced as a whole (under _gate) whenever layouts, placements, devices or the theme change;
        // a frame reads one snapshot. Never null once the slot is in _slots.
        public volatile Baked Bake = Baked.Empty;
    }

    /// <summary>Everything a frame needs about one device's LEDs, precomputed. Immutable.</summary>
    /// <remarks>
    /// A frame draws the device with the theme and layers held here, never with a newer
    /// <c>_theme</c>, so masks always match the layers they were built for: a theme change can't
    /// flash a masked layer over the whole device, and re-validating a live theme can't make the
    /// layer and mask lists disagree.
    /// </remarks>
    sealed class Baked(LedPoint[][] points, Placement placement, LightingTheme? theme, IReadOnlyList<LayerLook> layers, byte[]?[][] masks)
    {
        public static readonly Baked Empty = new([], default, null, [], []);
        public readonly LedPoint[][] Points = points;
        public readonly bool[] HasAbsent = [.. points.Select(z => z.Any(p => !p.Present))];
        public readonly Placement Placement = placement;
        /// <summary>The theme this device is drawn with.</summary>
        public readonly LightingTheme? Theme = theme;
        /// <summary>The theme's resolved layers when this was baked; empty for a single-effect theme.</summary>
        public readonly IReadOnlyList<LayerLook> Layers = layers;
        /// <summary>[layer][zone], one per entry of <see cref="Layers"/>: null = all LEDs, <see cref="LayerMasks.None"/> = skip, else weights.</summary>
        public readonly byte[]?[][] Masks = masks;
    }

    readonly object _gate = new();
    // Held for a whole frame; Detach takes it to wait out a frame that is using its device.
    readonly object _frameLock = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly AutoResetEvent _wake = new(false);
    volatile Slot[] _slots = []; // copy-on-write: a frame reads a snapshot under _frameLock
    Thread? _thread;
    bool _disposed;
    volatile bool _stop;
    volatile bool _mirror;

    volatile LightingTheme? _theme;
    long _sensorBits = BitConverter.DoubleToInt64Bits(double.NaN); // NaN = no reading
    int _locks; // LockKeys bits
    volatile bool _paused;
    int _blackoutPending; // 1 = send black to every device; set before _dark, taken with Interlocked.Exchange
    volatile bool _dark; // paused with blackout: devices are kept dark (RenderKeepAlive) until Resume
    double _master = 1;
    double _global = 1;
    int _fps = 30;

    long _frames;
    double _lastMs, _maxMs;

    /// <summary>A key calibration in progress on one device (see <see cref="BeginCalibration"/>).</summary>
    sealed class Calibration(ILightingDevice device, Rgb[]? extraRow)
    {
        public readonly ILightingDevice Device = device;
        /// <summary>Colours for the row past the matrix (devices with <see cref="IMatrixRowProbe"/>), or null when it isn't probed.</summary>
        public readonly Rgb[]? ExtraRow = extraRow;
        public volatile int Index = -1;
        public volatile bool Ending;
        // Engine thread only: what the extra row shows now (column lit, -1 = all dim), and at which brightness.
        public int SentColumn = int.MinValue;
        public Rgb SentDim;
    }

    volatile Calibration? _calibration;

    /// <summary>Level of the cells that are not being calibrated (of 255, before brightness).</summary>
    public const byte CalibrationDim = 14;

    /// <summary>
    /// No engine thread: the host calls <see cref="RenderFrame"/> itself. For previews that paint
    /// virtual devices on the UI thread (<see cref="StagePreview"/>).
    /// </summary>
    public bool Manual { get; init; }

    /// <summary>
    /// While true, every frame is also copied (under a short lock, without allocating) into a buffer
    /// that <see cref="CopyFrame"/> reads, so the UI can show exactly what was sent. Off by default;
    /// the Lighting page turns it on while it is on screen.
    /// </summary>
    public bool MirrorFrames { get => _mirror; set => _mirror = value; }

    /// <summary>
    /// Copies the colours last sent to one zone of a device into <paramref name="into"/> (as many as
    /// fit). Needs <see cref="MirrorFrames"/>; returns false if the device isn't attached. Any thread,
    /// no allocation.
    /// </summary>
    public bool CopyFrame(ILightingDevice device, int zone, Span<Rgb> into)
    {
        if (Find(device) is not { } slot || zone < 0 || zone >= slot.Shown.Length) return false;
        var shown = slot.Shown[zone];
        int n = Math.Min(shown.Length, into.Length);
        lock (slot.ShownLock) shown.AsSpan(0, n).CopyTo(into);
        return true;
    }

    /// <summary>Frames per second for animated themes, 1..60.</summary>
    public int Fps { get => _fps; set => _fps = Math.Clamp(value, 1, 60); }

    /// <summary>Master brightness 0..1 on top of the theme's own.</summary>
    public double MasterBrightness
    {
        get => Volatile.Read(ref _master);
        set { Volatile.Write(ref _master, Math.Clamp(value, 0, 1)); _wake.Set(); }
    }

    /// <summary>
    /// Global brightness 0..1, e.g. a night-time dimming schedule. Multiplies the theme's brightness,
    /// <see cref="MasterBrightness"/> and each device's own brightness. Safe to set from any thread.
    /// </summary>
    public double GlobalBrightness
    {
        get => Volatile.Read(ref _global);
        set
        {
            var v = Math.Clamp(double.IsNaN(value) ? 1 : value, 0, 1);
            if (Volatile.Read(ref _global) == v) return;
            Volatile.Write(ref _global, v);
            _wake.Set();
        }
    }

    /// <summary>
    /// Sets one attached device's brightness, 0..1 (default 1), on top of the theme and global
    /// brightness. Safe from any thread. Returns false if the device isn't attached.
    /// </summary>
    public bool SetDeviceBrightness(ILightingDevice device, double brightness)
    {
        var v = Math.Clamp(double.IsNaN(brightness) ? 1 : brightness, 0, 1);
        foreach (var slot in _slots)
        {
            if (!ReferenceEquals(slot.Device, device)) continue;
            Volatile.Write(ref slot.Brightness, v);
            _wake.Set();
            return true;
        }
        return false;
    }

    /// <summary>Raised on the engine thread when a device is dropped after repeated errors.</summary>
    public event Action<ILightingDevice, Exception>? DeviceFailed;

    public EngineStats Stats => new(Interlocked.Read(ref _frames), Volatile.Read(ref _lastMs), Volatile.Read(ref _maxMs), _slots.Length, _paused);

    public IReadOnlyList<ILightingDevice> Devices => _slots.Select(s => s.Device).ToArray();

    public void SetTheme(LightingTheme? theme)
    {
        lock (_gate)
        {
            // Bake first, then publish: the bake carries the theme, so a frame running now draws
            // either the old theme with its masks or the new one with its masks, never a mix.
            Rebake(_slots, theme);
            _theme = theme;
        }
        _wake.Set();
    }

    /// <summary>
    /// Pins a device to a place on the canvas, or (null) lets the engine arrange it with the others
    /// (<see cref="LightingCanvas.AutoArrange"/>). Safe from any thread. Returns false if it isn't attached.
    /// </summary>
    public bool SetPlacement(ILightingDevice device, Placement? placement)
    {
        lock (_gate)
        {
            if (Find(device) is not { } slot) return false;
            slot.Fixed = placement;
            Rebake(_slots, _theme);
        }
        _wake.Set();
        return true;
    }

    /// <summary>
    /// Replaces a device's LED layouts (null = the default for its kind). Zones whose LED count
    /// doesn't match the device fall back to the default. Returns false if it isn't attached.
    /// </summary>
    public bool SetGeometry(ILightingDevice device, DeviceGeometry? geometry)
    {
        var fitted = Fit(device, geometry);
        lock (_gate)
        {
            if (Find(device) is not { } slot) return false;
            slot.Geometry = fitted;
            Rebake(_slots, _theme);
        }
        _wake.Set();
        return true;
    }

    /// <summary>Where a device is on the canvas now, or null if it isn't attached.</summary>
    public Placement? PlacementOf(ILightingDevice device) => Find(device)?.Bake.Placement;

    /// <summary>A copy of one zone's LED positions as effects see them, or null. For previews and tests.</summary>
    public LedPoint[]? PointsOf(ILightingDevice device, int zone) =>
        Find(device)?.Bake.Points is { } p && zone >= 0 && zone < p.Length ? [.. p[zone]] : null;

    Slot? Find(ILightingDevice device)
    {
        foreach (var slot in _slots)
            if (ReferenceEquals(slot.Device, device)) return slot;
        return null;
    }

    static DeviceGeometry Fit(ILightingDevice device, DeviceGeometry? geometry) =>
        (geometry ?? DeviceGeometry.Default(device.Kind, device.Zones)).FitTo(device.Kind, device.Zones);

    /// <summary>
    /// Recomputes canvas positions and layer masks for <paramref name="slots"/> (the list about to be,
    /// or already, published) to draw <paramref name="theme"/>. Caller holds _gate. Allocates; runs
    /// only when something changed.
    /// </summary>
    static void Rebake(Slot[] slots, LightingTheme? theme)
    {
        IReadOnlyList<LayerLook> layers = theme?.ResolvedLayers ?? [];
        var autoItems = new List<CanvasItem>();
        foreach (var s in slots)
            if (s.Fixed is null) autoItems.Add(new CanvasItem(s.Device.Kind, s.Geometry.Width, s.Geometry.Height));
        var auto = LightingCanvas.AutoArrange(autoItems);
        int next = 0;
        foreach (var s in slots)
        {
            var placement = s.Fixed ?? auto[next++];
            var points = LightingCanvas.Bake(s.Geometry, placement);
            var masks = new byte[]?[layers.Count][];
            for (int l = 0; l < masks.Length; l++)
            {
                masks[l] = new byte[]?[points.Length];
                for (int z = 0; z < points.Length; z++)
                    masks[l][z] = LayerMasks.For(layers[l].Mask, s.Device.Kind, s.Geometry.Id, points[z]);
            }
            s.Bake = new Baked(points, placement, theme, layers, masks);
        }
    }

    /// <summary>
    /// Starts a key calibration on one attached device: until <see cref="EndCalibration"/>, that device
    /// alone shows every LED dim and the one at <see cref="SetCalibrationCell"/> bright white, ignoring
    /// the theme and its layers. Frames still go through the normal path (the engine thread,
    /// <see cref="ILightingDevice.SetZone"/> and <see cref="ILightingDevice.Flush"/>) and are scaled by the
    /// master, global and device brightness, so lights-off, dimming and pausing still apply. Other devices
    /// keep their theme. With <paramref name="extraRow"/> and a device that is an
    /// <see cref="IMatrixRowProbe"/>, cell indices past the zone light the row just below the matrix.
    /// Returns false if the device isn't attached or another calibration hasn't finished yet.
    /// </summary>
    public bool BeginCalibration(ILightingDevice device, bool extraRow = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        lock (_gate)
        {
            if (Find(device) is null || _calibration is not null) return false;
            Rgb[]? row = extraRow && device is IMatrixRowProbe p && p.Columns > 0 ? new Rgb[p.Columns] : null;
            _calibration = new Calibration(device, row);
        }
        _wake.Set();
        return true;
    }

    /// <summary>
    /// The LED to light during a calibration: an index into the device's first zone, or (with the extra
    /// row) zone length + column for a cell of the row past the matrix; -1 lights none. Any thread.
    /// </summary>
    public void SetCalibrationCell(int index)
    {
        if (_calibration is not { Ending: false } c) return;
        c.Index = index;
        _wake.Set();
    }

    /// <summary>
    /// Ends a calibration: the next frame turns the extra row (if one was lit) dark again and the device
    /// goes back to the theme. Any thread.
    /// </summary>
    public void EndCalibration()
    {
        if (_calibration is not { } c) return;
        c.Ending = true;
        lock (_gate)
            if (Find(c.Device) is null) Interlocked.CompareExchange(ref _calibration, null, c); // no frame will see it again
        _wake.Set();
    }

    /// <summary>True while a calibration is running (begun and not ended).</summary>
    public bool IsCalibrating => _calibration is { Ending: false };

    /// <summary>
    /// Asks an attached <see cref="IMatrixRowProbe"/> device whether it accepts a frame row one past its
    /// matrix, by sending that row black with the driver's normal, not-saved frame packet. Waits out a
    /// frame in progress and blocks while the device answers: not for the UI thread. Null if the device
    /// isn't attached or can't be probed.
    /// </summary>
    public RowProbeResult? ProbeExtraRow(ILightingDevice device)
    {
        if (device is not IMatrixRowProbe p || p.Columns < 1) return null;
        lock (_frameLock)
        {
            if (Find(device) is null) return null;
            return p.SendRow(p.Rows, new Rgb[p.Columns]);
        }
    }

    /// <summary>The theme's sensor reading, already normalised to 0..1, or null.</summary>
    public void SetSensor(double? normalised) =>
        Interlocked.Exchange(ref _sensorBits, BitConverter.DoubleToInt64Bits(normalised is { } v ? Math.Clamp(v, 0, 1) : double.NaN));

    /// <summary>
    /// Which lock toggles are on (Caps, Num, Scroll Lock), for effects that show them. The owner polls
    /// the state, the engine never reads the keyboard. A change wakes the engine so a still theme
    /// shows it at once.
    /// </summary>
    public void SetLockState(LockKeys locks)
    {
        int bits = (int)(locks & (LockKeys.CapsLock | LockKeys.NumLock | LockKeys.ScrollLock));
        if (Interlocked.Exchange(ref _locks, bits) != bits) _wake.Set();
    }

    /// <summary>The lock state last given to <see cref="SetLockState"/>.</summary>
    public LockKeys LockState => (LockKeys)Volatile.Read(ref _locks);

    /// <summary>
    /// True once <see cref="Dispose"/> was called and the engine thread has ended (or never started).
    /// If Dispose timed out waiting for a stuck device this stays false: don't dispose devices then.
    /// </summary>
    public bool Stopped
    {
        get { lock (_gate) return _disposed && _thread is not { IsAlive: true }; }
    }

    /// <summary>Starts painting a device. Its zone buffers are allocated here, once.</summary>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public void Attach(ILightingDevice device) => Attach(device, 1);

    /// <summary>
    /// Starts painting a device at its own brightness (0..1, see <see cref="SetDeviceBrightness"/>),
    /// so its first frame is already at that brightness.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public void Attach(ILightingDevice device, double brightness) => Attach(device, brightness, null);

    /// <summary>
    /// Starts painting a device with its LED layouts (null = the default for its kind: rings for fan
    /// hubs, strips otherwise; see <see cref="DeviceGeometry.For"/> for the device database's layouts).
    /// The device is placed on the canvas automatically until <see cref="SetPlacement"/> pins it.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public void Attach(ILightingDevice device, double brightness, DeviceGeometry? geometry)
    {
        ArgumentNullException.ThrowIfNull(device);
        var buffers = device.Zones.Select(z => new Rgb[Math.Max(0, z.LedCount)]).ToArray();
        var fitted = Fit(device, geometry);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_slots.Any(s => ReferenceEquals(s.Device, device))) return;
            Slot[] next = [.. _slots, new Slot(device, buffers, fitted) { Brightness = Math.Clamp(double.IsNaN(brightness) ? 1 : brightness, 0, 1) }];
            Rebake(next, _theme); // before publishing: a frame never sees a slot without its positions
            _slots = next;
            if (_thread is null && !Manual)
            {
                _thread = new Thread(Loop) { IsBackground = true, Name = "OBSO lighting", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
        }
        _wake.Set();
    }

    /// <summary>
    /// Stops painting a device. Returns false if it wasn't attached. When this returns, no frame is
    /// using the device any more (it waits for a frame in progress to finish), so the caller may
    /// dispose it straight away.
    /// </summary>
    public bool Detach(ILightingDevice device)
    {
        if (!Remove(device)) return false;
        WaitForFrame();
        return true;
    }

    /// <summary>
    /// Takes a device out of the frame list without waiting: cheap, safe on the UI thread. No frame
    /// that starts after this returns touches the device, but a frame already in progress may still be
    /// using it: call <see cref="WaitForFrame"/> before disposing it. Returns false if it wasn't attached.
    /// </summary>
    public bool Remove(ILightingDevice device)
    {
        lock (_gate)
        {
            var next = _slots.Where(s => !ReferenceEquals(s.Device, device)).ToArray();
            if (next.Length == _slots.Length) return false;
            _slots = next;
            Rebake(next, _theme); // the others may move into the free space
            return true;
        }
    }

    /// <summary>
    /// Waits out a frame in progress (it may hold a snapshot taken before a <see cref="Remove"/>).
    /// Frames read the device list inside this lock, so any later frame sees the new list. The engine
    /// thread calling this from inside a frame already holds the lock (Monitor is re-entrant), so it
    /// doesn't wait on itself. Blocks for as long as a device write takes: not for the UI thread.
    /// </summary>
    public void WaitForFrame()
    {
        lock (_frameLock) { }
    }

    /// <summary>
    /// Stops sending frames, e.g. on sleep or lock. With blackout, turns every LED off first and keeps
    /// it off until <see cref="Resume"/>: a device that would fall back to its own lighting when not
    /// written to (<see cref="IKeepAlive"/>) is sent black again at its interval, and a device attached
    /// meanwhile is sent black once (see <see cref="RenderKeepAlive"/>). Without blackout nothing is sent.
    /// </summary>
    public void Pause(bool blackout)
    {
        // Pending first: the engine thread reads _dark, then takes the pending flag, so a blackout is
        // never seen as dark without its first black frame to every device.
        Interlocked.Exchange(ref _blackoutPending, blackout ? 1 : 0);
        _dark = blackout;
        _paused = true;
        _wake.Set();
    }

    public void Resume()
    {
        _paused = false;
        _dark = false;
        Interlocked.Exchange(ref _blackoutPending, 0);
        _wake.Set();
    }

    /// <summary>
    /// Renders and sends one frame to every device at time <paramref name="time"/> (seconds). The
    /// engine thread calls this; tests and hosts without a thread can call it directly.
    /// </summary>
    public void RenderFrame(double time)
    {
        double sensorRaw = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _sensorBits));
        double? sensor = double.IsNaN(sensorRaw) ? null : sensorRaw;
        var locks = (LockKeys)Volatile.Read(ref _locks);
        double master = Volatile.Read(ref _master) * Volatile.Read(ref _global);
        long started = Stopwatch.GetTimestamp();
        List<(ILightingDevice, Exception)>? dropped = null; // allocated only when a device is dropped

        lock (_frameLock)
        {
            var cal = _calibration;
            if (cal is { Ending: true } && Find(cal.Device) is null) Interlocked.CompareExchange(ref _calibration, null, cal); // device gone
            foreach (var slot in _slots)
            {
                try
                {
                    var bake = slot.Bake;
                    var theme = bake.Theme; // the theme this device's positions and masks were baked for
                    bool calibrating = cal is not null && ReferenceEquals(cal.Device, slot.Device);
                    if (calibrating && cal!.Ending)
                    {
                        // Calibration over: dark extra row, then this frame already draws the theme again
                        calibrating = false;
                        try { CloseExtraRow(slot, cal); }
                        finally { Interlocked.CompareExchange(ref _calibration, null, cal); }
                    }
                    if (calibrating) RenderCalibration(slot, cal!, master * Volatile.Read(ref slot.Brightness));
                    else if (theme is not null && bake.Layers.Count > 0)
                        RenderLayers(slot, bake, time, sensor, locks, theme.Brightness * master * Volatile.Read(ref slot.Brightness));
                    else
                    {
                        var look = theme?.LookFor(slot.Device.Kind) ?? ThemeLook.Off;
                        var frame = new EffectFrame(time, look.Colors, look.Speed, look.Brightness * master * Volatile.Read(ref slot.Brightness), sensor, look.Intensity, look.Direction, locks);
                        for (int z = 0; z < slot.Buffers.Length; z++)
                        {
                            var buf = slot.Buffers[z];
                            look.Effect.Render(frame, bake.Points[z], buf);
                            if (bake.HasAbsent[z]) ClearAbsent(bake.Points[z], buf);
                            slot.Device.SetZone(z, buf);
                        }
                    }
                    if (_mirror) Mirror(slot);
                    slot.Device.Flush();
                    slot.Failures = 0;
                }
                catch (Exception e) { Failed(slot, e, ref dropped); }
            }
        }
        Report(dropped);

        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Volatile.Write(ref _lastMs, ms);
        if (ms > Volatile.Read(ref _maxMs)) Volatile.Write(ref _maxMs, ms);
        Interlocked.Increment(ref _frames);
    }

    /// <summary>
    /// Draws a layered theme into each zone: every layer into the scratch buffer at full brightness,
    /// blended onto the zone buffer through its mask, then the total brightness on top. No allocation.
    /// </summary>
    static void RenderLayers(Slot slot, Baked bake, double time, double? sensor, LockKeys locks, double brightness)
    {
        var layers = bake.Layers;
        var masks = bake.Masks;
        int count = Math.Min(layers.Count, masks.Length); // equal by construction; never index past either
        for (int z = 0; z < slot.Buffers.Length; z++)
        {
            var buf = slot.Buffers[z];
            var scratch = slot.Scratch[z];
            var points = bake.Points[z];
            Array.Clear(buf);
            for (int l = 0; l < count; l++)
            {
                var layer = layers[l];
                byte[]? weights = z < masks[l].Length ? masks[l][z] : LayerMasks.None;
                if (ReferenceEquals(weights, LayerMasks.None) || layer.Opacity <= 0) continue;
                var look = layer.Look;
                look.Effect.Render(new EffectFrame(time, look.Colors, look.Speed, 1, sensor, look.Intensity, look.Direction, locks), points, scratch);
                Compositor.Blend(buf, scratch, weights, layer.Opacity, layer.Blend);
            }
            if (brightness < 1)
                for (int i = 0; i < buf.Length; i++) buf[i] = buf[i].Scale(brightness);
            if (bake.HasAbsent[z]) ClearAbsent(points, buf);
            slot.Device.SetZone(z, buf);
        }
    }

    /// <summary>Calibration frame: every LED dim, the chosen one white, at the given brightness. No allocation.</summary>
    static void RenderCalibration(Slot slot, Calibration cal, double brightness)
    {
        double b = Math.Clamp(brightness, 0, 1);
        var dim = new Rgb(CalibrationDim, CalibrationDim, CalibrationDim).Scale(b);
        var lit = new Rgb(255, 255, 255).Scale(b);
        int index = cal.Index;
        for (int z = 0; z < slot.Buffers.Length; z++)
        {
            var buf = slot.Buffers[z];
            Array.Fill(buf, dim);
            if (z == 0 && index >= 0 && index < buf.Length) buf[index] = lit;
            slot.Device.SetZone(z, buf);
        }
        if (cal.ExtraRow is not { } row || slot.Device is not IMatrixRowProbe probe) return;
        int zone0 = slot.Buffers.Length > 0 ? slot.Buffers[0].Length : 0;
        int column = index >= zone0 && index - zone0 < row.Length ? index - zone0 : -1;
        if (column == cal.SentColumn && dim == cal.SentDim) return; // the device keeps the row it was sent
        Array.Fill(row, dim);
        if (column >= 0) row[column] = lit;
        cal.SentColumn = int.MinValue; // until the device has it
        // On purpose under _frameLock (we are inside RenderFrame): SendRow writes the row and then polls
        // the device for its reply (Razer: up to 4 x 10 ms). The device has one request/reply channel, so
        // nothing else may talk to it in between: holding the frame lock keeps Flush, ProbeExtraRow and
        // Detach out until the reply is read. It only happens when the lit cell or brightness changes
        // (at most once per key press), and only on the device being calibrated.
        probe.SendRow(probe.Rows, row);
        cal.SentColumn = column;
        cal.SentDim = dim;
    }

    /// <summary>After a calibration: the row past the matrix goes dark again (it is not part of normal frames).</summary>
    static void CloseExtraRow(Slot slot, Calibration cal)
    {
        if (cal.ExtraRow is not { } row || slot.Device is not IMatrixRowProbe probe) return;
        Array.Clear(row);
        probe.SendRow(probe.Rows, row);
    }

    /// <summary>
    /// Counts a failed frame (normal or black). Drops the device after <see cref="MaxFailures"/> in a
    /// row, or at once if it stopped itself for safety (it won't recover). Caller holds _frameLock.
    /// </summary>
    void Failed(Slot slot, Exception e, ref List<(ILightingDevice, Exception)>? dropped)
    {
        bool tripped = slot.Device is ISafetyTrip { TripReason: not null };
        if ((tripped || ++slot.Failures >= MaxFailures) && Detach(slot.Device)) (dropped ??= []).Add((slot.Device, e));
    }

    /// <summary>Raises <see cref="DeviceFailed"/>; called outside the frame lock so a handler that waits on another thread can't deadlock a Detach.</summary>
    void Report(List<(ILightingDevice, Exception)>? dropped)
    {
        if (dropped is null) return;
        foreach (var (device, error) in dropped) DeviceFailed?.Invoke(device, error);
    }

    static void Mirror(Slot slot)
    {
        lock (slot.ShownLock)
            for (int z = 0; z < slot.Buffers.Length; z++) slot.Buffers[z].CopyTo(slot.Shown[z]);
    }

    /// <summary>Matrix cells without an LED stay black, whatever the effect drew there.</summary>
    static void ClearAbsent(LedPoint[] points, Rgb[] buf)
    {
        for (int i = 0; i < buf.Length && i < points.Length; i++)
            if (!points[i].Present) buf[i] = Rgb.Black;
    }

    /// <summary>Sends black to every device once.</summary>
    public void RenderBlack() => RenderBlack(Now);

    /// <summary>
    /// Sends black to every device once, at <paramref name="time"/> (engine clock seconds, the clock
    /// <see cref="RenderKeepAlive"/> is given). A failure counts like a failed frame only for an
    /// <see cref="IKeepAlive"/> device; a device that stopped itself for safety is dropped at once.
    /// </summary>
    public void RenderBlack(double time) => SendBlack(time, all: true);

    /// <summary>
    /// While paused dark: sends black again to each device that implements <see cref="IKeepAlive"/> and
    /// was last sent black at least its <see cref="IKeepAlive.KeepAliveInterval"/> before
    /// <paramref name="time"/> (but no more often than a still theme is refreshed), and once to any
    /// device not sent black since it was attached. Other devices are left alone: they keep the black
    /// frame they have. A keep-alive device's failures count like failed frames, so one that keeps
    /// failing is dropped and reported through <see cref="DeviceFailed"/> even though no normal frame is
    /// sent; any device that stopped itself for safety is dropped on its failure. The engine thread
    /// calls this while paused with blackout, waking in time for the next one due; tests and hosts
    /// without a thread can call it directly.
    /// </summary>
    /// <param name="time">Engine clock seconds, as given to <see cref="RenderBlack(double)"/>.</param>
    /// <returns>Seconds until the next keep-alive is due, or <see cref="double.PositiveInfinity"/> if no device needs one.</returns>
    public double RenderKeepAlive(double time) => SendBlack(time, all: false);

    double Now => _clock.Elapsed.TotalSeconds;

    /// <summary>
    /// Black to every device (<paramref name="all"/>) or to those whose keep-alive is due. Returns seconds
    /// until the next one is. With <paramref name="onlyWhileDark"/> (the engine thread) nothing is sent
    /// if <see cref="Resume"/> came in meanwhile, so a resumed device doesn't get one stale black frame.
    /// </summary>
    double SendBlack(double time, bool all, bool onlyWhileDark = false)
    {
        double next = double.PositiveInfinity;
        List<(ILightingDevice, Exception)>? dropped = null; // allocated only when a device is dropped
        lock (_frameLock)
        {
            if (onlyWhileDark && !_dark) return next;
            foreach (var slot in _slots)
            {
                double interval = slot.Device is IKeepAlive k ? Math.Max(StillInterval, k.KeepAliveInterval.TotalSeconds) : double.PositiveInfinity;
                if (!all && !double.IsNaN(slot.DarkAt) && time - slot.DarkAt < interval)
                {
                    next = Math.Min(next, slot.DarkAt + interval - time);
                    continue;
                }
                // Also after a failure: a failing device is tried again at its interval, not on every wake.
                slot.DarkAt = time;
                next = Math.Min(next, interval);
                try
                {
                    for (int z = 0; z < slot.Buffers.Length; z++)
                    {
                        Array.Clear(slot.Buffers[z]);
                        slot.Device.SetZone(z, slot.Buffers[z]);
                    }
                    Mirror(slot); // the UI shows dark too
                    slot.Device.Flush();
                    // A calibration's extra row isn't part of the zone: darken it too (it is sent again on resume)
                    if (_calibration is { ExtraRow: { } row } cal && ReferenceEquals(cal.Device, slot.Device) && slot.Device is IMatrixRowProbe probe)
                    {
                        cal.SentColumn = int.MinValue;
                        Array.Clear(row);
                        probe.SendRow(probe.Rows, row);
                    }
                    if (slot.Device is IKeepAlive) slot.Failures = 0;
                }
                catch (Exception e)
                {
                    // Only keep-alive devices count black-frame failures (nothing else would ever tell the
                    // engine while dark); others are reported by the next normal frame, as before. A
                    // safety trip drops any device at once.
                    if (slot.Device is IKeepAlive or ISafetyTrip { TripReason: not null }) Failed(slot, e, ref dropped);
                }
            }
        }
        Report(dropped);
        return next;
    }

    void Loop()
    {
        while (!_stop)
        {
            double interval;
            if (_paused)
            {
                interval = 1;
                if (_dark)
                {
                    // Black to every device first, then keep-alives; wake in time for the next one due.
                    // Taken atomically: a Pause(true) landing after the _dark read is never lost.
                    bool first = Interlocked.Exchange(ref _blackoutPending, 0) != 0;
                    interval = Math.Clamp(SendBlack(Now, all: first, onlyWhileDark: true), MinPausedWait, 1);
                }
            }
            else if (_slots.Length == 0) interval = 1;
            else
            {
                RenderFrame(_clock.Elapsed.TotalSeconds);
                bool still = _theme is not { } t || t.IsStill;
                interval = still ? StillInterval : 1.0 / _fps;
            }
            _wake.WaitOne(TimeSpan.FromSeconds(interval));
        }
    }

    /// <summary>
    /// Stops the engine thread, waiting up to two seconds for a frame in progress. Check
    /// <see cref="Stopped"/> afterwards before disposing devices: a device stuck in a write can keep
    /// the thread alive past the wait.
    /// </summary>
    public void Dispose()
    {
        Thread? t;
        lock (_gate) { _disposed = true; t = _thread; }
        _stop = true;
        _wake.Set();
        if (t is not null && t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(2));
        // _wake is left to the GC: a late SetTheme from another thread must not hit a disposed handle
    }
}
