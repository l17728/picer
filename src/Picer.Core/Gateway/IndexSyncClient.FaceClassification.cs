using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using Picer.Core.Data;
using Picer.Core.People;

namespace Picer.Core.Gateway;

public sealed partial class IndexSyncClient
{
    private readonly SemaphoreSlim _faceOutboxGate = new(1, 1);
    public bool UsesAccountSpace => accountMode;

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

    private async Task<FaceClassificationChangeResult> EnqueueFaceClassificationAsync<T>(PicerDatabase database, string route,
        T request, CancellationToken cancellationToken)
    {
        if (!accountMode) return await ApplyFaceClassificationAsync(database, route, request, cancellationToken).ConfigureAwait(false);
        if (!canWrite) throw new UnauthorizedAccessException("此设备没有照片空间的编辑权限");
        var operationId = Guid.NewGuid().ToString("N");
        using (var independent = database.OpenIndependentConnection())
        {
            var epoch = independent.GetMirrorCheckpoint()?.Epoch ?? throw new InvalidOperationException("请先刷新照片空间索引");
            operationId = independent.EnqueueFaceClassification(operationId, epoch, route, JsonSerializer.Serialize(request, Json));
        }
        if (await DrainFaceClassificationAsync(database, operationId, cancellationToken).ConfigureAwait(false) is { } result)
            return result;
        using var readback = database.OpenIndependentConnection();
        if (readback.GetSavedFaceClassification(operationId) is { } saved)
            return new(saved.Changed, saved.UndoToken, []);
        throw new InvalidOperationException("人脸操作未获确认，请刷新或检查待提交记录");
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
            while (independent.NextFaceClassification() is { } entry)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (independent.GetMirrorCheckpoint()?.Epoch is not { } epoch) return null;
                if (epoch != entry.Epoch)
                {
                    independent.CompleteFaceClassification(entry.Id, null, needsReview: true);
                    if (entry.Id == requested) throw new InvalidOperationException("照片空间版本已变更，人脸操作需要复核");
                    continue;
                }
                if (!independent.MarkFaceClassificationAttempted(entry.Id)) continue;
                FaceClassificationChangeResult result;
                try
                {
                    using var payload = JsonDocument.Parse(entry.Payload);
                    result = await ApplyFaceClassificationAsync(database, entry.Route + "-durable", payload.RootElement,
                        cancellationToken, entry.Id, entry.Epoch).ConfigureAwait(false);
                }
                catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.BadRequest or
                    HttpStatusCode.Forbidden or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
                {
                    independent.CompleteFaceClassification(entry.Id, null, needsReview: true);
                    if (entry.Id == requested) throw;
                    continue;
                }
                catch (InvalidOperationException exception) when (exception.Message == "catalog_mirror_identity_conflict")
                {
                    independent.CompleteFaceClassification(entry.Id, null, needsReview: true);
                    if (entry.Id == requested) throw;
                    continue;
                }
                independent.CompleteFaceClassification(entry.Id, result.UndoToken, needsReview: false, result.Changed);
                if (entry.Id == requested) return result;
            }
            return null;
        }
        finally { _faceOutboxGate.Release(); }
    }

    private async Task<FaceClassificationChangeResult> ApplyFaceClassificationAsync<T>(PicerDatabase database, string path,
        T request, CancellationToken cancellationToken, string? operationId = null, string? epoch = null)
    {
        if (!canWrite) throw new UnauthorizedAccessException("此设备没有编辑照片空间的权限。");
        await _metadataSyncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var independent = database.OpenIndependentConnection();
            if (independent.GetMirrorCheckpoint() is null)
                throw new InvalidOperationException("请先刷新照片空间索引。");
            var endpoint = path == "catalog-edit-durable" ? "api/sync/v2/catalog/edit-durable" : "api/sync/v2/people/" + path;
            using var response = await PostMirrorEditAsync(endpoint, request, independent, cancellationToken, operationId, epoch)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(Json, cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidDataException("服务端未返回分类回执。");
            if (path == "catalog-edit-durable")
                await WriteDatabaseAsync(() => independent.ApplyManualCatalogReceipt(result), cancellationToken).ConfigureAwait(false);
            else await MergeMetadataAsync(independent, result.Edits, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { _metadataSyncGate.Release(); }
    }
}
