using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using Picer.Core.Data;
using Picer.Core.People;

namespace Picer.Core.Gateway;

public sealed class VideoNamingSettlement(long[] faceIds, bool needsReview) : EventArgs
{
    public IReadOnlyList<long> FaceIds { get; } = faceIds;
    public bool NeedsReview { get; } = needsReview;
    public bool IsUndo { get; init; }
}

public sealed class PhotoClassificationSettlement(string operationId, bool needsReview, int changed) : EventArgs
{
    public string OperationId { get; } = operationId;
    public bool NeedsReview { get; } = needsReview;
    public int Changed { get; } = changed;
}

public sealed partial class IndexSyncClient
{
    private readonly SemaphoreSlim _faceOutboxGate = new(1, 1);
    public bool UsesAccountSpace => accountMode;
    public bool CanPublishAccountEdits => accountMode && canWrite;
    public event EventHandler<VideoNamingSettlement>? VideoNamingSettled;
    public event EventHandler<PhotoClassificationSettlement>? PhotoClassificationSettled;

    public async Task ApplyManualCatalogChangeAsync(PicerDatabase database, ManualCatalogChange change,
        CancellationToken cancellationToken = default) =>
        await EnqueueFaceClassificationAsync(database, "catalog-edit", change with
        {
            ImageIds = change.ImageIds.Distinct().Order().ToArray(),
            Tags = change.Tags?.OrderBy(tag => tag.Name, StringComparer.Ordinal).ToArray()
        }, cancellationToken).ConfigureAwait(false);

    public async Task<FaceClassificationChangeResult> ClassifyFacesAsync(PicerDatabase database, FaceClassificationChange change,
        CancellationToken cancellationToken = default) =>
        await EnqueueFaceClassificationAsync(database, "classify",
            change with { FaceIds = change.FaceIds.Distinct().Order().ToArray() }, cancellationToken).ConfigureAwait(false);

    public async Task UndoFaceClassificationAsync(PicerDatabase database, string token, CancellationToken cancellationToken = default) =>
        await EnqueueFaceClassificationAsync(database, "undo-classification", new FaceClassificationUndoRequest(token), cancellationToken)
            .ConfigureAwait(false);

    public async Task UndoVideoNamingAsync(PicerDatabase database, string token, long[] faceIds, CancellationToken cancellationToken = default) =>
        await EnqueueFaceClassificationAsync(database, "undo-new-video", new VideoNamingUndoRequest(token, faceIds), cancellationToken)
            .ConfigureAwait(false);

    public Task<string> QueueFaceClassificationAsync(PicerDatabase database, FaceClassificationChange change,
        CancellationToken cancellationToken = default, Guid? operationId = null)
    {
        if (!accountMode || !canWrite) throw new UnauthorizedAccessException("此设备没有照片空间的编辑权限");
        return Task.Run(() =>
        {
            using var independent = database.OpenIndependentConnection();
            var epoch = independent.GetMirrorCheckpoint()?.Epoch ?? throw new InvalidOperationException("请先刷新照片空间索引");
            return independent.StageFaceClassification(epoch,
                change with { FaceIds = change.FaceIds.Distinct().Order().ToArray() }, operationId);
        }, cancellationToken);
    }

    private async Task<FaceClassificationChangeResult> EnqueueFaceClassificationAsync<T>(PicerDatabase database, string route,
        T request, CancellationToken cancellationToken)
    {
        if (!accountMode) return await ApplyFaceClassificationAsync(database, route, request, cancellationToken).ConfigureAwait(false);
        var operationId = await PersistFaceClassificationAsync(database, route, request, cancellationToken).ConfigureAwait(false);
        if (await DrainFaceClassificationAsync(database, operationId, cancellationToken).ConfigureAwait(false) is { } result)
            return result;
        using var readback = database.OpenIndependentConnection();
        if (readback.GetSavedFaceClassification(operationId) is { } saved)
            return new(saved.Changed, saved.UndoToken, []);
        throw new InvalidOperationException("人脸操作未获确认，请刷新或检查待提交记录");
    }

    private Task<string> PersistFaceClassificationAsync<T>(PicerDatabase database, string route, T request,
        CancellationToken cancellationToken)
    {
        if (!accountMode || !canWrite) throw new UnauthorizedAccessException("此设备没有照片空间的编辑权限");
        return Task.Run(() =>
        {
            using var independent = database.OpenIndependentConnection();
            var epoch = independent.GetMirrorCheckpoint()?.Epoch ?? throw new InvalidOperationException("请先刷新照片空间索引");
            return independent.EnqueueFaceClassification(Guid.NewGuid().ToString("N"), epoch, route, JsonSerializer.Serialize(request, Json));
        }, cancellationToken);
    }

    public Task ResumeFaceClassificationAsync(PicerDatabase database, CancellationToken cancellationToken = default) =>
        accountMode && canWrite ? DrainFaceClassificationAsync(database, null, cancellationToken) : Task.CompletedTask;

    private async Task<FaceClassificationChangeResult?> DrainFaceClassificationAsync(PicerDatabase database,
        string? requested, CancellationToken cancellationToken)
    {
        await _faceOutboxGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var independent = database.OpenIndependentConnection();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                independent.ImportStagedFaceClassifications(Json, cancellationToken);
                if (independent.NextFaceClassification() is not { } entry) break;
                if (independent.GetMirrorCheckpoint()?.Epoch is not { } epoch) return null;
                if (epoch != entry.Epoch)
                {
                    independent.CompleteFaceClassification(entry.Id, null, needsReview: true);
                    NotifyVideoNamingSettled(entry.Route, entry.Payload, needsReview: true);
                    NotifyPhotoClassificationSettled(entry.Route, entry.Id, needsReview: true, changed: 0);
                    if (entry.Id == requested) throw new InvalidOperationException("照片空间版本已变更，人脸操作需要复核");
                    continue;
                }
                FaceClassificationChangeResult result;
                try
                {
                    var recorded = independent.ReadFaceClassificationReceipt(entry.Id, entry.Epoch);
                    if (recorded is null)
                    {
                        if (!independent.MarkFaceClassificationAttempted(entry.Id)) continue;
                        using var payload = JsonDocument.Parse(entry.Payload);
                        recorded = await SendFaceClassificationAsync(independent, entry.Route + "-durable", payload.RootElement,
                            cancellationToken, entry.Id, entry.Epoch).ConfigureAwait(false);
                        independent.RecordFaceClassificationReceipt(entry.Id, entry.Epoch, recorded);
                        Picer.Core.Logging.AppLogger.Info($"Manual face and catalog receipt persisted: action={entry.Route}; changed={recorded.Changed}");
                    }
                    result = recorded;
                    await Task.Run(() =>
                    {
                        if (entry.Route == "catalog-edit") independent.ApplyManualCatalogReceipt(result);
                        else
                        {
                            if (result.Person is { } person)
                                independent.UpsertMirroredPerson(new PersonSummary(person.Id, person.DisplayName, result.Changed, 0));
                            independent.MergeMetadataEdits(result.Edits, applyOnlyChangedFields: true);
                        }
                        independent.CompleteFaceClassification(entry.Id, result.UndoToken, needsReview: false, result.Changed);
                    }, cancellationToken).ConfigureAwait(false);
                    NotifyVideoNamingSettled(entry.Route, entry.Payload, needsReview: false);
                    NotifyPhotoClassificationSettled(entry.Route, entry.Id, needsReview: false, result.Changed);
                }
                catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.BadRequest or
                    HttpStatusCode.Forbidden or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
                {
                    independent.CompleteFaceClassification(entry.Id, null, needsReview: true);
                    NotifyVideoNamingSettled(entry.Route, entry.Payload, needsReview: true);
                    NotifyPhotoClassificationSettled(entry.Route, entry.Id, needsReview: true, changed: 0);
                    if (entry.Id == requested) throw;
                    continue;
                }
                catch (InvalidOperationException exception) when (exception.Message == "catalog_mirror_identity_conflict")
                {
                    independent.CompleteFaceClassification(entry.Id, null, needsReview: true);
                    if (entry.Id == requested) throw;
                    continue;
                }
                if (entry.Id == requested) return result;
            }
            return null;
        }
        finally { _faceOutboxGate.Release(); }
    }

    private void NotifyVideoNamingSettled(string route, string payload, bool needsReview)
    {
        if (route is not ("confirm-new-video" or "undo-new-video") || VideoNamingSettled is not { } listeners) return;
        try
        {
            var ids = route == "confirm-new-video"
                ? JsonSerializer.Deserialize<FaceClassificationChange>(payload, Json)?.FaceIds
                : JsonSerializer.Deserialize<VideoNamingUndoRequest>(payload, Json)?.FaceIds;
            if (ids is not null) listeners(this, new(ids, needsReview) { IsUndo = route == "undo-new-video" });
        }
        catch (Exception exception)
        {
            Picer.Core.Logging.AppLogger.Warn($"Video naming completion notification failed; errorType={exception.GetType().Name}");
        }
    }

    private void NotifyPhotoClassificationSettled(string route, string operationId, bool needsReview, int changed)
    {
        if (route != "classify") return;
        try { PhotoClassificationSettled?.Invoke(this, new(operationId, needsReview, changed)); }
        catch (Exception exception)
        {
            Picer.Core.Logging.AppLogger.Warn($"Photo classification completion notification failed; errorType={exception.GetType().Name}");
        }
    }

    private async Task<FaceClassificationChangeResult> ApplyFaceClassificationAsync<T>(PicerDatabase database, string path,
        T request, CancellationToken cancellationToken)
    {
        if (!canWrite) throw new UnauthorizedAccessException("此设备没有编辑照片空间的权限。");
        await _metadataSyncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var independent = database.OpenIndependentConnection();
            if (independent.GetMirrorCheckpoint() is null)
                throw new InvalidOperationException("请先刷新照片空间索引。");
            var result = await SendFaceClassificationAsync(independent, path, request, cancellationToken).ConfigureAwait(false);
            await MergeMetadataAsync(independent, result.Edits, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { _metadataSyncGate.Release(); }
    }

    private async Task<FaceClassificationChangeResult> SendFaceClassificationAsync<T>(PicerDatabase database, string path,
        T request, CancellationToken cancellationToken, string? operationId = null, string? epoch = null)
    {
        var endpoint = path == "catalog-edit-durable" ? "api/sync/v2/catalog/edit-durable" : "api/sync/v2/people/" + path;
        using var response = await PostMirrorEditAsync(endpoint, request, database, cancellationToken, operationId, epoch).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(Json, cancellationToken)
            .ConfigureAwait(false) ?? throw new InvalidDataException("服务端未返回分类回执。");
    }
}
