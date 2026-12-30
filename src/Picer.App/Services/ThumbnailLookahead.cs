using System.Diagnostics;

namespace Picer.App.Services;

internal sealed class ThumbnailLookahead
{
    private int _first = -1;
    private long _moved;
    internal bool Reverse { get; private set; }
    internal bool Fast { get; private set; }
    private static long _sampleTime;
    private static TimeSpan _cpuTime;
    private static bool _cpuBusy;

    // Sample process load only at idle boundaries, never on a bitmap hit.
    internal static bool CpuBusy
    {
        get
        {
            long now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_sampleTime, now);
            if (elapsed.TotalSeconds < 1) return _cpuBusy;
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            _cpuBusy = _sampleTime != 0 && (cpu - _cpuTime).TotalSeconds > elapsed.TotalSeconds * Environment.ProcessorCount * .6;
            _sampleTime = now;
            _cpuTime = cpu;
            return _cpuBusy;
        }
    }

    internal void Observe(int first, int span)
    {
        if (first == _first) return;
        var now = Stopwatch.GetTimestamp();
        Reverse = first >= 0 && _first >= 0 && first < _first;
        Fast = first >= 0 && _first >= 0 && Math.Abs(first - _first) >= Math.Max(1, span / 2)
            && Stopwatch.GetElapsedTime(_moved, now).TotalMilliseconds < 300;
        _first = first;
        _moved = now;
    }

    internal static bool MemoryBusy
    {
        get
        {
            var gc = GC.GetGCMemoryInfo();
            return gc.HighMemoryLoadThresholdBytes > 0 &&
                gc.MemoryLoadBytes >= gc.HighMemoryLoadThresholdBytes * .9;
        }
    }

    internal IEnumerable<int> Ahead(int first, int last, int count, int take)
    {
        for (int i = 1; i <= take; i++)
        {
            int index = Reverse ? first - i : last + i;
            if (index < 0 || index >= count) yield break;
            yield return index;
        }
    }

    internal IEnumerable<int> Near(int first, int last, int count)
    {
        var span = Math.Clamp(last - first + 1, 8, 128);
        var busy = MemoryBusy || CpuBusy;
        foreach (var index in Ahead(first, last, count, busy ? span / 2 : span * (Fast ? 1 : 2)))
            yield return index;
        if (busy || Fast) yield break;
        for (int i = 1; i <= span; i++)
        {
            int index = Reverse ? last + i : first - i;
            if (index < 0 || index >= count) yield break;
            yield return index;
        }
    }

    // Warm the whole active result set, starting in the current scroll direction.
    internal IEnumerable<int> All(int first, int last, int count)
    {
        if (count <= 0) yield break;
        if (first < 0 || last < first)
        {
            for (var index = 0; index < count; index++) yield return index;
            yield break;
        }
        first = Math.Clamp(first, 0, count - 1);
        last = Math.Clamp(last, first, count - 1);
        if (Reverse)
        {
            for (var index = first - 1; index >= 0; index--) yield return index;
            for (var index = last + 1; index < count; index++) yield return index;
        }
        else
        {
            for (var index = last + 1; index < count; index++) yield return index;
            for (var index = first - 1; index >= 0; index--) yield return index;
        }
    }
}
