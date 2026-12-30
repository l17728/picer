using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Picer.Core.Gateway;
using Picer.Core.Identity;
using Picer.Core.Logging;

namespace Picer.App;

public static partial class AppServices
{
    private sealed record MirrorHistory(DateTime? Pull = null, DateTime? Success = null,
        MirrorFailure? Failure = null, int Failures = 0, MirrorCatalogCheck? Catalog = null);

    private static readonly object HistoryLock = new();
    private static string HistoryPath => Path.Combine(RemoteDataRoot, "mirror-health.json");

    private static MirrorHistory ReadHistory()
    {
        lock (HistoryLock)
        {
            try { return File.Exists(HistoryPath) ? JsonSerializer.Deserialize<MirrorHistory>(File.ReadAllBytes(HistoryPath)) ?? new() : new(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
        }
    }

    private static void UpdateHistory(Func<MirrorHistory, MirrorHistory> update)
    {
        if (!ServiceMode) return;
        lock (HistoryLock)
        {
            try
            {
                var path = HistoryPath;
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(update(ReadHistory())));
                File.Move(temp, path, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { AppLogger.Warn("Mirror diagnostic persistence failed; type=" + e.GetType().Name); }
        }
    }

    internal static MirrorDiagnostic? ReadMirrorDiagnostic()
    {
        if (!ServiceMode) return null;
        var history = ReadHistory();
        return new(history.Pull, history.Success, history.Failure, history.Failures,
            File.Exists(MirrorReconciliationMarkerPath), SyncClient?.CanPublishAccountEdits == true,
            MirrorCounts.Read(Db), history.Catalog);
    }

    // A separate client owns this read snapshot. Never release the background worker's snapshot.
    internal static async Task<MirrorCatalogCheck> CheckMirrorCatalogAsync(CancellationToken token)
    {
        await RemoteMirrorGate.WaitAsync(token).ConfigureAwait(false);
        try { return await ReadCatalogCheckAsync(token).ConfigureAwait(false); }
        finally { RemoteMirrorGate.Release(); }
    }

    private static async Task<MirrorCatalogCheck> ReadCatalogCheckAsync(CancellationToken token)
    {
        using var client = OpenDiagnosticClient() ?? throw new InvalidOperationException("account_required");
        using var gateway = new HttpIndexGateway(client);
        await using var scope = new GatewayReadSnapshotScope(gateway);
        var page = await gateway.GetChangesAsync(new(PageSize: 1), token).ConfigureAwait(false);
        if (page.ResetRequired || string.IsNullOrEmpty(page.Snapshot)) throw new InvalidDataException("snapshot_unavailable");
        var tags = await gateway.ListTagsAsync(token).ConfigureAwait(false);
        var albums = await gateway.ListAlbumsAsync(token).ConfigureAwait(false);
        var result = MirrorCounts.Compare(Db, page.Epoch, page.Through, page.MetadataRevision,
            albums.Select(a => a.Id).ToHashSet(), tags.Select(t => t.Id).ToHashSet());
        UpdateHistory(h => h with { Catalog = result });
        AppLogger.Info($"Mirror catalog check; sameEpoch={result.EpochMatches}; missingAlbumLinks={result.MissingAlbumLinks}; missingTagLinks={result.MissingTagLinks}");
        return result;
    }

    private sealed class MirrorAttempt
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly Guid _trace = Guid.NewGuid();
        private MirrorStage _stage;
        private MirrorFailure? _failure;

        public bool CanRestartRead => _stage is >= MirrorStage.Changes and <= MirrorStage.FaceVectors;
        public void Step(MirrorStage stage)
        {
            _stage = stage;
            AppLogger.Info($"MirrorSync trace={_trace:N}; stage={stage}; elapsedMs={_watch.ElapsedMilliseconds}");
        }

        public void Fail(Exception error)
        {
            var failure = MirrorFailure.From(error, _stage, _trace, _watch.ElapsedMilliseconds);
            _failure ??= failure;
            AppLogger.Warn($"MirrorSync trace={_trace:N}; stage={_stage}; issue={failure.Issue}; http={failure.HttpStatus}; sqlite={failure.SqliteCode}; elapsedMs={failure.ElapsedMs}; type={error.GetType().Name}");
        }

        public async Task FinishAsync(bool pulled, CancellationToken token)
        {
            if (!ServiceMode) return;
            var now = DateTime.UtcNow;
            if (!pulled && _failure is null) Fail(new InvalidOperationException("remote_mirror_metadata_incomplete"));
            if (pulled && _failure is null)
            {
                try
                {
                    Step(MirrorStage.PendingCheck);
                    var pending = ReadPendingManualEdits(Db);
                    if (SyncClient?.CanPublishAccountEdits == true && (pending.Metadata || pending.Descriptions))
                    {
                        var counts = MirrorCounts.Read(Db);
                        var catalog = ReadHistory().Catalog;
                        if (counts.AlbumLinks + counts.TagLinks > 0 && AccountClient is not null &&
                            (catalog is null || catalog.Utc < DateTime.UtcNow.AddMinutes(-30) ||
                             catalog.RemoteMetadata != counts.MetadataRevision))
                        {
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                            deadline.CancelAfter(TimeSpan.FromSeconds(45));
                            try { catalog = await ReadCatalogCheckAsync(deadline.Token).ConfigureAwait(false); }
                            catch (Exception ex) when (!token.IsCancellationRequested)
                            {
                                catalog = null;
                                AppLogger.Warn($"Mirror catalog unavailable; issue={MirrorFailure.From(ex, MirrorStage.CatalogCheck, _trace, 0).Issue}");
                            }
                        }
                        var blocked = catalog is { EpochMatches: true } && catalog.MissingAlbumLinks + catalog.MissingTagLinks > 0;
                        AppLogger.Info($"MirrorSync trace={_trace:N}; pending={counts.Pending}; albumLinks={counts.AlbumLinks}; tagLinks={counts.TagLinks}; descriptions={counts.Descriptions}; faceReviews={counts.FaceReviews}; conflicts={counts.Conflicts}");
                        Fail(new InvalidOperationException(blocked ? "mirror_catalog_missing" : "manual_edits_still_pending"));
                    }
                }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
                { Fail(ex); }
            }
            UpdateHistory(h => h with
            {
                Pull = pulled ? now : h.Pull, Success = _failure is null && pulled ? now : h.Success,
                Failure = _failure ?? h.Failure, Failures = _failure is null ? 0 : h.Failures + 1
            });
            AppLogger.Info($"MirrorSync trace={_trace:N}; pulled={pulled}; issue={_failure?.Issue ?? MirrorIssue.None}; elapsedMs={_watch.ElapsedMilliseconds}");
        }
    }
}
