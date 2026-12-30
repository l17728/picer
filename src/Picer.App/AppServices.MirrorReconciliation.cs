using System.IO;
using System.Text;
using Picer.Core.Logging;
using Picer.Core.Identity;

namespace Picer.App;

public static partial class AppServices
{
    private static readonly CancellationTokenSource MirrorReconciliationLifetime = new();
    private static int _mirrorReconciliationRequested;
    private static int _mirrorReconciliationWorkerRunning;
    private static Task? _mirrorReconciliationWorker;
    private static string MirrorReconciliationMarkerPath => Path.Combine(RemoteDataRoot, "remote-mirror-reconciliation.pending");

    public static void QueueManualMetadataSync(string reason)
    {
        if (ServiceMode && SyncClient is { UsesAccountSpace: true })
            QueueRemoteMirrorReconciliation("manual metadata committed");
        else
            QueueImmediateRemoteSync(reason);
    }

    /// <summary>
    /// Persist a dirty marker and keep reconciling the optional local mirror until a complete
    /// server pull/pending-write push succeeds. The server remains authoritative in service mode.
    /// Local-index/relay mode deliberately does not use this worker.
    /// </summary>
    public static void QueueRemoteMirrorReconciliation(string reason)
    {
        if (!ServiceMode) return;
        try
        {
            Directory.CreateDirectory(RemoteDataRoot);
            var temporary = MirrorReconciliationMarkerPath + ".tmp";
            File.WriteAllText(temporary, "pending\n", Encoding.UTF8);
            File.Move(temporary, MirrorReconciliationMarkerPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn($"Remote mirror pending marker could not be persisted; errorType={exception.GetType().Name}");
        }

        Interlocked.Exchange(ref _mirrorReconciliationRequested, 1);
        if (Interlocked.CompareExchange(ref _mirrorReconciliationWorkerRunning, 1, 0) == 0)
            _mirrorReconciliationWorker = Task.Run(RunRemoteMirrorReconciliationAsync);
        var reasonCode = reason is "remote mirror sync failed" or "startup pending marker" or
            "cold start mirror timeout" or "cold start mirror failure" or "remote face analysis mirror lagging" or
            "manual metadata committed"
            ? reason : "unspecified";
        AppLogger.Info($"Remote mirror reconciliation queued; reason={reasonCode}");
    }

    /// <summary>Resume a previously persisted reconciliation after GUI startup.</summary>
    public static void ResumeRemoteMirrorReconciliation()
    {
        if (!ServiceMode) return;
        try
        {
            var pending = SyncClient is { CanPublishAccountEdits: true } ? ReadPendingManualEdits(Db) : default;
            var legacy = Path.Combine(AppPaths.DataRoot, "remote-mirror-reconciliation.pending");
            if (legacy != MirrorReconciliationMarkerPath && File.Exists(legacy))
                File.Move(legacy, MirrorReconciliationMarkerPath, overwrite: true);
            if (pending.Descriptions) QueueDescriptionSync();
            if (pending.Metadata || File.Exists(MirrorReconciliationMarkerPath))
                QueueRemoteMirrorReconciliation("startup pending marker");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogger.Warn($"Startup manual edit queue check deferred; errorType={exception.GetType().Name}");
            QueueRemoteMirrorReconciliation("startup pending marker");
        }
    }

    internal static (bool Descriptions, bool Metadata) ReadPendingManualEdits(Picer.Core.Data.PicerDatabase database)
    {
        using var connection = database.OpenReadOnlyConnection();
        var staged = connection.HasStagedFaceClassifications();
        using var query = connection.Command("""
            SELECT EXISTS(SELECT 1 FROM description_outbox WHERE acknowledged=0),
                   EXISTS(SELECT 1 FROM face_classification_outbox WHERE state IN ('pending','received'))
                   OR EXISTS(SELECT 1 FROM metadata_edits WHERE server_version=0 AND kind IN
                       ('person','tag-link','album-link','face-state','face-rejection','video-face-state','video-face-rejection'))
            """);
        using var reader = query.ExecuteReader();
        return reader.Read() ? (reader.GetBoolean(0), reader.GetBoolean(1) || staged) : default;
    }

    internal static bool WaitingForCatalog(MirrorDiagnostic state, DateTime now)
    {
        var counts = state.Counts;
        return state.CanPublish && state.LastFailure?.Issue == MirrorIssue.MissingCatalog &&
            state.Catalog is { EpochMatches: true } check && check.Utc <= now && now - check.Utc < TimeSpan.FromMinutes(30) &&
            check.RemoteMedia == counts.MediaRevision && check.RemoteMetadata == counts.MetadataRevision &&
            counts.Pending > 0 && !counts.StagedFaces && counts.FaceQueue == 0 && counts.OtherEdits == 0 &&
            counts.Descriptions == 0 && counts.AlbumLinks == check.MissingAlbumLinks && counts.TagLinks == check.MissingTagLinks;
    }

    private static async Task ReconcileOnceAsync(CancellationToken token)
    {
        // This only throttles the idle retry worker. Explicit sync, fresh edits and
        // incoming space notifications still use the normal publication path.
        if (Volatile.Read(ref _mirrorReconciliationRequested) == 0 &&
            ReadHistory().Failure?.Issue == MirrorIssue.MissingCatalog &&
            ReadMirrorDiagnostic() is { } state && WaitingForCatalog(state, DateTime.UtcNow))
        {
            AppLogger.Info("MirrorSync waiting for missing catalog targets; local edits retained");
            return;
        }
        await SyncRemoteMirrorAsync(token, requireMetadataSync: true, scheduleRetryOnFailure: false).ConfigureAwait(false);
    }

    private static async Task RunRemoteMirrorReconciliationAsync()
    {
        var token = MirrorReconciliationLifetime.Token;
        try
        {
            do
            {
                Interlocked.Exchange(ref _mirrorReconciliationRequested, 0);
                await RetryRemoteMirrorUntilSuccessAsync(
                    ReconcileOnceAsync,
                    token,
                    Task.Delay,
                    exception => AppLogger.Warn($"Remote mirror reconciliation retry deferred; issue={Picer.Core.Identity.MirrorFailure.From(exception, Picer.Core.Identity.MirrorStage.PendingCheck, Guid.Empty, 0).Issue}; errorType={exception.GetType().Name}"),
                    () =>
                    {
                        try
                        {
                            if (Volatile.Read(ref _mirrorReconciliationRequested) == 0)
                                File.Delete(MirrorReconciliationMarkerPath);
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            AppLogger.Warn($"Remote mirror reconciled but pending marker cleanup failed; errorType={exception.GetType().Name}");
                        }
                        AppLogger.Info("Remote mirror reconciliation completed after retry");
                    },
                    hasPending: () => SyncClient is { CanPublishAccountEdits: true } && ReadPendingManualEdits(Db).Metadata)
                    .ConfigureAwait(false);
            } while (!token.IsCancellationRequested && Volatile.Read(ref _mirrorReconciliationRequested) != 0);
        }
        finally
        {
            Volatile.Write(ref _mirrorReconciliationWorkerRunning, 0);
            if (!token.IsCancellationRequested && Volatile.Read(ref _mirrorReconciliationRequested) != 0 &&
                Interlocked.CompareExchange(ref _mirrorReconciliationWorkerRunning, 1, 0) == 0)
                _mirrorReconciliationWorker = Task.Run(RunRemoteMirrorReconciliationAsync);
        }
    }

    internal static async Task RetryRemoteMirrorUntilSuccessAsync(Func<CancellationToken, Task> synchronize,
        CancellationToken cancellationToken, Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Action<Exception>? onFailure = null, Action? onSuccess = null, Func<bool>? hasPending = null)
    {
        delayAsync ??= Task.Delay;
        var delay = TimeSpan.FromSeconds(5);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await delayAsync(delay, cancellationToken).ConfigureAwait(false);
                await synchronize(cancellationToken).ConfigureAwait(false);
                // The first checkpoint may have been created after publication was skipped.
                if (hasPending?.Invoke() == true) throw new InvalidOperationException("manual_edits_still_pending");
                onSuccess?.Invoke();
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                onFailure?.Invoke(exception);
                delay = TimeSpan.FromSeconds(Math.Min(300, delay.TotalSeconds * 2));
            }
        }
    }

    private static void StopRemoteMirrorReconciliation()
    {
        MirrorReconciliationLifetime.Cancel();
        try { _mirrorReconciliationWorker?.Wait(TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { }
    }
}
