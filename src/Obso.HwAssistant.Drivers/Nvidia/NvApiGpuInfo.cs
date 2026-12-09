using System.Runtime.InteropServices;

namespace Obso.HwAssistant.Drivers.Nvidia;

/// <summary>
/// What NvAPI_GPU_GetPCIIdentifiers reports for one physical GPU. Each id packs a pair as
/// <c>(device &lt;&lt; 16) | vendor</c>.
/// </summary>
public sealed record NvGpuPciIds(uint DeviceId, uint SubSystemId, uint RevisionId, uint ExtDeviceId);

/// <summary>The physical GPUs NVAPI lists, or why it couldn't list them.</summary>
public sealed record NvApiGpuList(IReadOnlyList<NvGpuPciIds?> Gpus, string? Problem);

/// <summary>Lists NVIDIA GPUs and their PCI ids. Tests use a fake.</summary>
public interface INvGpuInfoSource
{
    NvApiGpuList Read();
}

/// <summary>
/// Read-only NVAPI query for diagnostics: it looks up only NvAPI_Initialize, NvAPI_EnumPhysicalGPUs
/// and NvAPI_GPU_GetPCIIdentifiers. The I²C functions are never looked up here, so nothing can be
/// sent to any device on the GPU's bus.
/// </summary>
public sealed class NvApiGpuInfo : INvGpuInfoSource
{
    public NvApiGpuList Read()
    {
        if (!Environment.Is64BitProcess || !OperatingSystem.IsWindows()) return new([], "NVAPI needs a 64-bit Windows process");
        lock (NvApiNative.Gate)
            return ReadLocked();
    }

    static NvApiGpuList ReadLocked()
    {
        try
        {
            IntPtr init = NvApiNative.QueryInterface(NvApiNative.IdInitialize);
            IntPtr enumGpus = NvApiNative.QueryInterface(NvApiNative.IdEnumPhysicalGpus);
            IntPtr pci = NvApiNative.QueryInterface(NvApiNative.IdGetPciIdentifiers);
            if (init == 0 || enumGpus == 0 || pci == 0) return new([], "NVAPI functions not found");
            int status = Marshal.GetDelegateForFunctionPointer<NvApiNative.InitializeFn>(init)();
            if (status != NvApiNative.Ok) return new([], $"NvAPI_Initialize returned {status}");
            var handles = new IntPtr[NvApiNative.MaxPhysicalGpus];
            status = Marshal.GetDelegateForFunctionPointer<NvApiNative.EnumPhysicalGpusFn>(enumGpus)(handles, out uint count);
            if (status != NvApiNative.Ok) return new([], $"NvAPI_EnumPhysicalGPUs returned {status}");
            var getIds = Marshal.GetDelegateForFunctionPointer<NvApiNative.GetPciIdentifiersFn>(pci);
            var gpus = new NvGpuPciIds?[Math.Min(count, (uint)handles.Length)];
            for (int i = 0; i < gpus.Length; i++)
                gpus[i] = getIds(handles[i], out uint dev, out uint sub, out uint rev, out uint ext) == NvApiNative.Ok ? new NvGpuPciIds(dev, sub, rev, ext) : null;
            return new(gpus, null);
        }
        catch (DllNotFoundException) { return new([], "no NVIDIA driver (nvapi64.dll not found)"); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or BadImageFormatException or ExternalException or MarshalDirectiveException)
        {
            return new([], $"NVAPI failed ({ex.GetType().Name})");
        }
    }
}
