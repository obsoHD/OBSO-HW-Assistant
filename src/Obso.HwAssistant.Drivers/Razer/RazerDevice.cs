using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Razer;

/// <summary>Shape and quirks of one Razer model, read from its device database entry.</summary>
internal sealed record RazerLayout(
    string Name,
    DeviceKind Kind,
    string ZoneName,
    int Rows,
    int RowLength,
    bool RollingTransactionId,
    bool SetDeviceMode);

/// <summary>
/// An open Razer keyboard or mouse in custom-frame mode. The whole LED matrix is one zone, row-major
/// (LED index = row * rowLength + column); a mouse is a matrix of one row.
/// </summary>
/// <remarks>
/// All buffers are allocated in the constructor: <see cref="SetZone"/> copies into a staging buffer
/// and <see cref="Flush"/> sends one frame packet per changed row, so a frame allocates nothing.
/// </remarks>
internal sealed class RazerDevice : ILightingDevice, IMatrixRowProbe
{
    /// <summary>Reply polls for a command before giving up (a busy device asks to be asked again).</summary>
    const int ReplyAttempts = 4;
    /// <summary>Delay between writing a command and reading its reply.</summary>
    const int ReplyDelayMs = 10;
    /// <summary>Every this many flushes all rows are sent, in case the device dropped or reset a frame.</summary>
    const int FullRefreshEvery = 30;
    /// <summary>Flushes in a row with a failure status before the device is reported as failing.</summary>
    const int MaxBadStatus = 10;

    readonly IHidDevice _hid;
    readonly RazerLayout _layout;
    readonly Action<int> _sleep;
    readonly byte[] _tx = new byte[RazerProtocol.ReportLength];
    readonly byte[] _rx = new byte[RazerProtocol.ReportLength];
    readonly byte[] _staged;
    readonly byte[] _sent;
    readonly LightingZone[] _zones;
    byte _transactionId;
    byte _rolling = RazerProtocol.RollingFirst;
    bool _sendAll = true;
    int _flushes;
    int _badStatus;
    bool _disposed;

    RazerDevice(IHidDevice hid, RazerLayout layout, Action<int> sleep)
    {
        _hid = hid;
        _layout = layout;
        _sleep = sleep;
        _staged = new byte[layout.Rows * layout.RowLength * 3];
        _sent = new byte[_staged.Length];
        _zones = [new LightingZone(layout.ZoneName, layout.Rows * layout.RowLength)];
    }

    public string Name => _layout.Name;
    public DeviceKind Kind => _layout.Kind;
    public IReadOnlyList<LightingZone> Zones => _zones;

    /// <summary>Transaction id found during identification.</summary>
    internal byte TransactionId => _transactionId;

    /// <summary>
    /// Identifies the device and switches it to custom-frame mode. Returns null (without having sent
    /// any lighting command) if it does not answer the serial number query. Takes ownership of
    /// <paramref name="hid"/> either way.
    /// </summary>
    internal static RazerDevice? Open(IHidDevice hid, RazerLayout layout, Action<int> sleep)
    {
        var d = new RazerDevice(hid, layout, sleep);
        bool identified = false;
        try
        {
            if (hid.FeatureReportLength < RazerProtocol.ReportLength || !d.Identify()) return null;
            identified = true;

            if (layout.SetDeviceMode)
            {
                RazerProtocol.DeviceMode(d._tx, d._transactionId, RazerProtocol.DeviceModeSoftware);
                if (!d.Exchange(strict: false)) return null;
            }
            RazerProtocol.Effect(d._tx, d.LightingTransactionId(), RazerProtocol.EffectCustomFrame);
            if (!d.Exchange(strict: false)) return null;

            var ok = d;
            d = null;
            return ok;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (d is not null)
            {
                // Not taken: put back whatever we may have changed, then let go of the handle.
                if (identified) d.Dispose();
                else try { hid.Dispose(); } catch (Exception) { /* closing a handle we failed to use */ }
            }
        }
    }

    public void SetZone(int zone, ReadOnlySpan<Rgb> leds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(zone, 0);
        int n = Math.Min(leds.Length, _zones[0].LedCount);
        var dst = _staged.AsSpan();
        for (int i = 0; i < n; i++)
        {
            var c = leds[i];
            dst[i * 3] = c.R;
            dst[i * 3 + 1] = c.G;
            dst[i * 3 + 2] = c.B;
        }
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int rowBytes = _layout.RowLength * 3;
        bool sent = false;
        try
        {
            for (int r = 0; r < _layout.Rows; r++)
            {
                var row = _staged.AsSpan(r * rowBytes, rowBytes);
                var last = _sent.AsSpan(r * rowBytes, rowBytes);
                if (!_sendAll && row.SequenceEqual(last)) continue;
                RazerProtocol.FrameRow(_tx, LightingTransactionId(), (byte)r, row);
                _hid.SetFeature(_tx);
                row.CopyTo(last);
                sent = true;
            }
            _sendAll = ++_flushes % FullRefreshEvery == 0;
            if (sent) CheckStatus();
        }
        catch (IOException)
        {
            _sendAll = true;
            throw;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            _sendAll = true;
            throw new IOException($"{_layout.Name}: HID write failed.", ex);
        }
    }

    public int Rows => _layout.Rows;
    public int Columns => _layout.RowLength;

    /// <summary>
    /// Sends one custom-frame row (the same class 0x0F id 0x03 packet <see cref="Flush"/> sends, which
    /// the device does not save) and reads the device's reply to it. <paramref name="row"/> may be one
    /// past the rows this device is driven with, so key calibration can find out whether the keyboard
    /// has another LED row; nothing further is allowed. Only from the thread that flushes.
    /// </summary>
    public RowProbeResult SendRow(int row, ReadOnlySpan<Rgb> leds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(row, _layout.Rows);
        Span<byte> rgb = stackalloc byte[_layout.RowLength * 3];
        int n = Math.Min(leds.Length, _layout.RowLength);
        for (int i = 0; i < n; i++)
        {
            rgb[i * 3] = leds[i].R;
            rgb[i * 3 + 1] = leds[i].G;
            rgb[i * 3 + 2] = leds[i].B;
        }
        if (row < _layout.Rows) _sendAll = true; // a normal row changed behind Flush's back: resend everything next time
        try
        {
            RazerProtocol.FrameRow(_tx, LightingTransactionId(), (byte)row, rgb);
            _hid.SetFeature(_tx);
            for (int attempt = 0; attempt < ReplyAttempts; attempt++)
            {
                _sleep(ReplyDelayMs);
                Array.Clear(_rx);
                _hid.GetFeature(_rx);
                byte s = _rx[RazerProtocol.StatusOffset];
                bool same = _rx[RazerProtocol.ClassOffset] == _tx[RazerProtocol.ClassOffset] && _rx[RazerProtocol.CommandOffset] == _tx[RazerProtocol.CommandOffset];
                if (s == RazerProtocol.StatusOk) return same ? RowProbeResult.Accepted : RowProbeResult.NoAnswer;
                if (s is RazerProtocol.StatusFailed or RazerProtocol.StatusTimeout or RazerProtocol.StatusNotSupported) return RowProbeResult.Rejected;
                if (s is not (RazerProtocol.StatusBusy or RazerProtocol.StatusNew)) return RowProbeResult.NoAnswer;
            }
            return RowProbeResult.NoAnswer;
        }
        catch (Exception ex) when (ex is not (ObjectDisposedException or IOException))
        {
            throw new IOException($"{_layout.Name}: HID write failed.", ex);
        }
    }

    /// <summary>
    /// Frames are not acknowledged one by one (that would cost ~10 ms per row). Instead the latest
    /// reply is read once per flush, and a device that keeps reporting failure is reported as failing.
    /// </summary>
    void CheckStatus()
    {
        Array.Clear(_rx);
        _hid.GetFeature(_rx);
        byte s = _rx[RazerProtocol.StatusOffset];
        if (s is RazerProtocol.StatusFailed or RazerProtocol.StatusTimeout or RazerProtocol.StatusNotSupported)
        {
            if (++_badStatus >= MaxBadStatus)
            {
                _badStatus = 0;
                throw new IOException($"{_layout.Name}: device keeps rejecting frames (status 0x{s:X2}).");
            }
        }
        else _badStatus = 0;
    }

    /// <summary>Finds the transaction id by asking for the serial number with each candidate.</summary>
    bool Identify()
    {
        foreach (var id in RazerProtocol.TransactionCandidates)
        {
            RazerProtocol.SerialQuery(_tx, id);
            if (Exchange(strict: true))
            {
                _transactionId = id;
                return true;
            }
        }
        return false;
    }

    /// <summary>Lighting packets use the discovered id, or the rolling counter on models that need it.</summary>
    byte LightingTransactionId()
    {
        if (!_layout.RollingTransactionId) return _transactionId;
        byte id = _rolling;
        _rolling = _rolling >= RazerProtocol.RollingLast ? RazerProtocol.RollingFirst : (byte)(_rolling + 1);
        return id;
    }

    /// <summary>
    /// Sends the command in <c>_tx</c> and waits for an "ok" reply to it. <paramref name="strict"/>
    /// also requires the reply's transaction id to match (used to find the id).
    /// </summary>
    bool Exchange(bool strict)
    {
        _hid.SetFeature(_tx);
        for (int attempt = 0; attempt < ReplyAttempts; attempt++)
        {
            _sleep(ReplyDelayMs);
            Array.Clear(_rx);
            _hid.GetFeature(_rx);
            byte s = _rx[RazerProtocol.StatusOffset];
            if (s == RazerProtocol.StatusOk)
            {
                if (strict) return RazerProtocol.IsReplyTo(_rx, _tx);
                return _rx[RazerProtocol.ClassOffset] == _tx[RazerProtocol.ClassOffset]
                    && _rx[RazerProtocol.CommandOffset] == _tx[RazerProtocol.CommandOffset];
            }
            if (s is not (RazerProtocol.StatusBusy or RazerProtocol.StatusNew)) return false;
        }
        return false;
    }

    /// <summary>
    /// Hands the lighting back to the device: the spectrum-cycle hardware effect (not saved to flash),
    /// then hardware device mode on models that were switched to software mode. Never throws.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            RazerProtocol.Effect(_tx, LightingTransactionId(), RazerProtocol.EffectSpectrum);
            Exchange(strict: false);
        }
        catch (Exception) { /* best effort: the device may already be gone */ }
        if (_layout.SetDeviceMode)
        {
            try
            {
                RazerProtocol.DeviceMode(_tx, _transactionId, RazerProtocol.DeviceModeHardware);
                Exchange(strict: false);
            }
            catch (Exception) { /* best effort */ }
        }
        try { _hid.Dispose(); } catch (Exception) { /* best effort */ }
    }
}
