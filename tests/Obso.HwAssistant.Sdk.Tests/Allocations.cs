namespace Obso.HwAssistant.Sdk.Tests;

/// <summary>
/// Measures what a piece of code allocates on the current thread. A garbage collection started by
/// another test while the code runs can make <see cref="GC.GetAllocatedBytesForCurrentThread"/> jump
/// by part of an allocation context (a few KB) although nothing was allocated, so the code is run up
/// to three times and the smallest count wins: real allocations show up every time.
/// </summary>
static class Allocations
{
    public static long Measure(Action body)
    {
        long best = long.MaxValue;
        for (int attempt = 0; attempt < 3 && best > 0; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            body();
            best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return best;
    }
}
