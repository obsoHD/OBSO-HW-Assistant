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
/// caller's thread, never on a UI thread unless the caller is one. <see cref="Remove"/>,
/// <see cref="Pause"/> and <see cref="Resume"/> only queue work for the control thread.
/// </para>
/// <para>
/// A device that throws <see cref="NotSupportedException"/> from <c>SetDuty</c> marks that channel
/// unsupported; it is never written again. Other write errors are shown and retried on the next tick.
/// </para>
/// </summary>
public sealed class FanController : IDisposable
{
    sealed class Entry(string id, IFanController device, int fan, FanCurveFollower follower, Func<TemperatureReading?> read)
    {
        public string Id { get; } = id;
        public IFanController Device { get; } = device;
        public int Fan { get; } = fan;
        public FanCurveFollower Follower { get; } = follower;
        public Func<TemperatureReading?> Read { get; set; } = read;
        public int? LastSent;
        public DateTime LastSentUtc;
        /// <summary>We've written to this fan since it was last handed back.</summary>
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
    volatile IReadOnlyList<FanChannelStatus> _status = [];
    Thread? _thread;
    volatile bool _stopping;
    volatile bool _released;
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

    /// <summary>Runs on the control thread before each tick, outside the lock: refresh sensor readings here.</summary>
    public Action? BeforeTick { get; set; }
    /// <summary>Raised on the control thread after each tick.</summary>
    public event Action? Ticked;

    /// <summary>One entry per channel, updated each tick.</summary>
    public IReadOnlyList<FanChannelStatus> Status => _status;
    public bool IsPaused { get { lock (_gate) return _paused || _pauseRequested; } }
    /// <summary>True once a <see cref="Pause"/> has been carried out (every fan handed back).</summary>
    public bool PauseApplied { get { lock (_gate) return _paused; } }

    /// <summary>
    /// Takes a fan under curve control, or updates its curve and source if it's already controlled
    /// (follower state is kept, so the change is step-limited like any other).
    /// </summary>
    public void Set(string id, IFanController device, int fan, FanCurve curve, Func<TemperatureReading?> readTemperature)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(curve);
        ArgumentNullException.ThrowIfNull(readTemperature);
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
            if (e is null) _entries.Add(new Entry(id, device, fan, new FanCurveFollower(curve, _tuning), readTemperature));
            else
            {
                e.Follower.Curve = curve;
                e.Read = readTemperature;
            }
            PublishStatus();
        }
    }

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

    /// <summary>After <see cref="Pause"/>: fans re-arm on their next good reading.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            _pauseRequested = false;
            _paused = false;
            foreach (var e in _entries) { e.Follower.Reset(); e.LastSent = null; }
        }
        Wake();
    }

    /// <summary>Starts the 1 Hz control thread.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            if (_thread is not null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "fan-control", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
    }

    void Run()
    {
        while (!_stopping)
        {
            Tick();
            _wake.WaitOne(Interval);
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
            }
            if (!_paused)
            {
                var now = _time.GetUtcNow().UtcDateTime;
                foreach (var e in _entries) Step(e, now);
            }
            PublishStatus();
        }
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
        bool due = e.LastSent != d || now - e.LastSentUtc >= ResendEvery;
        if (!due) return;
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
    /// Safe to call from any thread, more than once, and while a tick is stuck (it waits up to 2 s for
    /// the lock, then restores anyway; the drivers serialise their own access).
    /// </summary>
    public void RestoreAll()
    {
        _released = true;
        bool locked = false;
        try
        {
            Monitor.TryEnter(_gate, TimeSpan.FromSeconds(2), ref locked);
            Entry[] all;
            try { all = [.. _entries, .. _toRelease]; }
#pragma warning disable CA1031 // without the lock the list may be changing: fall back to what we can see
            catch (Exception) { all = [.. _entries]; }
#pragma warning restore CA1031
            _toRelease.Clear();
            Restore(all);
        }
        finally { if (locked) Monitor.Exit(_gate); }
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        Wake();
        var t = _thread;
        if (t is not null && t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(3));
        RestoreAll();
        if (t is null || !t.IsAlive) _wake.Dispose();
    }

    void Wake()
    {
        try { _wake.Set(); }
        catch (ObjectDisposedException) { /* already shut down: nothing left to wake */ }
    }
}
