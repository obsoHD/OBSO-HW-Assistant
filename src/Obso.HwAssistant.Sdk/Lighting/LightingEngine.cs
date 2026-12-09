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
/// (raised on the engine thread) instead of stalling the others.</item>
/// </list>
/// Devices are disposed by whoever opened them, not by the engine: once <see cref="Detach"/> has
/// returned (or <see cref="Remove"/> and then <see cref="WaitForFrame"/>, or <see cref="Dispose"/> has returned with <see cref="Stopped"/> true) the engine no
/// longer touches the device and it may be disposed.
/// </summary>
public sealed class LightingEngine : IDisposable
{
    /// <summary>
    /// Consecutive failed frames before a device is dropped: about a second for an animated theme at
    /// 30 fps, about 15 seconds for a still theme, which is refreshed twice a second.
    /// </summary>
    public const int MaxFailures = 30;
    const double StillInterval = 0.5;

    sealed class Slot(ILightingDevice device, Rgb[][] buffers)
    {
        public readonly ILightingDevice Device = device;
        public readonly Rgb[][] Buffers = buffers;
        public int Failures;
        public double Brightness = 1; // per device, 0..1; written from any thread with Volatile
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

    volatile LightingTheme? _theme;
    long _sensorBits = BitConverter.DoubleToInt64Bits(double.NaN); // NaN = no reading
    volatile bool _paused;
    volatile bool _blackoutPending;
    double _master = 1;
    double _global = 1;
    int _fps = 30;

    long _frames;
    double _lastMs, _maxMs;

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

    public void SetTheme(LightingTheme? theme) { _theme = theme; _wake.Set(); }

    /// <summary>The theme's sensor reading, already normalised to 0..1, or null.</summary>
    public void SetSensor(double? normalised) =>
        Interlocked.Exchange(ref _sensorBits, BitConverter.DoubleToInt64Bits(normalised is { } v ? Math.Clamp(v, 0, 1) : double.NaN));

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
    public void Attach(ILightingDevice device, double brightness)
    {
        ArgumentNullException.ThrowIfNull(device);
        var buffers = device.Zones.Select(z => new Rgb[Math.Max(0, z.LedCount)]).ToArray();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_slots.Any(s => ReferenceEquals(s.Device, device))) return;
            _slots = [.. _slots, new Slot(device, buffers) { Brightness = Math.Clamp(double.IsNaN(brightness) ? 1 : brightness, 0, 1) }];
            if (_thread is null)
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

    /// <summary>Stops sending frames, e.g. on sleep or lock. With blackout, turns every LED off first.</summary>
    public void Pause(bool blackout)
    {
        _blackoutPending = blackout;
        _paused = true;
        _wake.Set();
    }

    public void Resume() { _paused = false; _blackoutPending = false; _wake.Set(); }

    /// <summary>
    /// Renders and sends one frame to every device at time <paramref name="time"/> (seconds). The
    /// engine thread calls this; tests and hosts without a thread can call it directly.
    /// </summary>
    public void RenderFrame(double time)
    {
        var theme = _theme;
        double sensorRaw = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _sensorBits));
        double? sensor = double.IsNaN(sensorRaw) ? null : sensorRaw;
        double master = Volatile.Read(ref _master) * Volatile.Read(ref _global);
        long started = Stopwatch.GetTimestamp();
        List<(ILightingDevice, Exception)>? dropped = null; // allocated only when a device is dropped

        lock (_frameLock)
        {
            foreach (var slot in _slots)
            {
                try
                {
                    var look = theme?.LookFor(slot.Device.Kind) ?? ThemeLook.Off;
                    var frame = new EffectFrame(time, look.Colors, look.Speed, look.Brightness * master * Volatile.Read(ref slot.Brightness), sensor, look.Intensity);
                    for (int z = 0; z < slot.Buffers.Length; z++)
                    {
                        var buf = slot.Buffers[z];
                        look.Effect.Render(frame, buf);
                        slot.Device.SetZone(z, buf);
                    }
                    slot.Device.Flush();
                    slot.Failures = 0;
                }
                catch (Exception e)
                {
                    if (++slot.Failures >= MaxFailures && Detach(slot.Device)) (dropped ??= []).Add((slot.Device, e));
                }
            }
        }
        // Raised outside the frame lock so a handler that waits on another thread can't deadlock a Detach.
        if (dropped is not null)
            foreach (var (device, error) in dropped) DeviceFailed?.Invoke(device, error);

        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Volatile.Write(ref _lastMs, ms);
        if (ms > Volatile.Read(ref _maxMs)) Volatile.Write(ref _maxMs, ms);
        Interlocked.Increment(ref _frames);
    }

    /// <summary>Sends black to every device once.</summary>
    public void RenderBlack()
    {
        lock (_frameLock)
        {
            foreach (var slot in _slots)
            {
                try
                {
                    for (int z = 0; z < slot.Buffers.Length; z++)
                    {
                        Array.Clear(slot.Buffers[z]);
                        slot.Device.SetZone(z, slot.Buffers[z]);
                    }
                    slot.Device.Flush();
                }
                catch (Exception) { /* a device that can't go dark is reported by the next normal frame */ }
            }
        }
    }

    void Loop()
    {
        while (!_stop)
        {
            double interval;
            if (_paused)
            {
                if (_blackoutPending) { _blackoutPending = false; RenderBlack(); }
                interval = 1;
            }
            else if (_slots.Length == 0) interval = 1;
            else
            {
                RenderFrame(_clock.Elapsed.TotalSeconds);
                bool still = _theme is not { } t || (t.Look.IsStill && t.Parts is null);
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
