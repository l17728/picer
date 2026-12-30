using Picer.Core.Logging;

namespace Picer.Core.Thumbnails;

// Only generated, versioned derivatives are eligible. Never sweep local library thumbnails.
internal sealed class ThumbnailDiskBudget(string directory, bool agent, long capacity)
{
    private const long Reserve = 2L << 30;
    private const long Interval = 16L << 20;
    private long _remaining;
    private int _running;

    public void Published(long bytes)
    {
        if (Interlocked.Add(ref _remaining, -bytes) > 0 ||
            Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                Interlocked.Exchange(ref _remaining, Interval);
                var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!).AvailableFreeSpace;
                var removed = Trim(free);
                if (free < Reserve || removed > 0)
                    AppLogger.Info($"Thumbnail budget agent={agent} lowSpace={free < Reserve} freeMiB={free >> 20} removed={removed}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { AppLogger.Warn($"Thumbnail budget skipped errorType={ex.GetType().Name}"); }
            finally { Volatile.Write(ref _running, 0); }
        });
    }

    internal int Trim(long free)
    {
        var root = new DirectoryInfo(directory);
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0) return 0;
        var files = root.EnumerateFiles(agent ? "*.agent-*.v1.jpg" : "v1-*.jpg")
            .Where(f => Owned(f.Name) && (f.Attributes & FileAttributes.ReparsePoint) == 0).ToList();
        long total = files.Sum(f => f.Length);
        if (total <= capacity && free >= Reserve) return 0;
        var target = Math.Max(0, Math.Min(capacity - capacity / 10, total - Math.Max(0, Reserve - free)));
        var cutoff = DateTime.UtcNow.AddMinutes(-5);
        int removed = 0;
        foreach (var file in files.OrderBy(f => f.LastAccessTimeUtc))
        {
            if (total <= target) break;
            try
            {
                file.Refresh();
                if (!file.Exists || file.LastWriteTimeUtc >= cutoff || file.LastAccessTimeUtc >= cutoff) continue;
                var length = file.Length;
                file.Delete();
                total -= length;
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    private bool Owned(string name)
    {
        if (!agent) return name.Length == 71 && name.StartsWith("v1-", StringComparison.Ordinal)
            && name.EndsWith(".jpg", StringComparison.Ordinal) && name[3..^4].All(Uri.IsHexDigit);
        int i = name.IndexOf(".agent-", StringComparison.Ordinal);
        return i > 0 && name.Length == i + 78 && name.EndsWith(".v1.jpg", StringComparison.Ordinal)
            && name[..i].All(char.IsAsciiDigit) && name[(i + 7)..^7].All(Uri.IsHexDigit);
    }
}
