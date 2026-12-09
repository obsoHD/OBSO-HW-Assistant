using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Fans;

/// <summary>
/// Optional for an <see cref="IFanController"/> that can hand a single fan back to automatic
/// control (a motherboard Super I/O can; a hub may only switch all its fans at once).
/// </summary>
public interface IFanChannelRelease
{
    void RestoreAuto(int fan);
}

/// <summary>Live state of one controlled fan, for the UI. Immutable snapshot.</summary>
/// <param name="Id">The caller's id for the fan.</param>
/// <param name="Celsius">Last reading of its source, if any.</param>
/// <param name="Duty">Last duty sent, or null while the fan is under BIOS/hub control.</param>
/// <param name="Target">Where the duty is heading.</param>
/// <param name="Safety">Why it's at 100 % (or waiting), if it is.</param>
/// <param name="Error">Last write error, if the last write failed.</param>
/// <param name="Unsupported">The device can't set this fan's speed; it is never written again.</param>
public sealed record FanChannelStatus(string Id, double? Celsius, int? Duty, double Target, FanSafety Safety, string? Error, bool Unsupported);

/// <summary>
/// Drives fans from curves at 1 Hz on its own background thread. Each channel reads its source
/// temperature through a delegate, runs a <see cref="FanCurveFollower"/>, and calls
/// <see cref="IFanController.SetDuty"/> only when the whole-percent duty changes (plus a slow
/// keep-alive resend).
/// <para>
/// Every write to a device happens on the control thread or, for <see cref="RestoreAll"/>, on the
/// caller's thread. <see cref="Remove"/>, <see cref="Pause"/> and <see cref="Resume"/> only queue work
/// for the control thread. After <see cref="RestoreAll"/> nothing is written again, even by a tick
/// that was stuck in a write while it ran.
/// </para>
/// <para>
/// A device that throws <see cref="NotSupportedException"/> from <c>SetDuty</c> marks that channel
/// unsupported; it is never written again. Other write errors are shown and retried on the next tick.
/// </para>
/// </summary>
public sealed class FanController : IDisposable
{
    sealed class Entry(string id, IFanController device, int fan, FanCurveFollower follower, double floor, Func<TemperatureReading?> read)
    {
        public string Id { get; } = id;
        public IFanController Device { get; } = device;
        public int Fan { get; } = fan;
        public FanCurveFollower Follower { get; set; } = follower;
        public double Floor { get; set; } = floor;
        public Func<TemperatureReading?> Read { get; set; } = read;
        public int? LastSent;
        public DateTime LastSentUtc;
        /// <summary>We've written to this fan (or started to) since it was last handed back.</summary>
        public bool Touched;
        public bool Unsupported;
        public string? Error;
        public double? Celsius;
    }

    readonly object _gate = new();
    readonly List<Entry> _entries = [];
    readonly List<Entry> _toRelease = [];
    readonly FanTuning _tuning;
    readonly TimeProvider _time;
    readonly AutoResetEvent _wake = new(false);
    readonly ManualResetEventSlim _pausedSignal = new(false);
    volatile IReadOnlyList<FanChannelStatus> _status = [];
    sealed class RunFlag { public volatile bool Stop; }
    Thread? _thread;
    RunFlag? _run;
    volatile bool _disposed;
    volatile bool _released;
    long _lastTickTicks;
    bool _paused;
    bool _pauseRequested;

    public FanController(FanTuning? tuning = null, TimeProvider? time = null)
    {
        _tuning = tuning ?? FanTuning.Default;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Time between ticks.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Even if the duty doesn't change, it's sent again this often (keep-alive, e.g. after the BIOS took a header back).</summary>
    public TimeSpan ResendEvery { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How long <see cref="RestoreAll"/> waits for a tick in progress before restoring anyway.</summary>
    public TimeSpan RestoreLockWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Runs on the control thread before each tick, outside the lock: refresh sensor readings here.</summary>
    public Action? BeforeTick { get; set; }
    /// <summary>Raised on the control thread after each tick.</summary>
    public event Action? Ticked;

    /// <summary>One entry per channel, updated each tick.</summary>
    public IReadOnlyList<FanChannelStatus> Status => _status;
    public bool IsPaused { get { lock (_gate) return _paused || _pauseRequested; } }
    /// <summary>True once a <see cref="Pause"/> has been carried out (every fan handed back).</summary>
    public bool PauseApplied { get { lock (_gate) return _paused; } }
    /// <summary>True after <see cref="RestoreAll"/>: nothing is written any more.</summary>
    public bool Released => _released;
    /// <summary>When the last tick finished (UTC), or null before the first. For a stall watchdog.</summary>
    public DateTime? LastTickUtc => Interlocked.Read(ref _lastTickTicks) is var t and > 0 ? new DateTime(t, DateTimeKind.Utc) : null;
    /// <summary>The control thread is running.</summary>
    public bool IsRunning { get { lock (_gate) return _thread is not null; } }

    /// <summary>
    /// No fan is controlled, none waits to be handed back and none is still in a state we set: nothing
    /// needs the control thread, and nothing would need restoring after a crash.
    /// </summary>
    public bool IsIdle { get { lock (_gate) return _entries.Count == 0 && _toRelease.Count == 0; } }

    /// <summary>
    /// Takes a fan under curve control, or updates its curve, source and floor if it's already controlled
    /// (follower state is kept unless the floor changes, so the change is step-limited like any other).
    /// </summary>
    /// <param name="id">The caller's id for the fan.</param>
    /// <param name="device">The device that drives it.</param>
    /// <param name="fan">Index into the device's fans.</param>
    /// <param name="curve">The curve to follow (raised to the floor).</param>
    /// <param name="readTemperature">Latest reading of the source, with its time; null if none.</param>
    /// <param name="minimumDuty">Duty floor for this fan: <see cref="FanCurve.MinimumDuty"/>, or <see cref="FanCurve.PumpMinimumDuty"/> for a pump.</param>
    public void Set(string id, IFanController device, int fan, FanCurve curve, Func<TemperatureReading?> readTemperature, double minimumDuty = FanCurve.MinimumDuty)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(curve);
        ArgumentNullException.ThrowIfNull(readTemperature);
        minimumDuty = Math.Clamp(minimumDuty, FanCurve.MinimumDuty, 100);
        curve = curve.WithFloor(minimumDuty);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            var e = _entries.Find(x => x.Id == id);
            if (e is not null && (!ReferenceEquals(e.Device, device) || e.Fan != fan))
            {
                _entries.Remove(e);
                _toRelease.Add(e);
                e = null;
            }
            if (e is null) _entries.Add(new Entry(id, device, fan, Follower(curve, minimumDuty), minimumDuty, readTemperature));
            else
            {
                if (Math.Abs(e.Floor - minimumDuty) > 1e-9)
                {
                    e.Follower = Follower(curve, minimumDuty);
                    e.Floor = minimumDuty;
                    e.LastSent = null;
                }
                e.Follower.Curve = curve;
                e.Read = readTemperature;
            }
            PublishStatus();
        }
    }

    FanCurveFollower Follower(FanCurve curve, double floor) => new(curve, _tuning with { MinimumDuty = Math.Max(_tuning.MinimumDuty, floor) });

    /// <summary>Hands one fan back to BIOS/hub control (done on the control thread). False if it wasn't controlled.</summary>
    public bool Remove(string id)
    {
        lock (_gate)
        {
            var e = _entries.Find(x => x.Id == id);
            if (e is null) return false;
            _entries.Remove(e);
            _toRelease.Add(e);
            PublishStatus();
        }
        Wake();
        return true;
    }

    /// <summary>Ids of the fans under control.</summary>
    public IReadOnlyList<string> Ids { get { lock (_gate) return _entries.Select(e => e.Id).ToArray(); } }

    /// <summary>Hands every fan back (e.g. before sleep) but keeps the channels; <see cref="Resume"/> takes them again.</summary>
    public void Pause()
    {
        lock (_gate) _pauseRequested = true;
        Wake();
    }

    /// <summary>Waits (without holding anything) until a <see cref="Pause"/> has been carried out by the control thread.</summary>
    public bool WaitPaused(TimeSpan timeout)
    {
        try { return _pausedSignal.Wait(timeout); }
        catch (ObjectDisposedException) { return true; } // disposed: everything was handed back
    }

    /// <summary>After <see cref="Pause"/>: fans re-arm on their next good reading.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            _pauseRequested = false;
            _paused = false;
            _pausedSignal.Reset();
            foreach (var e in _entries) { e.Follower.Reset(); e.LastSent = null; }
        }
        Wake();
    }

    /// <summary>Starts the 1 Hz control thread (again, after <see cref="StopThread"/>).</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_released || _disposed, this);
            if (_thread is not null) return;
            var flag = new RunFlag();
            var t = new Thread(() => Run(flag)) { IsBackground = true, Name = "fan-control", Priority = ThreadPriority.AboveNormal };
            _thread = t;
            _run = flag;
            t.Start();
        }
    }

    /// <summary>
    /// Stops the control thread to save resources while nothing is controlled. Doesn't wait for it.
    /// Fans still queued to be handed back are handed back by its last tick.
    /// </summary>
    public void StopThread()
    {
        lock (_gate)
        {
            if (_thread is null) return;
            _run!.Stop = true;
            _thread = null;
            _run = null;
        }
        Wake();
    }

    void Run(RunFlag flag)
    {
        while (true)
        {
            Tick();
            if (flag.Stop || _disposed) return;
            _wake.WaitOne(Interval);
            if (_disposed) return;
            if (flag.Stop) { Tick(); return; } // one last tick hands back anything queued
        }
    }

    /// <summary>One control step: releases queued fans, reads sources, sends duties. Public for tests.</summary>
    public void Tick()
    {
        if (_released) return;
        try { BeforeTick?.Invoke(); }
#pragma warning disable CA1031 // a failing sensor refresh shows up as stale readings, which the safety rules handle
        catch (Exception) { }
#pragma warning restore CA1031

        lock (_gate)
        {
            if (_released) return;
            ReleaseQueued();
            if (_pauseRequested && !_paused)
            {
                Restore(_entries);
                foreach (var e in _entries) { e.Follower.Reset(); e.LastSent = null; }
                _paused = true;
                _pausedSignal.Set();
            }
            if (!_paused)
            {
                var now = _time.GetUtcNow().UtcDateTime;
                foreach (var e in _entries)
                {
                    if (_released) break; // RestoreAll ran while an earlier write was stuck
                    Step(e, now);
                }
            }
            PublishStatus();
        }
        Interlocked.Exchange(ref _lastTickTicks, DateTime.UtcNow.Ticks);
        try { Ticked?.Invoke(); }
#pragma warning disable CA1031 // a listener must not stop fan control
        catch (Exception) { }
#pragma warning restore CA1031
    }

    void Step(Entry e, DateTime now)
    {
        TemperatureReading? reading;
        try { reading = e.Read(); }
#pragma warning disable CA1031 // a sensor that throws is a sensor without a reading: the safety rule applies
        catch (Exception) { reading = null; }
#pragma warning restore CA1031
        e.Celsius = reading?.Celsius;
        if (e.Unsupported) return;

        var duty = e.Follower.Update(reading, now);
        if (duty is null) return; // not armed yet: leave the fan alone

        int d = (int)Math.Round(duty.Value, MidpointRounding.AwayFromZero);
        d = Math.Clamp(d, (int)Math.Ceiling(e.Floor), 100); // the floor holds whatever the follower says
        bool due = e.LastSent != d || now - e.LastSentUtc >= ResendEvery;
        if (!due || _released) return;
        try
        {
            e.Touched = true;
            e.Device.SetDuty(e.Fan, d);
            e.LastSent = d;
            e.LastSentUtc = now;
            e.Error = null;
        }
        catch (NotSupportedException ex)
        {
            e.Unsupported = true;
            e.Touched = false; // nothing was changed
            e.LastSent = null;
            e.Error = ex.Message;
        }
#pragma warning disable CA1031 // any write failure is shown and retried next tick; the device's own Dispose restores auto
        catch (Exception ex)
        {
            e.LastSent = null;
            e.Error = ex.Message;
        }
#pragma warning restore CA1031
        // RestoreAll may have run while this write was stuck: hand the fan back again, after the write.
        if (_released && !e.Unsupported) { e.Touched = true; Restore([e]); }
    }

    void ReleaseQueued()
    {
        if (_toRelease.Count == 0) return;
        var batch = _toRelease.ToList();
        _toRelease.Clear();
        Restore(batch);
    }

    /// <summary>Hands the given fans back. Devices without per-fan release are restored whole, and their other fans re-sent.</summary>
    void Restore(IReadOnlyCollection<Entry> which)
    {
        foreach (var group in which.Where(e => e.Touched).GroupBy(e => e.Device))
        {
            var device = group.Key;
            if (device is IFanChannelRelease single)
            {
                foreach (var e in group) Try(() => single.RestoreAuto(e.Fan));
            }
            else
            {
                Try(device.RestoreAuto);
                // The whole device went back to auto: fans still under control must be sent again.
                foreach (var other in _entries.Where(x => ReferenceEquals(x.Device, device) && !which.Contains(x)))
                {
                    other.LastSent = null;
                    other.Touched = false;
                }
            }
            foreach (var e in group) { e.Touched = false; e.LastSent = null; }
        }
    }

    static void Try(Action restore)
    {
        try { restore(); }
#pragma warning disable CA1031 // restoring is best effort; a gone device has already returned to its own control
        catch (Exception) { }
#pragma warning restore CA1031
    }

    void PublishStatus() =>
        _status = _entries.Select(e => new FanChannelStatus(e.Id, e.Celsius, e.LastSent, e.Follower.Target, e.Follower.Safety, e.Error, e.Unsupported)).ToArray();

    /// <summary>
    /// Emergency and exit path: hands every fan back to BIOS/hub control and stops writing for good.
    /// Safe to call from any thread, more than once, and while a tick is stuck (it waits
    /// <see cref="RestoreLockWait"/> for the lock, then restores anyway; the drivers serialise their own
    /// access, and the stuck tick writes nothing more once it gets going again).
    /// </summary>
    public void RestoreAll()
    {
        _released = true;
        bool locked = false;
        try
        {
            Monitor.TryEnter(_gate, RestoreLockWait, ref locked);
            Entry[] all;
            try { all = [.. _entries, .. _toRelease]; }
#pragma warning disable CA1031 // without the lock the list may be changing: fall back to what we can see
            catch (Exception) { all = [.. _entries]; }
#pragma warning restore CA1031
            if (locked) _toRelease.Clear();
            Restore(all);
        }
        finally { if (locked) Monitor.Exit(_gate); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Thread? t;
        lock (_gate)
        {
            t = _thread;
            _thread = null;
            if (_run is not null) _run.Stop = true;
            _run = null;
        }
        Wake();
        if (t is not null && t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(3));
        RestoreAll();
        _pausedSignal.Set(); // anyone waiting for a pause: everything is handed back now
    }

    void Wake()
    {
        try { _wake.Set(); }
        catch (ObjectDisposedException) { /* already shut down: nothing left to wake */ }
    }
}
