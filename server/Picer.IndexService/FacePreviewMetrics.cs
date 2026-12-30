using System.Diagnostics;

namespace Picer.IndexService;

// Process totals only. Do not emit source paths, identities or account details.
internal sealed class FacePreviewMetrics : IDisposable
{
    private static long _active, _memory, _disk, _agent, _crop, _missing, _aborted, _elapsed, _bytes;
    private bool _completed;

    public static FacePreviewMetrics Begin()
    {
        Interlocked.Increment(ref _active);
        return new();
    }

    public void Complete(string source, int bytes, long started)
    {
        _completed = true;
        if (bytes == 0) Interlocked.Increment(ref _missing);
        else switch (source)
        {
            case "memory": Interlocked.Increment(ref _memory); break;
            case "disk": Interlocked.Increment(ref _disk); break;
            case "agent": Interlocked.Increment(ref _agent); break;
            default: Interlocked.Increment(ref _crop); break;
        }
        Interlocked.Add(ref _bytes, bytes);
        Interlocked.Add(ref _elapsed, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    public void Dispose()
    {
        Interlocked.Decrement(ref _active);
        if (!_completed) Interlocked.Increment(ref _aborted);
    }

    public static Timer StartMonitor()
    {
        return new Timer(_ =>
        {
            const long mib = 1024 * 1024;
            var gc = GC.GetGCMemoryInfo();
            Console.WriteLine($"PreviewHealth rssMiB={Environment.WorkingSet / mib} managedMiB={GC.GetTotalMemory(false) / mib} " +
                $"committedMiB={gc.TotalCommittedBytes / mib} availableBudgetMiB={gc.TotalAvailableMemoryBytes / mib} serverGC={System.Runtime.GCSettings.IsServerGC} " +
                $"active={_active} memoryHits={_memory} diskHits={_disk} agentCrops={_agent} serverCrops={_crop} " +
                $"missing={_missing} aborted={_aborted} totalMs={_elapsed} bytes={_bytes}");
        }, null, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1));
    }
}
