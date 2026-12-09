using System.Runtime.InteropServices;

namespace Obso.HwAssistant.Drivers.Nvidia;

/// <summary>
/// Mirror of NVAPI's <c>NV_I2C_INFO_V3</c>. Field order and types follow the public header
/// <c>nvapi.h</c> (github.com/NVIDIA/nvapi, MIT), section "I2C API":
/// <code>
/// NvU32 version;          // MAKE_NVAPI_VERSION(NV_I2C_INFO_V3, 3) = sizeof | (3 &lt;&lt; 16)
/// NvU32 displayMask;
/// NvU8  bIsDDCPort;
/// NvU8  i2cDevAddress;    // 7-bit address shifted left by one
/// NvU8* pbI2cRegAddress;  // may be NULL: no register bytes are sent
/// NvU32 regAddrSize;      // must be 0 when pbI2cRegAddress is NULL
/// NvU8* pbData;
/// NvU32 cbSize;
/// NvU32 i2cSpeed;         // deprecated: must be NVAPI_I2C_SPEED_DEPRECATED (0xFFFF)
/// NV_I2C_SPEED i2cSpeedKhz; // enum (int); NVAPI_I2C_SPEED_DEFAULT = 0
/// NvU8  portId;
/// NvU32 bIsPortIdSet;
/// </code>
/// Sequential layout with natural alignment reproduces the C layout: 64 bytes on x64.
/// Blittable, so it is passed by reference to native code without copying or allocating.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvI2cInfoV3
{
    public uint Version;
    public uint DisplayMask;
    public byte IsDdcPort;
    public byte I2cDevAddress;
    public IntPtr RegAddress;
    public uint RegAddressSize;
    public IntPtr Data;
    public uint DataSize;
    public uint I2cSpeed;
    public int I2cSpeedKhz;
    public byte PortId;
    public uint IsPortIdSet;

    public const int StructVersion = 3;
    public const uint SpeedDeprecated = 0xFFFF;
    public const int SpeedDefault = 0;

    /// <summary>MAKE_NVAPI_VERSION(NV_I2C_INFO_V3, 3).</summary>
    public static uint MakeVersion() => (uint)(Marshal.SizeOf<NvI2cInfoV3>() | (StructVersion << 16));
}

/// <summary>
/// Raw NVAPI entry points. nvapi64.dll exports only <c>nvapi_QueryInterface</c>; every function is
/// looked up by its interface id. Ids of public functions are listed in NVIDIA's public
/// <c>nvapi_interface.h</c>; the two "Ex" I²C functions are not in the public headers (they are the
/// variants the driver accepts for the GPU's own I²C ports on current cards) and take the same
/// <c>NV_I2C_INFO_V3</c> plus one extra out parameter.
/// </summary>
internal static class NvApiNative
{
    public const string Library = "nvapi64.dll";
    public const int Ok = 0;
    public const int MaxPhysicalGpus = 64; // NVAPI_MAX_PHYSICAL_GPUS

    /// <summary>
    /// Every NVAPI call in the process goes through this lock (the diagnostics query, the I²C host's
    /// lookup and every bus transfer). NVAPI's thread safety isn't documented, so calls never overlap.
    /// </summary>
    public static readonly Lock Gate = new();

    public const uint IdInitialize = 0x0150E828;
    public const uint IdEnumPhysicalGpus = 0xE5AC921F;
    public const uint IdGetPciIdentifiers = 0x2DDFB66E;
    public const uint IdI2cWriteEx = 0x283AC65A;
    public const uint IdI2cReadEx = 0x4D7B0709;

    [DllImport(Library, EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int InitializeFn();

    /// <summary>NvAPI_EnumPhysicalGPUs(NvPhysicalGpuHandle handles[64], NvU32* count).</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int EnumPhysicalGpusFn([Out] IntPtr[] handles, out uint count);

    /// <summary>NvAPI_GPU_GetPCIIdentifiers(gpu, NvU32* deviceId, NvU32* subSystemId, NvU32* revisionId, NvU32* extDeviceId).</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int GetPciIdentifiersFn(IntPtr gpu, out uint deviceId, out uint subSystemId, out uint revisionId, out uint extDeviceId);

    /// <summary>NvAPI_I2CWriteEx / NvAPI_I2CReadEx(gpu, NV_I2C_INFO_V3*, NvU32* extra).</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int I2cExFn(IntPtr gpu, ref NvI2cInfoV3 info, IntPtr extra);
}
