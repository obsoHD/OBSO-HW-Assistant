using System.Runtime.InteropServices;
using Obso.HwAssistant.Drivers.Transport;

namespace Obso.HwAssistant.Drivers.Nvidia;

/// <summary>
/// I²C on NVIDIA graphics cards through the display driver's NVAPI (nvapi64.dll, installed with the
/// driver). No kernel driver of our own. Never scans: it only opens the bus of the one GPU whose PCI
/// ids match, and drivers decide which addresses they talk to (only those named by their device entry).
/// Anything unexpected (no NVIDIA driver, 32-bit process, a call failing) makes it return null.
/// </summary>
public sealed class NvApiI2cHost : II2cHost
{
    const ushort NvidiaVendorId = 0x10DE;

    readonly Lock _gate = new();
    bool _loaded;
    Api? _api;

    sealed record Api(
        NvApiNative.EnumPhysicalGpusFn Enum,
        NvApiNative.GetPciIdentifiersFn Pci,
        NvApiNative.I2cExFn Write,
        NvApiNative.I2cExFn Read);

    public II2cBus? OpenForPci(ushort vendorId, ushort deviceId, ushort subsystemVendorId, ushort subsystemDeviceId)
    {
        if (vendorId != NvidiaVendorId) return null;
        lock (NvApiNative.Gate)
            return Find(vendorId, deviceId, subsystemVendorId, subsystemDeviceId);
    }

    /// <summary>Caller holds <see cref="NvApiNative.Gate"/>.</summary>
    NvApiI2cBus? Find(ushort vendorId, ushort deviceId, ushort subsystemVendorId, ushort subsystemDeviceId)
    {
        var api = Load();
        if (api is null) return null;
        try
        {
            var handles = new IntPtr[NvApiNative.MaxPhysicalGpus];
            if (api.Enum(handles, out uint count) != NvApiNative.Ok) return null;
            var ids = new NvGpuPciIds?[Math.Min(count, (uint)handles.Length)];
            for (int i = 0; i < ids.Length; i++)
                ids[i] = api.Pci(handles[i], out uint dev, out uint sub, out uint rev, out uint ext) == NvApiNative.Ok ? new NvGpuPciIds(dev, sub, rev, ext) : null;
            int pick = Select(ids, vendorId, deviceId, subsystemVendorId, subsystemDeviceId);
            if (pick >= 0)
                return new NvApiI2cBus(handles[pick], api.Write, api.Read, $"NVAPI GPU {vendorId:X4}:{deviceId:X4} {subsystemVendorId:X4}:{subsystemDeviceId:X4}");
        }
        catch (Exception ex) when (ex is ExternalException or MarshalDirectiveException)
        {
            return null;
        }
        return null;
    }

    /// <summary>
    /// The index of the one GPU whose NVAPI ids match the scan's PCI ids, or -1. NVAPI packs each pair
    /// as <c>(device &lt;&lt; 16) | vendor</c>, so 10DE:2C02 with subsystem 10B0:F323 is device id
    /// 0x2C0210DE and subsystem id 0xF32310B0. A null entry is a GPU whose ids couldn't be read.
    /// </summary>
    internal static int Select(IReadOnlyList<NvGpuPciIds?> gpus, ushort vendorId, ushort deviceId, ushort subsystemVendorId, ushort subsystemDeviceId)
    {
        uint wantDevice = ((uint)deviceId << 16) | vendorId;
        uint wantSubsystem = ((uint)subsystemDeviceId << 16) | subsystemVendorId;
        var matches = new List<int>();
        for (int i = 0; i < gpus.Count; i++)
            if (gpus[i] is { } g && g.DeviceId == wantDevice && g.SubSystemId == wantSubsystem) matches.Add(i);
        return PickSingle(matches);
    }

    /// <summary>
    /// The one GPU that matched, or -1 if none or more than one did. With two identical cards (same
    /// device and subsystem ids) we can't tell which of them the scan found, and the lighting
    /// addresses differ between card revisions, so we refuse rather than guess.
    /// TODO: tell identical cards apart by PCI location (NvAPI_GPU_GetBusId against the device's
    /// location info from the scan) and open the right one.
    /// </summary>
    internal static int PickSingle(IReadOnlyList<int> matches) => matches.Count == 1 ? matches[0] : -1;

    Api? Load()
    {
        lock (_gate)
        {
            if (_loaded) return _api;
            _loaded = true;
            if (!Environment.Is64BitProcess || !OperatingSystem.IsWindows()) return null;
            try
            {
                IntPtr init = NvApiNative.QueryInterface(NvApiNative.IdInitialize);
                IntPtr enumGpus = NvApiNative.QueryInterface(NvApiNative.IdEnumPhysicalGpus);
                IntPtr pci = NvApiNative.QueryInterface(NvApiNative.IdGetPciIdentifiers);
                IntPtr write = NvApiNative.QueryInterface(NvApiNative.IdI2cWriteEx);
                IntPtr read = NvApiNative.QueryInterface(NvApiNative.IdI2cReadEx);
                if (init == 0 || enumGpus == 0 || pci == 0 || write == 0 || read == 0) return null;
                if (Marshal.GetDelegateForFunctionPointer<NvApiNative.InitializeFn>(init)() != NvApiNative.Ok) return null;
                _api = new Api(
                    Marshal.GetDelegateForFunctionPointer<NvApiNative.EnumPhysicalGpusFn>(enumGpus),
                    Marshal.GetDelegateForFunctionPointer<NvApiNative.GetPciIdentifiersFn>(pci),
                    Marshal.GetDelegateForFunctionPointer<NvApiNative.I2cExFn>(write),
                    Marshal.GetDelegateForFunctionPointer<NvApiNative.I2cExFn>(read));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or SEHException)
            {
                _api = null;
            }
            return _api;
        }
    }
}

/// <summary>
/// One GPU's I²C bus. Register, data and scratch buffers are pinned once when the bus opens, so
/// transfers allocate nothing. Every transfer is bounded by <see cref="MaxTransfer"/>.
/// </summary>
internal sealed class NvApiI2cBus : II2cBus
{
    /// <summary>Largest transfer any of our protocols needs; anything longer is refused.</summary>
    public const int MaxTransfer = 32;

    /// <summary>Port of the GPU's own I²C bus (not a display's DDC) on current NVIDIA cards.</summary>
    const byte GpuPortId = 1;

    readonly IntPtr _gpu;
    readonly NvApiNative.I2cExFn _write;
    readonly NvApiNative.I2cExFn _read;
    readonly Lock _gate = new();
    readonly byte[] _reg = new byte[4];
    readonly byte[] _data = new byte[MaxTransfer];
    readonly uint[] _extra = new uint[4];
    GCHandle _regPin, _dataPin, _extraPin;
    bool _disposed;

    public NvApiI2cBus(IntPtr gpu, NvApiNative.I2cExFn write, NvApiNative.I2cExFn read, string name)
    {
        _gpu = gpu;
        _write = write;
        _read = read;
        Name = name;
        _regPin = GCHandle.Alloc(_reg, GCHandleType.Pinned);
        _dataPin = GCHandle.Alloc(_data, GCHandleType.Pinned);
        _extraPin = GCHandle.Alloc(_extra, GCHandleType.Pinned);
    }

    public string Name { get; }

    /// <summary>Builds the request exactly as NVAPI documents it (see <see cref="NvI2cInfoV3"/>).</summary>
    internal static NvI2cInfoV3 Request(byte address, IntPtr reg, int regSize, IntPtr data, int dataSize, byte portId) => new()
    {
        Version = NvI2cInfoV3.MakeVersion(),
        DisplayMask = 0,
        IsDdcPort = 0,
        I2cDevAddress = (byte)(address << 1),
        RegAddress = regSize == 0 ? IntPtr.Zero : reg,
        RegAddressSize = (uint)regSize,
        Data = data,
        DataSize = (uint)dataSize,
        I2cSpeed = NvI2cInfoV3.SpeedDeprecated,
        I2cSpeedKhz = NvI2cInfoV3.SpeedDefault,
        PortId = portId,
        IsPortIdSet = 1,
    };

    static bool ValidAddress(byte address) => address is >= 0x08 and <= 0x77;

    bool Transfer(bool write, byte address, int regSize, int dataSize)
    {
        var info = Request(address, _regPin.AddrOfPinnedObject(), regSize, _dataPin.AddrOfPinnedObject(), dataSize, GpuPortId);
        _extra.AsSpan().Clear();
        try
        {
            int status;
            lock (NvApiNative.Gate)
                status = write ? _write(_gpu, ref info, _extraPin.AddrOfPinnedObject()) : _read(_gpu, ref info, _extraPin.AddrOfPinnedObject());
            return status == NvApiNative.Ok;
        }
        catch (SEHException)
        {
            return false;
        }
    }

    public bool WriteBlock(byte address, ReadOnlySpan<byte> data)
    {
        if (!ValidAddress(address) || data.Length is 0 or > MaxTransfer) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            data.CopyTo(_data);
            return Transfer(true, address, 0, data.Length);
        }
    }

    public int ReadBlock(byte address, Span<byte> data)
    {
        if (!ValidAddress(address) || data.Length is 0 or > MaxTransfer) return -1;
        lock (_gate)
        {
            if (_disposed) return -1;
            _data.AsSpan(0, data.Length).Clear();
            if (!Transfer(false, address, 0, data.Length)) return -1;
            _data.AsSpan(0, data.Length).CopyTo(data);
            return data.Length;
        }
    }

    public bool WriteByte(byte address, byte reg, byte value)
    {
        if (!ValidAddress(address)) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            _reg[0] = reg;
            _data[0] = value;
            return Transfer(true, address, 1, 1);
        }
    }

    public int ReadByte(byte address, byte reg)
    {
        if (!ValidAddress(address)) return -1;
        lock (_gate)
        {
            if (_disposed) return -1;
            _reg[0] = reg;
            _data[0] = 0;
            return Transfer(false, address, 1, 1) ? _data[0] : -1;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _regPin.Free();
            _dataPin.Free();
            _extraPin.Free();
        }
    }
}
