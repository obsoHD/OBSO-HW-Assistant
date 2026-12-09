using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Drivers.Asus;

/// <summary>
/// An open ASUS Aura USB LED controller in direct mode. One zone per ARGB header, then one zone for
/// the board LEDs followed by the 12 V headers (they share a channel).
/// <para>
/// On dispose nothing is sent: the controller has no "hand back to firmware" command, so the LEDs keep
/// the last frame until the next owner (or a power cycle) changes them. Sending black would only make
/// the PC look dead.
/// </para>
/// </summary>
public sealed class AuraUsbDevice : ILightingDevice
{
    sealed class Channel(byte id, int leds)
    {
        public readonly byte Id = id;
        public readonly Rgb[] Staged = new Rgb[leds];
        public readonly Rgb[] Sent = new Rgb[leds];
    }

    readonly IHidDevice _hid;
    readonly Channel[] _channels;
    readonly LightingZone[] _zones;
    readonly byte[] _report = new byte[AuraUsbProtocol.ReportLength];
    readonly int _ledsPerPacket;
    readonly ColorOrder _order;
    bool _sentOnce;
    bool _disposed;

    internal AuraUsbDevice(string name, string firmware, IHidDevice hid, AuraUsbConfig config, int argbLeds, int ledsPerPacket, ColorOrder order)
    {
        Name = name;
        Firmware = firmware;
        Config = config;
        _hid = hid;
        _order = order;
        _ledsPerPacket = Math.Clamp(ledsPerPacket, 1, AuraUsbProtocol.MaxLedsPerPacket);

        var channels = new List<Channel>();
        var zones = new List<LightingZone>();
        int argb = Math.Min(config.ArgbHeaders, AuraUsbProtocol.MaxArgbHeaders);
        for (int i = 0; i < argb; i++)
        {
            channels.Add(new Channel((byte)i, argbLeds));
            zones.Add(new LightingZone($"ARGB header {i + 1}", argbLeds));
        }
        int board = Math.Min(config.BoardChannelLeds, AuraUsbProtocol.MaxLedsPerChannel);
        if (board > 0)
        {
            channels.Add(new Channel(AuraUsbProtocol.BoardChannel, board));
            zones.Add(new LightingZone("Board and 12 V headers", board));
        }
        _channels = [.. channels];
        _zones = [.. zones];
    }

    public string Name { get; }
    public DeviceKind Kind => DeviceKind.Motherboard;
    public IReadOnlyList<LightingZone> Zones => _zones;
    /// <summary>Firmware name the controller reported, e.g. "AULA3-AR42-0222".</summary>
    public string Firmware { get; }
    /// <summary>Header and LED counts the controller reported.</summary>
    public AuraUsbConfig Config { get; }
    /// <summary>Byte order used for each LED.</summary>
    public ColorOrder ColorOrder => _order;

    /// <summary>Sends the setup command, then switches every channel to direct mode.</summary>
    internal void Initialize()
    {
        AuraUsbProtocol.BuildInit(_report);
        Send();
        foreach (var c in _channels)
        {
            AuraUsbProtocol.BuildDirectMode(_report, c.Id);
            Send();
        }
    }

    public void SetZone(int zone, ReadOnlySpan<Rgb> leds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)zone >= (uint)_channels.Length) throw new ArgumentOutOfRangeException(nameof(zone));
        var staged = _channels[zone].Staged;
        int n = Math.Min(leds.Length, staged.Length);
        leds[..n].CopyTo(staged);
        staged.AsSpan(n).Clear();
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var c in _channels)
        {
            if (_sentOnce && c.Staged.AsSpan().SequenceEqual(c.Sent)) continue;
            int total = c.Staged.Length;
            for (int start = 0; start < total; start += _ledsPerPacket)
            {
                int count = Math.Min(_ledsPerPacket, total - start);
                bool last = start + count >= total;
                AuraUsbProtocol.BuildDirectFrame(_report, c.Id, start, c.Staged.AsSpan(start, count), last, _order);
                Send();
            }
            c.Staged.CopyTo(c.Sent, 0);
        }
        _sentOnce = true;
    }

    void Send()
    {
        try
        {
            _hid.Write(_report);
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            throw new IOException($"{Name}: write failed.", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hid.Dispose();
    }
}
