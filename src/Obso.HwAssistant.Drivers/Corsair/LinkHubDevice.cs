using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using static Obso.HwAssistant.Drivers.Corsair.BragiProtocol;

namespace Obso.HwAssistant.Drivers.Corsair;

/// <summary>
/// An open iCUE LINK System Hub: one lighting zone per lit child device (fans, LS adapter) and
/// fan speed / temperature access for the fan-control feature.
/// <para>
/// Every request is answered by one input report; a missing or failed answer is an
/// <see cref="IOException"/>. All buffers are allocated once, so <see cref="SetZone"/> and
/// <see cref="Flush"/> don't allocate. Calls are serialised with a lock because lighting and fan
/// control may run on different threads.
/// </para>
/// </summary>
public sealed class LinkHubDevice : ILightingDevice, IFanController
{
    /// <summary>How long to wait for the hub's answer to a request.</summary>
    internal const int ReplyTimeoutMs = 500;
    /// <summary>Shorter wait when closing handles that may not be open; failures there are ignored.</summary>
    internal const int QuietTimeoutMs = 100;
    /// <summary>Child list can span two reads (research), so room for two payloads.</summary>
    const int MaxEndpointReads = 2;
    const int MaxChannels = 32;

    readonly IHidDevice _hid;
    readonly byte _deviceId;
    readonly int _lsAdapterFallbackLeds;
    readonly byte[] _out;
    readonly byte[] _in;
    readonly byte[] _payload;
    readonly int[] _readings = new int[MaxChannels];
    readonly object _gate = new();

    LightingZone[] _zones = [];
    int[] _zoneOffsets = [];
    byte[] _rgb = [];
    FanChannel[] _fans = [];
    int[] _fanReadingIndex = [];
    byte[] _dutyChannels = [];
    byte[] _dutyPercents = [];
    bool[] _hasDuty = [];
    byte[] _fanPayload = [];

    bool _identified;
    bool _software;
    bool _lightingOpen;
    bool _disposed;

    internal LinkHubDevice(IHidDevice hid, string name, DeviceKind kind, byte deviceId, int lsAdapterFallbackLeds)
    {
        _hid = hid;
        Name = name;
        Kind = kind;
        _deviceId = deviceId;
        _lsAdapterFallbackLeds = lsAdapterFallbackLeds;
        _out = new byte[hid.OutputReportLength];
        _in = new byte[Math.Max(hid.InputReportLength, MinReportLength)];
        _payload = new byte[_in.Length * MaxEndpointReads];
    }

    public string Name { get; }
    public DeviceKind Kind { get; }
    public IReadOnlyList<LightingZone> Zones => _zones;
    public IReadOnlyList<FanChannel> Fans => _fans;

    /// <summary>Children found on the hub, in hub order (empty ports skipped).</summary>
    public IReadOnlyList<BragiChild> Children { get; private set; } = [];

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
    /// Takes the hub over: closes handles another app may have left open, switches to software
    /// mode, reads the child list and opens the lighting endpoint.
    /// </summary>
    internal void Initialize()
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

            SetMode(ModeSoftware);
            // TODO verify on hardware: whether the hub needs a moment after entering software mode before
            // the child list is complete. We deliberately don't copy SignalRGB's fixed long wait.

            var children = ReadChildren();
            var sections = new List<int>();
            if (children.Any(c => c.Type == TypeLsAdapter)) ReadAdapterSections(sections);
            BuildLayout(children, sections);

            Command(b => OpenEndpoint(b, _deviceId, HandleLighting, EndpointLighting), CmdOpenEndpoint);
            _lightingOpen = true;
        }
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
        _dutyChannels = fans.Select(f => (byte)f.Channel).ToArray();
        _dutyPercents = new byte[fans.Count];
        _hasDuty = new bool[fans.Count];
        _fanPayload = new byte[1 + fans.Count * 4];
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
    /// <see cref="RestoreAuto"/>).
    /// </summary>
    public void Flush()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_software || !_lightingOpen || _rgb.Length == 0) return;
            // Waiting for each answer paces the packets; SignalRGB leaves ~1 ms between them.
            // TODO verify on hardware: whether an extra delay is still needed between packets.
            int sent = WriteFirst(_out, LightingDeviceId(_deviceId, true), HandleLighting, DataTypeLighting, _rgb);
            Exchange(CmdWriteEndpoint, ReplyTimeoutMs);
            while (sent < _rgb.Length)
            {
                sent += WriteContinuation(_out, LightingDeviceId(_deviceId, false), HandleLighting, _rgb.AsSpan(sent));
                Exchange(CmdStreamEndpoint, ReplyTimeoutMs);
            }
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

    public void SetDuty(int fan, int percent)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(fan);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(fan, _fans.Length);
            _dutyPercents[fan] = (byte)Math.Clamp(percent, IFanController.MinimumDutyPercent, 100);
            _hasDuty[fan] = true;
            if (!_software)
            {
                SetMode(ModeSoftware);
                // TODO verify on hardware: whether hardware mode drops the lighting handle.
                if (_lightingOpen) Command(b => OpenEndpoint(b, _deviceId, HandleLighting, EndpointLighting), CmdOpenEndpoint);
            }
            SendDuties();
        }
    }

    void SendDuties()
    {
        int n = 0;
        Span<byte> channels = stackalloc byte[_fans.Length];
        Span<byte> percents = stackalloc byte[_fans.Length];
        for (int i = 0; i < _fans.Length; i++)
        {
            if (!_hasDuty[i]) continue;
            channels[n] = _dutyChannels[i];
            percents[n] = _dutyPercents[i];
            n++;
        }
        int len = FanSpeedPayload(_fanPayload, channels[..n], percents[..n]);
        Command(b => OpenEndpoint(b, _deviceId, HandleAuxiliary, EndpointFanSpeeds), CmdOpenEndpoint);
        try
        {
            WriteFirst(_out, _deviceId, HandleAuxiliary, DataTypeFanSpeeds, _fanPayload.AsSpan(0, len));
            Exchange(CmdWriteEndpoint, ReplyTimeoutMs);
        }
        finally { CloseQuiet(HandleAuxiliary); }
    }

    /// <summary>
    /// Forgets our duties and puts the hub in hardware mode, where its stored fan curves (and stored
    /// lighting) run. Lighting frames are skipped until the next <see cref="SetDuty"/>.
    /// TODO verify on hardware: whether software mode without speed writes already follows the
    /// stored curves, which would let us keep lighting while fans run on auto.
    /// </summary>
    public void RestoreAuto()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Array.Clear(_hasDuty);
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
            try
            {
                if (_identified)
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

    /// <summary>Opens <paramref name="endpoint"/> on the auxiliary handle and reads it once. Caller closes the handle.</summary>
    int OpenAndRead(byte endpoint, Span<byte> dest)
    {
        Command(b => OpenEndpoint(b, _deviceId, HandleAuxiliary, endpoint), CmdOpenEndpoint);
        ReadEndpoint(_out, _deviceId, HandleAuxiliary);
        int n = Exchange(CmdReadEndpoint, ReplyTimeoutMs);
        return CopyPayload(ReplyPayloadOffset, n, dest);
    }

    /// <summary>Second read of a long endpoint. TODO verify on hardware: payload offset of follow-up reads.</summary>
    int ReadMore(Span<byte> dest)
    {
        ReadEndpoint(_out, _deviceId, HandleAuxiliary);
        int n = Exchange(CmdReadEndpoint, ReplyTimeoutMs);
        return CopyPayload(ReplyContinuationPayloadOffset, n, dest);
    }

    int CopyPayload(int offset, int replyLength, Span<byte> dest)
    {
        int len = Math.Clamp(replyLength - offset, 0, dest.Length);
        _in.AsSpan(offset, len).CopyTo(dest);
        return len;
    }

    /// <summary>Sends <see cref="_out"/> and reads the answer. Throws <see cref="IOException"/> on any failure.</summary>
    int Exchange(byte command, int timeoutMs)
    {
        int n;
        try
        {
            _hid.Write(_out);
            n = _hid.Read(_in, timeoutMs);
        }
        catch (IOException) { throw; }
        catch (Exception ex) when (ex is TimeoutException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            throw new IOException($"Corsair hub transport failed on command 0x{command:X2}.", ex);
        }
        if (n <= 0) throw new IOException($"Corsair hub did not answer command 0x{command:X2}.");
        if (!IsOk(_in.AsSpan(0, n), command))
            throw new IOException($"Corsair hub refused command 0x{command:X2} (status 0x{_in[ReplyStatusOffset]:X2}).");
        return n;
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
        TrySendQuiet(CmdCloseHandle, QuietTimeoutMs);
    }
}
