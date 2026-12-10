using System.Diagnostics;
using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using static Obso.HwAssistant.Drivers.Corsair.BragiProtocol;

namespace Obso.HwAssistant.Drivers.Corsair;

/// <summary>
/// An open iCUE LINK System Hub: one lighting zone per lit child device (fans, LS adapter) and
/// fan speed / temperature readings for the fan-control feature. Setting fan speeds is not
/// supported yet (see <see cref="SetDuty"/>).
/// <para>
/// The device entry is "preview": lighting was tested on one QX fan (#23). Fan speeds in software
/// mode are not verified yet, so the hub is opened with a cooling guard: a hub with any child we
/// don't know (a pump or AIO, for example), or whose fan speeds can't be read, is refused, and if a
/// fan that was spinning before we took over nearly stops or stops reporting, the hub goes back to
/// hardware mode and lighting stops (see <see cref="CheckCooling"/>).
/// </para>
/// <para>
/// Every request is answered by one input report; a missing or failed answer is an
/// <see cref="IOException"/>. A reply that arrives late (after its request timed out) is drained or
/// skipped, so it is never taken as the answer to a later request (see <see cref="Exchange"/>). All buffers are allocated once, so <see cref="SetZone"/> and
/// <see cref="Flush"/> don't allocate. Calls are serialised with a lock because lighting and fan
/// control may run on different threads.
/// </para>
/// </summary>
public sealed class LinkHubDevice : ILightingDevice, IFanController, ISafetyTrip, IKeepAlive
{
    /// <summary>
    /// How often the hub must get a frame to stay in software mode. Left without lighting writes for a
    /// short while, the hub drops back to its own built-in lighting (seen on real hardware: a fan lit up
    /// at night while the lights were off). Re-sending black every 5 s held it dark all night, so this
    /// is a tested-safe value, not the hub's exact timeout (which we don't know).
    /// </summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(5);
    /// <summary>
    /// A frame sent after at least this long without one first takes the hub back into software mode
    /// and reopens the lighting endpoint, in case it timed out meanwhile (system sleep, a stall).
    /// <see cref="KeepAlive"/> + 1 s: the engine sends keep-alives about every 5.0 s, so the 1 s margin
    /// keeps those (and normal frames) from re-arming even when the engine thread runs a little late,
    /// while any gap the 5 s test didn't cover re-arms. The hub's real timeout is unknown (#23).
    /// </summary>
    internal static readonly TimeSpan DefaultRearmAfter = KeepAlive + TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the hub's answer to a request.</summary>
    internal const int ReplyTimeoutMs = 500;
    /// <summary>Shorter wait when closing handles that may not be open; failures there are ignored.</summary>
    internal const int QuietTimeoutMs = 100;
    /// <summary>Most stale input reports thrown away before a request (see <see cref="DrainStale"/>).</summary>
    internal const int MaxDrainReads = 16;
    /// <summary>Most replies to other commands skipped while waiting for the answer to a request.</summary>
    internal const int MaxSkippedReplies = 8;
    /// <summary>Child list can span two reads (research), so room for two payloads.</summary>
    const int MaxEndpointReads = 2;
    const int MaxChannels = 32;

    /// <summary>
    /// Fans at or below this speed before the takeover (unpowered, or stopped by their curve) are not
    /// watched. Also the near-stop floor: a watched fan is in trouble below this (or below
    /// <see cref="GuardDropRatio"/> of its baseline, if that is lower).
    /// </summary>
    internal const int GuardMinBaselineRpm = 300;
    /// <summary>Share of a fan's baseline under which it counts as nearly stopped, when that is below <see cref="GuardMinBaselineRpm"/>.</summary>
    internal const double GuardDropRatio = 0.6;
    /// <summary>Checks in a row that must see a stopped or nearly stopped fan before the guard trips.</summary>
    internal const int GuardSlowChecks = 2;
    /// <summary>Speed reads in a row that must fail before the guard trips.</summary>
    internal const int GuardFailedReads = 3;
    /// <summary>How often the cooling guard reads the fan speeds.</summary>
    internal static readonly TimeSpan DefaultCoolingCheckInterval = TimeSpan.FromSeconds(2);

    readonly IHidDevice _hid;
    readonly byte _deviceId;
    readonly int _lsAdapterFallbackLeds;
    readonly byte[] _out;
    readonly byte[] _in;
    readonly byte[] _payload;
    readonly int[] _readings = new int[MaxChannels];
    readonly byte[] _drain;
    readonly object _gate = new();

    // Cooling guard: speed per hub channel before the takeover (0 = not watched).
    readonly int[] _baseline = new int[MaxChannels];
    readonly TimeSpan _checkInterval;
    readonly bool _backgroundCheck;
    int _watched;
    long _lastCheck;
    // Bad checks in a row, per hub channel: a fan must be stopped or nearly stopped on
    // GuardSlowChecks checks in a row itself, so two fans each bad once don't add up to a trip.
    readonly int[] _slowChecks = new int[MaxChannels];
    int _failedReads;
    // Written under _gate; volatile so TripReason can be read from the UI thread without waiting on a device write.
    volatile string? _tripReason;
    Timer? _guardTimer;

    LightingZone[] _zones = [];
    int[] _zoneOffsets = [];
    byte[] _rgb = [];
    FanChannel[] _fans = [];
    int[] _fanReadingIndex = [];

    bool _identified;
    bool _software;
    bool _tookOver; // a software-mode request was sent, so Dispose must hand the hub back
    bool _lightingOpen;
    bool _disposed;

    // Software-mode keep-alive (see Rearm): when the last frame went through, and whether the next one
    // must re-enter software mode first (the last one failed part-way).
    readonly TimeSpan _rearmAfter;
    long _lastFrame;
    bool _rearm;

    /// <param name="coolingCheckInterval">How often the cooling guard reads fan speeds; null for <see cref="DefaultCoolingCheckInterval"/>.</param>
    /// <param name="backgroundCheck">
    /// Also run the guard on a timer, so it keeps watching while no frames are sent (lighting paused,
    /// screen off). Tests turn it off to stay single-threaded.
    /// </param>
    /// <param name="rearmAfter">Gap between frames after which a frame re-enters software mode first; null for <see cref="DefaultRearmAfter"/>.</param>
    internal LinkHubDevice(IHidDevice hid, string name, DeviceKind kind, byte deviceId, int lsAdapterFallbackLeds,
        TimeSpan? coolingCheckInterval = null, bool backgroundCheck = true, TimeSpan? rearmAfter = null)
    {
        _hid = hid;
        _rearmAfter = rearmAfter ?? DefaultRearmAfter;
        _checkInterval = coolingCheckInterval ?? DefaultCoolingCheckInterval;
        _backgroundCheck = backgroundCheck;
        Name = name;
        Kind = kind;
        _deviceId = deviceId;
        _lsAdapterFallbackLeds = lsAdapterFallbackLeds;
        _out = new byte[hid.OutputReportLength];
        _in = new byte[Math.Max(hid.InputReportLength, MinReportLength)];
        _payload = new byte[_in.Length * MaxEndpointReads];
        _drain = new byte[_in.Length];
    }

    public string Name { get; }
    public DeviceKind Kind { get; }
    public IReadOnlyList<LightingZone> Zones => _zones;
    public IReadOnlyList<FanChannel> Fans => _fans;

    /// <summary>Children found on the hub, in hub order (empty ports skipped).</summary>
    public IReadOnlyList<BragiChild> Children { get; private set; } = [];

    /// <summary>Hub channels the cooling guard watches (fans spinning above <see cref="GuardMinBaselineRpm"/> before the takeover).</summary>
    public int WatchedFans { get { lock (_gate) return _watched; } }

    /// <summary>True once the cooling guard handed the hub back to hardware mode; lighting stays off until it is opened again.</summary>
    public bool CoolingTripped => _tripReason is not null;

    /// <summary>
    /// Why the cooling guard stopped the hub, or null while it hasn't. Never waits on the hub (no lock),
    /// so the app can poll it from the UI thread; set by a frame or by the guard's timer while no frames
    /// are sent (lighting paused), which is how the app notices a trip it would otherwise never see.
    /// </summary>
    public string? TripReason => _tripReason;

    /// <summary><see cref="KeepAlive"/>: the engine re-sends black this often while the lights are off.</summary>
    public TimeSpan KeepAliveInterval => KeepAlive;

    // ---- Startup ----------------------------------------------------------------------------

    /// <summary>
    /// Checks that the endpoint really is a Bragi device that answers, before anything that changes
    /// its state is sent: a ping, or failing that a read of the mode property.
    /// </summary>
    internal bool Identify()
    {
        lock (_gate)
        {
            _identified = TryQuiet(CmdPing) || TryGetModeQuiet();
            return _identified;
        }
    }

    bool TryGetModeQuiet()
    {
        GetProperty(_out, _deviceId, PropMode);
        return TrySendQuiet(CmdGetProperty, ReplyTimeoutMs);
    }

    bool TryQuiet(byte command)
    {
        Begin(_out, _deviceId, command);
        return TrySendQuiet(command, ReplyTimeoutMs);
    }

    /// <summary>
    /// Takes the hub over: closes handles another app may have left open, checks the child list and
    /// notes the fan speeds (cooling guard), switches to software mode, reads the child list again and
    /// opens the lighting endpoint.
    /// </summary>
    /// <param name="allowUntested">
    /// Keep a hub the guard would refuse: children we don't know (pumps, AIOs, new types; their
    /// lighting is skipped) or fan speeds that can't be read. Only for the developer setting
    /// <c>lighting.allowUntestedDrivers</c>; the speed check still runs on fans it can watch.
    /// </param>
    /// <returns>
    /// Null if the hub was taken over, or why it was refused: a child we don't know, or fan speeds
    /// that can't be read. A refused hub is back in hardware mode (or was never taken out of it). The
    /// caller disposes the device either way on refusal.
    /// </returns>
    internal string? Initialize(bool allowUntested = false)
    {
        lock (_gate)
        {
            if (!_identified) throw new InvalidOperationException("Identify the hub first.");

            // TODO verify on hardware: coexistence with iCUE/SignalRGB. They serialise access to Corsair
            // devices with a named global mutex; its name isn't in any public documentation we could
            // find, so we don't take it yet.

            // Stale handles from a previous session or another app: close, ignoring "not open".
            CloseQuiet(HandleLighting);
            CloseQuiet(HandleBackground);
            CloseQuiet(HandleAuxiliary);

            // COOLING RISK (#23): in software mode the hub may stop running its stored fan and pump
            // curves and wait for the host to send speeds. SignalRGB's plugin keeps writing fan speeds
            // the whole time it holds the hub in software mode, which suggests it does. We don't send
            // speeds (SetDuty is not supported yet). The hardware test lit one QX fan, but that fan had
            // no power, so fan speeds in software mode are still unverified. Hence the cooling guard:
            //  1. Children are read before the mode changes, if the hub answers that in hardware mode,
            //     and again after; any type we don't know (a pump or AIO above all) refuses the hub.
            //  2. Fan speeds are noted in hardware mode (refused if they can't be read at all);
            //     CheckCooling hands the hub back if a fan that was spinning nearly stops or stops
            //     reporting.
            // TODO verify on hardware (#23): fan and pump speeds after entering software mode with no
            // speed writes, and whether the child list and speeds can be read in hardware mode.
            if (TryReadChildren() is { } before && !allowUntested && HasUnknownChild(before))
                return RefusedUnknownChild; // nothing changed yet: still in hardware mode

            bool speedsRead = TakeBaseline();
            _tookOver = true; // set before sending: a request that timed out may still have switched the hub
            SetMode(ModeSoftware);
            // TODO verify on hardware: whether the hub needs a moment after entering software mode before
            // the child list is complete. We deliberately don't copy SignalRGB's fixed long wait.

            var children = ReadChildren();
            if (!allowUntested && HasUnknownChild(children))
            {
                RestoreHardwareQuiet();
                return RefusedUnknownChild;
            }
            // Speeds unreadable or all invalid in hardware mode: note them right after the switch
            // instead, before a fan that is no longer driven could have slowed down much.
            if (!speedsRead || _watched == 0) speedsRead |= TakeBaseline();
            // Fail closed: a guard that can't read speeds can't watch anything. "Unwatched" is only for
            // a read that worked and showed no spinning fan (unpowered fans).
            if (!speedsRead && !allowUntested)
            {
                RestoreHardwareQuiet();
                return RefusedNoSpeeds;
            }

            var sections = new List<int>();
            if (children.Any(c => c.Type == TypeLsAdapter)) ReadAdapterSections(sections);
            BuildLayout(children, sections);

            Command(b => OpenEndpoint(b, _deviceId, HandleLighting, EndpointLighting), CmdOpenEndpoint);
            _lightingOpen = true;

            _lastCheck = _lastFrame = Stopwatch.GetTimestamp();
            if (_watched > 0 && _backgroundCheck)
            {
                // Twice per interval, so a check skipped because a frame just made one is never more than half an interval late.
                var period = _checkInterval / 2;
                _guardTimer = new Timer(_ => OnGuardTimer(), null, period, period);
            }
            return null;
        }
    }

    internal const string RefusedUnknownChild = "Not lit: the hub has a part OBSO doesn't know (possibly a pump), so OBSO leaves it to its own fan curves.";
    internal const string RefusedNoSpeeds = "Not lit: the hub didn't report its fan speeds, so OBSO can't watch the fans while it drives the lighting.";

    static bool HasUnknownChild(List<BragiChild> children) => children.Exists(c => !IsKnownType(c.Type));

    /// <summary>The child list, or null if the hub doesn't give it (for example in hardware mode).</summary>
    List<BragiChild>? TryReadChildren()
    {
        try { return ReadChildren(); }
        catch (IOException) { return null; }
    }

    List<BragiChild> ReadChildren()
    {
        var children = new List<BragiChild>();
        int len = OpenAndRead(EndpointChildren, _payload);
        try
        {
            if (!TryParseChildren(_payload.AsSpan(0, len), children))
            {
                len += ReadMore(_payload.AsSpan(len));
                if (!TryParseChildren(_payload.AsSpan(0, len), children))
                    throw new IOException("The hub's child list is incomplete.");
            }
        }
        finally { CloseQuiet(HandleAuxiliary); }
        return children;
    }

    void ReadAdapterSections(List<int> sections)
    {
        try
        {
            int len = OpenAndRead(EndpointAdapterLeds, _payload);
            ParseAdapterSections(_payload.AsSpan(0, len), sections);
        }
        catch (IOException) { sections.Clear(); } // fall back to the device entry's LED count
        finally { CloseQuiet(HandleAuxiliary); }
    }

    /// <summary>Turns the child list into zones (one per lit child) and fans.</summary>
    internal void BuildLayout(List<BragiChild> children, List<int> adapterSections)
    {
        Children = children.ToArray();
        int adapters = children.Count(c => c.Type == TypeLsAdapter);
        var adapterLeds = SplitSections(adapterSections, adapters, _lsAdapterFallbackLeds);

        var zones = new List<LightingZone>();
        var offsets = new List<int>();
        var fans = new List<FanChannel>();
        var perType = new Dictionary<byte, int>();
        int total = 0, adapterIndex = 0;
        foreach (var c in children)
        {
            string? baseName = NameForType(c.Type);
            if (baseName is null) continue; // TODO verify on hardware: unknown types with LEDs would shift later children
            perType[c.Type] = perType.GetValueOrDefault(c.Type) + 1;
            int n = perType[c.Type];
            int sameType = children.Count(x => x.Type == c.Type);
            string name = IsFan(c.Type) || sameType > 1 ? $"{baseName} {n}" : baseName;

            int leds = c.Type == TypeLsAdapter ? adapterLeds[adapterIndex++] : LedsForType(c.Type);
            if (leds > 0)
            {
                zones.Add(new LightingZone(name, leds));
                offsets.Add(total * 3);
                total += leds;
            }
            if (IsFan(c.Type)) fans.Add(new FanChannel(name, c.Channel));
        }

        _zones = zones.ToArray();
        _zoneOffsets = offsets.ToArray();
        _rgb = new byte[total * 3];
        _fans = fans.ToArray();
        _fanReadingIndex = fans.Select(f => f.Channel).ToArray();
    }

    static int[] SplitSections(List<int> sections, int adapters, int fallback)
    {
        var result = new int[adapters];
        if (adapters == 0) return result;
        if (sections.Count == 0)
        {
            Array.Fill(result, fallback);
            return result;
        }
        int per = Math.Max(1, sections.Count / adapters);
        for (int i = 0; i < sections.Count; i++)
            result[Math.Min(i / per, adapters - 1)] += sections[i];
        return result;
    }

    // ---- Lighting -----------------------------------------------------------------------------

    public void SetZone(int zone, ReadOnlySpan<Rgb> leds)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(zone);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(zone, _zones.Length);
            int n = Math.Min(leds.Length, _zones[zone].LedCount);
            var dst = _rgb.AsSpan(_zoneOffsets[zone], n * 3);
            for (int i = 0; i < n; i++)
            {
                dst[i * 3] = leds[i].R;
                dst[i * 3 + 1] = leds[i].G;
                dst[i * 3 + 2] = leds[i].B;
            }
        }
    }

    /// <summary>
    /// Sends the frame: a write-endpoint packet with the length and data type, then stream packets
    /// with the rest, each answered by the hub. Skipped while the hub is in hardware mode (after
    /// <see cref="RestoreAuto"/>). Runs the cooling guard when it is due (at most every couple of
    /// seconds, without allocating). After a long gap since the last frame, or a frame that failed,
    /// first takes the hub back into software mode (see <see cref="Rearm"/>).
    /// TODO verify on hardware (#23): SignalRGB doesn't read a reply after stream packets, OpenRGB does;
    /// we wait for one (a late or missing one is handled by <see cref="Exchange"/>).
    /// </summary>
    /// <exception cref="IOException">
    /// The hub didn't answer, or the cooling guard tripped (nothing is sent; the message says which
    /// fan), so the engine drops the device and the app shows why.
    /// </exception>
    public void Flush()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_tripReason is { } tripped) throw new IOException(tripped);
            if (!_software || !_lightingOpen || _rgb.Length == 0) return;
            if (_watched > 0 && Stopwatch.GetElapsedTime(_lastCheck) >= _checkInterval && !CheckCoolingLocked())
                throw new IOException(_tripReason);
            bool rearm = _rearm || Stopwatch.GetElapsedTime(_lastFrame) >= _rearmAfter;
            _rearm = true; // stays set if anything below fails, so the next frame re-arms first
            if (rearm) Rearm();
            // Waiting for each answer paces the packets; SignalRGB leaves ~1 ms between them.
            // TODO verify on hardware: whether an extra delay is still needed between packets.
            int sent = WriteFirst(_out, LightingDeviceId(_deviceId, true), HandleLighting, DataTypeLighting, _rgb);
            Exchange(CmdWriteEndpoint, ReplyTimeoutMs);
            while (sent < _rgb.Length)
            {
                sent += WriteContinuation(_out, LightingDeviceId(_deviceId, false), HandleLighting, _rgb.AsSpan(sent));
                Exchange(CmdStreamEndpoint, ReplyTimeoutMs);
            }
            _rearm = false;
            _lastFrame = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// Takes the hub back into software mode and reopens the lighting endpoint, with the same requests
    /// as <see cref="Initialize"/>. Left without frames for a while the hub drops back to its own
    /// lighting (see <see cref="KeepAlive"/>); after that, frames may no longer show until it is taken
    /// over again. So the first frame after a gap of <see cref="DefaultRearmAfter"/> or more (the
    /// engine wasn't sending: system sleep, a stall) or after a failed frame does this first. Harmless
    /// if the hub never left software mode. Only from <see cref="Flush"/>, so never after
    /// <see cref="RestoreAuto"/> or a cooling trip (Flush sends nothing then). The cooling guard keeps
    /// its baseline: the fans it watches are the same.
    /// TODO verify on hardware (#23): how long the hub's software-mode timeout is, and whether a frame
    /// sent to a hub that has timed out fails (so the next frame re-arms) or is silently ignored.
    /// </summary>
    void Rearm()
    {
        SetMode(ModeSoftware);
        CloseQuiet(HandleLighting); // may or may not still be open
        OpenEndpoint(_out, _deviceId, HandleLighting, EndpointLighting);
        Exchange(CmdOpenEndpoint, ReplyTimeoutMs);
    }

    // ---- Cooling guard ------------------------------------------------------------------------

    /// <summary>
    /// Notes each channel's speed as the guard's baseline; only fans above <see cref="GuardMinBaselineRpm"/>
    /// are watched. Returns false (baseline unchanged) if the speeds couldn't be read.
    /// </summary>
    bool TakeBaseline()
    {
        int count = ReadReadings(EndpointFanRpm);
        if (count < 0) return false;
        Array.Clear(_baseline);
        Array.Clear(_slowChecks);
        _watched = 0;
        for (int ch = 0; ch < count; ch++)
        {
            if (_readings[ch] <= GuardMinBaselineRpm) continue; // invalid (int.MinValue), stopped or unpowered
            _baseline[ch] = _readings[ch];
            _watched++;
        }
        return true;
    }

    /// <summary>
    /// Reads the fan speeds. If a watched fan has nearly stopped (reads 0, has no reading, or is below
    /// <see cref="GuardMinBaselineRpm"/> or <see cref="GuardDropRatio"/> of its baseline, whichever is
    /// lower) on <see cref="GuardSlowChecks"/> checks in a row (counted per fan: one fan bad once and
    /// another bad the next time is not a trip), or the read itself fails
    /// <see cref="GuardFailedReads"/> times in a row, hands the hub back to hardware mode so its stored
    /// curves run, and stops lighting for good (until the device is opened again). A curve slowing a
    /// fan down normally doesn't trip it. Fans that weren't spinning before the takeover are not
    /// watched. Called by <see cref="Flush"/> when due, and by a timer while no frames are sent.
    /// </summary>
    /// <returns>True if cooling looks fine (or not yet bad long enough); false if the guard has tripped.</returns>
    internal bool CheckCooling()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CheckCoolingLocked();
        }
    }

    bool CheckCoolingLocked()
    {
        _lastCheck = Stopwatch.GetTimestamp();
        if (_tripReason is not null) return false;
        if (_watched == 0 || !_software) return true; // nothing to watch, or the hub's own curves already run
        int count = ReadReadings(EndpointFanRpm);
        if (count < 0)
        {
            // A failed read says nothing about any one fan: the per-fan counts are left as they were.
            if (++_failedReads < GuardFailedReads) return true;
            TripCooling("the hub did not answer the fan speed read");
            return false;
        }
        _failedReads = 0;
        int trippedCh = -1;
        for (int ch = 0; ch < MaxChannels; ch++)
        {
            int baseline = _baseline[ch];
            if (baseline == 0) continue;
            int now = ch < count ? _readings[ch] : int.MinValue;
            double floor = Math.Min(baseline * GuardDropRatio, GuardMinBaselineRpm);
            if (now != int.MinValue && now > 0 && now >= floor) _slowChecks[ch] = 0; // this fan is fine
            else if (++_slowChecks[ch] >= GuardSlowChecks && trippedCh < 0) trippedCh = ch; // keep counting the others
        }
        if (trippedCh < 0) return true;
        int last = trippedCh < count ? _readings[trippedCh] : int.MinValue;
        string reading = last == int.MinValue ? "no reading" : $"{last} rpm";
        TripCooling($"the fan on hub channel {trippedCh} went from {_baseline[trippedCh]} rpm to {reading}");
        return false;
    }

    void TripCooling(string what)
    {
        _guardTimer?.Dispose();
        _guardTimer = null;
        bool handedBack = RestoreHardwareQuiet();
        // Set last, after the hand-back: a poller that sees the reason sees a hub already handed back.
        _tripReason = handedBack
            ? $"Cooling guard: {what}, so the hub was handed back to its own fan curves and lighting stopped."
            : $"Cooling guard: {what}. OBSO tried to hand the hub back to its own fan curves (the hub didn't confirm) and stopped lighting.";
    }

    /// <summary>Back to hardware mode. Returns false if the hub didn't confirm (Dispose tries again).</summary>
    bool RestoreHardwareQuiet()
    {
        try
        {
            SetMode(ModeHardware);
            return true;
        }
#pragma warning disable CA1031 // a failed hand-back must not stop the guard from marking the trip
        catch (Exception) { return false; }
#pragma warning restore CA1031
    }

    void OnGuardTimer()
    {
        lock (_gate)
        {
            if (_disposed || _tripReason is not null || Stopwatch.GetElapsedTime(_lastCheck) < _checkInterval) return; // a frame checked recently
#pragma warning disable CA1031 // a timer callback must never throw; a failed read already trips the guard
            try { CheckCoolingLocked(); }
            catch (Exception) { }
#pragma warning restore CA1031
        }
    }

    // ---- Fans ---------------------------------------------------------------------------------

    public bool TryReadRpm(Span<int> rpm)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int count = ReadReadings(EndpointFanRpm);
            if (count < 0) return false;
            for (int i = 0; i < _fans.Length && i < rpm.Length; i++)
            {
                int ch = _fanReadingIndex[i];
                rpm[i] = ch < count && _readings[ch] != int.MinValue ? _readings[ch] : -1;
            }
            return true;
        }
    }

    public int TryReadTemperatures(Span<double> celsius)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int count = ReadReadings(EndpointTemperatures);
            if (count < 0) return -1;
            // TODO verify on hardware: which channels carry probes (fans without sensors report invalid).
            for (int i = 0; i < count && i < celsius.Length; i++)
                celsius[i] = _readings[i] == int.MinValue ? double.NaN : _readings[i] / 10.0;
            return count;
        }
    }

    int ReadReadings(byte endpoint)
    {
        try
        {
            int len = OpenAndRead(endpoint, _payload);
            return ParseReadings(_payload.AsSpan(0, len), _readings);
        }
        catch (IOException) { return -1; }
        finally { CloseQuiet(HandleAuxiliary); }
    }

    /// <summary>
    /// Not supported yet: the fan speed write (endpoint 0x18) has not been tested on a real hub, and a
    /// wrong packet could stop fans or the pump. <see cref="BragiProtocol.FanSpeedPayload"/> is kept,
    /// with its tests, for when #23 verifies it.
    /// </summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void SetDuty(int fan, int percent)
    {
        lock (_gate) ObjectDisposedException.ThrowIf(_disposed, this);
        throw new NotSupportedException("Fan speed control on the iCUE LINK hub is not verified yet (#23).");
    }

    /// <summary>
    /// Puts the hub in hardware mode, where its stored fan curves (and stored lighting) run. Lighting
    /// frames are skipped from then on, until the device is opened again.
    /// TODO verify on hardware (#23): whether software mode without speed writes already follows the
    /// stored curves, which would let us keep lighting while fans run on auto.
    /// </summary>
    public void RestoreAuto()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_software) SetMode(ModeHardware);
        }
    }

    // ---- Shutdown -----------------------------------------------------------------------------

    /// <summary>Closes our handles and hands the hub back to hardware mode. Best effort, never throws.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _guardTimer?.Dispose(); // a callback already waiting on the lock sees _disposed
            try
            {
                // Only a hub we switched to software mode is switched back: one refused before the
                // switch (or held by another program) is left as it was found.
                if (_identified && _tookOver)
                {
                    if (_lightingOpen) CloseQuiet(HandleLighting);
                    CloseQuiet(HandleAuxiliary);
                    SetProperty(_out, _deviceId, PropMode, ModeHardware);
                    TrySendQuiet(CmdSetProperty, ReplyTimeoutMs);
                }
            }
#pragma warning disable CA1031 // Dispose is best effort: an unplugged hub must not crash shutdown
            catch (Exception) { }
            try { _hid.Dispose(); }
            catch (Exception) { }
#pragma warning restore CA1031
            _software = false;
            _lightingOpen = false;
        }
    }

    // ---- Transport helpers ------------------------------------------------------------------

    void SetMode(int mode)
    {
        SetProperty(_out, _deviceId, PropMode, mode);
        Exchange(CmdSetProperty, ReplyTimeoutMs);
        _software = mode == ModeSoftware;
    }

    void Command(Action<byte[]> build, byte command)
    {
        build(_out);
        Exchange(command, ReplyTimeoutMs);
    }

    /// <summary>
    /// Opens <paramref name="endpoint"/> on the auxiliary handle and reads it once. Caller closes the
    /// handle. Doesn't allocate, so the cooling guard can run from <see cref="Flush"/>.
    /// </summary>
    int OpenAndRead(byte endpoint, Span<byte> dest)
    {
        OpenEndpoint(_out, _deviceId, HandleAuxiliary, endpoint);
        Exchange(CmdOpenEndpoint, ReplyTimeoutMs);
        ReadEndpoint(_out, _deviceId, HandleAuxiliary);
        int n = Exchange(CmdReadEndpoint, ReplyTimeoutMs);
        return CopyPayload(ReplyPayloadOffset, n, dest);
    }

    /// <summary>
    /// Second read of a long endpoint. A follow-up reply has no status byte: its payload starts where
    /// a first reply has the status (SignalRGB and OpenRGB check no status there), so the status is
    /// not checked; the reply must still answer the read and carry at least one payload byte.
    /// TODO verify on hardware (#23): payload offset of follow-up reads.
    /// </summary>
    int ReadMore(Span<byte> dest)
    {
        ReadEndpoint(_out, _deviceId, HandleAuxiliary);
        int n = Exchange(CmdReadEndpoint, ReplyTimeoutMs, checkStatus: false);
        if (n <= ReplyContinuationPayloadOffset) throw new IOException("The hub's follow-up read was too short.");
        return CopyPayload(ReplyContinuationPayloadOffset, n, dest);
    }

    int CopyPayload(int offset, int replyLength, Span<byte> dest)
    {
        int len = Math.Clamp(replyLength - offset, 0, dest.Length);
        _in.AsSpan(offset, len).CopyTo(dest);
        return len;
    }

    /// <summary>
    /// Sends <see cref="_out"/> and reads the answer. Throws <see cref="IOException"/> on any failure.
    /// <para>
    /// A request that timed out may still be answered later (closing a handle that isn't open, for
    /// example, is only waited on briefly). So that such a late reply is never taken as the answer to
    /// the next request: input reports already waiting are drained before the write, and replies whose
    /// command echo isn't <paramref name="command"/> are skipped. Both loops are bounded.
    /// </para>
    /// <para>
    /// <paramref name="checkStatus"/> is false only for follow-up reads of a long endpoint, whose
    /// payload starts at the byte a first reply uses for its status.
    /// </para>
    /// </summary>
    int Exchange(byte command, int timeoutMs, bool checkStatus = true)
    {
        int n;
        try
        {
            DrainStale();
            _hid.Write(_out);
            int skipped = 0;
            while (true)
            {
                n = _hid.Read(_in, timeoutMs);
                if (n <= 0) throw new IOException($"Corsair hub did not answer command 0x{command:X2}.");
                if (n > ReplyCommandOffset && _in[ReplyCommandOffset] == command) break;
                // A late answer to an earlier request: not ours, wait for the next one.
                if (++skipped > MaxSkippedReplies)
                    throw new IOException($"Corsair hub sent no reply matching command 0x{command:X2}.");
            }
        }
        catch (IOException) { throw; }
        catch (Exception ex) when (ex is TimeoutException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            throw new IOException($"Corsair hub transport failed on command 0x{command:X2}.", ex);
        }
        if (checkStatus && !IsOk(_in.AsSpan(0, n), command))
            throw new IOException($"Corsair hub refused command 0x{command:X2} (status 0x{_in[ReplyStatusOffset]:X2}).");
        return n;
    }

    /// <summary>Throws away input reports already waiting (late replies), reading without waiting, at most <see cref="MaxDrainReads"/>.</summary>
    void DrainStale()
    {
        for (int i = 0; i < MaxDrainReads; i++)
            if (_hid.Read(_drain, 0) <= 0) return;
    }

    bool TrySendQuiet(byte command, int timeoutMs)
    {
        try
        {
            Exchange(command, timeoutMs);
            return true;
        }
        catch (IOException) { return false; }
    }

    void CloseQuiet(byte handle)
    {
        CloseHandle(_out, _deviceId, handle);
        // A close that timed out may be answered just after we gave up. Drain once more right away so
        // that answer is less likely to be taken by a following close (same command echo, so the echo
        // check can't tell them apart). It can still slip through if it arrives later than this; then
        // the next close takes it, which is harmless (quiet closes ignore their result), and the
        // close's own late answer is drained before the next request.
        if (!TrySendQuiet(CmdCloseHandle, QuietTimeoutMs)) DrainStale();
    }
}
