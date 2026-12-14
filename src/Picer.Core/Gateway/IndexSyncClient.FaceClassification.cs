using System.Net.Http.Json;
using Picer.Core.Data;
using Picer.Core.People;

namespace Picer.Core.Gateway;

public sealed partial class IndexSyncClient
{
    public bool UsesAccountSpace => accountMode;

    public async Task<FaceClassificationChangeResult> ClassifyFacesAsync(PicerDatabase database, FaceClassificationChange change,
        CancellationToken cancellationToken = default) =>
        await ApplyFaceClassificationAsync(database, "classify", change, cancellationToken).ConfigureAwait(false);

    public async Task UndoFaceClassificationAsync(PicerDatabase database, string token, CancellationToken cancellationToken = default) =>
        await ApplyFaceClassificationAsync(database, "undo-classification", new FaceClassificationUndoRequest(token), cancellationToken)
            .ConfigureAwait(false);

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
            using var response = await PostMirrorEditAsync("api/sync/v2/people/" + path, request, independent, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(Json, cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidDataException("服务端未返回分类回执。");
            await MergeMetadataAsync(independent, result.Edits, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { _metadataSyncGate.Release(); }
    }
}
