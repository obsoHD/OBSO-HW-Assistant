using System.Runtime.InteropServices;

namespace ObsoHwAssistant.Services;

public enum CpuModeKind { Silent = 0, Quiet = 1, Power = 2 }

/// <summary>
/// Switches modes by setting "Maximum processor state" (AC) on the active power plan, through the
/// power API directly rather than spawning powercfg.exe:
///   Silent = 80%  (boost off, clocks capped)
///   Quiet  = 99%  (boost off, base clock)
///   Power  = 100% (full boost)
/// </summary>
public static class PowerModes
{
    static Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    static Guid ProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

    public static readonly IReadOnlyList<(CpuModeKind Kind, string Name, uint Percent, string Description)> All =
    [
        (CpuModeKind.Silent, "Silent", 80, "Boost off, clocks capped — coolest and quietest"),
        (CpuModeKind.Quiet, "Quiet", 99, "Boost off, base clock — quiet for everyday use"),
        (CpuModeKind.Power, "Power", 100, "Full boost — for games and heavy work"),
    ];

    public static string NameOf(CpuModeKind k) => All[(int)k].Name;

    public static CpuModeKind Get()
    {
        var scheme = ActiveScheme();
        PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMax, out var v);
        return v >= 100 ? CpuModeKind.Power : v >= 99 ? CpuModeKind.Quiet : CpuModeKind.Silent;
    }

    public static void Set(CpuModeKind kind)
    {
        var scheme = ActiveScheme();
        PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMax, All[(int)kind].Percent);
        PowerSetActiveScheme(IntPtr.Zero, ref scheme); // re-apply so the change takes effect now
    }

    static Guid ActiveScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var ptr) != 0) throw new InvalidOperationException("Can't read the active power plan");
        try { return Marshal.PtrToStructure<Guid>(ptr); }
        finally { LocalFree(ptr); }
    }

    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")] static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);
}
