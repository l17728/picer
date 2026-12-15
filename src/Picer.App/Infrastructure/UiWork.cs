using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Threading;
using Picer.Core.Logging;
using Picer.Core.Data;

namespace Picer.App.Infrastructure;

internal static class UiWork
{
    public const int DefaultBatchSize = 40;
    private static readonly SemaphoreSlim DatabaseGate = new(1, 1);

    public static Task<T> ReadSnapshotAsync<T>(string operation, PicerDatabase database,
        Func<PicerDatabase, T> read, CancellationToken cancellationToken = default)
    {
        // Isolated :memory: fixtures cannot be reopened. Keep their shared
        // connection serialized; production file-backed indexes never take this gate.
        if (!database.SupportsIndependentReadSnapshots)
            return RunDatabaseAsync(operation, () => read(database), cancellationToken);
        return Task.Run(() =>
        {
            var timer = Stopwatch.StartNew();
            var result = database.ReadSnapshot(read, cancellationToken);
            AppLogger.Info($"DatabaseRead {operation}: snapshotMs={timer.ElapsedMilliseconds}");
            return result;
        }, cancellationToken);
    }

    public static Task<T> RunAsync<T>(Func<T> work, CancellationToken cancellationToken = default) =>
        Task.Run(work, cancellationToken);

    public static Task RunAsync(Action work, CancellationToken cancellationToken = default) =>
        Task.Run(work, cancellationToken);

    public static async Task<T> RunDatabaseAsync<T>(Func<T> work, CancellationToken cancellationToken = default)
    {
        await DatabaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(work, cancellationToken).ConfigureAwait(false); }
        finally { DatabaseGate.Release(); }
    }

    public static async Task<T> RunDatabaseAsync<T>(string operation, Func<T> work, CancellationToken cancellationToken = default)
    {
        if (operation.StartsWith("RemoteMirror.", StringComparison.Ordinal) || operation.StartsWith("RemoteVideos.", StringComparison.Ordinal))
            await WaitForDescriptionIdleAsync(cancellationToken).ConfigureAwait(false);
        if (operation.StartsWith("RemoteMirror.", StringComparison.Ordinal) || operation.StartsWith("RemoteVideos.", StringComparison.Ordinal))
            await AppServices.ForegroundReads.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stopwatch = Stopwatch.StartNew();
        await DatabaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var queueMilliseconds = stopwatch.ElapsedMilliseconds;
        try
        {
            var result = await Task.Run(work, cancellationToken).ConfigureAwait(false);
            LogDatabaseTiming(operation, queueMilliseconds, stopwatch.ElapsedMilliseconds - queueMilliseconds);
            return result;
        }
        finally { DatabaseGate.Release(); }
    }

    public static async Task RunDatabaseAsync(string operation, Action work, CancellationToken cancellationToken = default)
    {
        if (operation.StartsWith("RemoteMirror.", StringComparison.Ordinal) || operation.StartsWith("RemoteVideos.", StringComparison.Ordinal))
            await WaitForDescriptionIdleAsync(cancellationToken).ConfigureAwait(false);
        if (operation.StartsWith("RemoteMirror.", StringComparison.Ordinal) || operation.StartsWith("RemoteVideos.", StringComparison.Ordinal))
            await AppServices.ForegroundReads.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stopwatch = Stopwatch.StartNew();
        await DatabaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var queueMilliseconds = stopwatch.ElapsedMilliseconds;
        try
        {
            await Task.Run(work, cancellationToken).ConfigureAwait(false);
            LogDatabaseTiming(operation, queueMilliseconds, stopwatch.ElapsedMilliseconds - queueMilliseconds);
        }
        finally { DatabaseGate.Release(); }
    }

    private static void LogDatabaseTiming(string operation, long queueMilliseconds, long executionMilliseconds)
    {
        if (queueMilliseconds >= 100 || executionMilliseconds >= 100)
            AppLogger.Info($"DatabaseWork {operation}: queue={queueMilliseconds} ms; execute={executionMilliseconds} ms");
    }

    private static async Task WaitForDescriptionIdleAsync(CancellationToken cancellationToken)
    {
        if (!AppServices.IsDescriptionRunning) return;
        AppLogger.Info("Remote mirror database work deferred while directory description is running");
        while (AppServices.IsDescriptionRunning)
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
    }

    public static async Task RunDatabaseAsync(Action work, CancellationToken cancellationToken = default)
    {
        await DatabaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await Task.Run(work, cancellationToken).ConfigureAwait(false); }
        finally { DatabaseGate.Release(); }
    }

    public static void ReconcileRows<T>(ObservableCollection<T> current, IReadOnlyList<T> rows) where T : class
    {
        var retained = rows.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var index = current.Count - 1; index >= 0; index--)
            if (!retained.Contains(current[index])) current.RemoveAt(index);
        for (var index = 0; index < rows.Count; index++)
        {
            if (index < current.Count && ReferenceEquals(current[index], rows[index])) continue;
            var oldIndex = current.IndexOf(rows[index]);
            if (oldIndex < 0) current.Insert(index, rows[index]);
            else current.Move(oldIndex, index);
        }
    }

    public static async Task AddInBatchesAsync<T>(IEnumerable<T> items, Action<T> add,
        CancellationToken cancellationToken = default, int batchSize = DefaultBatchSize)
    {
        foreach (var batch in items.Chunk(batchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var item in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                add(item);
            }
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
    }

    public static async void Forget(this Task task, Action<Exception>? onError = null)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception exception) { onError?.Invoke(exception); }
    }
}
