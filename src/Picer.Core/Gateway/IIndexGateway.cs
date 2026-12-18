using Picer.Core.Models;
using Picer.Core.People;
using Picer.Core.Search;
using Picer.Core.Video;
using Picer.Core.Vision;

namespace Picer.Core.Gateway;

public sealed record GatewayHealth(string Status, int SchemaVersion, string MinClientVersion, string ServiceVersion);

public sealed record GatewayPage(IReadOnlyList<ImageRecord> Items, string? NextCursor, int TotalCount);
public sealed record GatewayVideoPage(IReadOnlyList<VideoRecord> Items, string? NextCursor, int TotalCount,
    IReadOnlyDictionary<long, VideoFaceReviewSummary>? FaceReviewSummaries = null,
    IReadOnlyDictionary<long, int>? KeyframeCounts = null);

public interface IIndexGateway : IDisposable
{
    Task<IReadOnlyList<GatewayDirectorySummary>> ListDirectoriesAsync(CancellationToken cancellationToken = default)
        => Task.FromException<IReadOnlyList<GatewayDirectorySummary>>(new NotSupportedException("directory_summary_unavailable"));
    Task<GatewayVideoPage> SearchVideosAsync(GatewayVideoQuery query, int pageSize = 200, string? cursor = null, CancellationToken cancellationToken = default)
        => Task.FromException<GatewayVideoPage>(new NotSupportedException("video_search_unavailable"));
    Task ReleaseReadSnapshotAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<GatewayChangePage> GetChangesAsync(GatewayChangeRequest request, CancellationToken cancellationToken = default)
        => Task.FromException<GatewayChangePage>(new NotSupportedException("mirror_change_feed_unavailable"));
    Task<GatewayHealth> GetHealthAsync(CancellationToken cancellationToken = default);
    Task<GatewayPage> ListImagesAsync(long? sourceId = null, bool includeMissing = false, int pageSize = 200, string? cursor = null, CancellationToken cancellationToken = default);
    Task<ImageRecord?> GetImageAsync(long id, CancellationToken cancellationToken = default);
    Task<Stream?> OpenThumbnailAsync(long imageId, CancellationToken cancellationToken = default);
    Task<GatewayVideoPage> ListVideosAsync(long? sourceId = null, int pageSize = 200, string? cursor = null, CancellationToken cancellationToken = default);
    Task<VideoRecord?> GetVideoAsync(long id, CancellationToken cancellationToken = default);
    Task<Stream?> OpenVideoKeyframeAsync(long keyframeId, CancellationToken cancellationToken = default);
    Task<GatewayPage> SearchAsync(SearchFilters filters, int pageSize = 200, string? cursor = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SourceFolder>> ListSourcesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Tag>> ListTagsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Album>> ListAlbumsAsync(CancellationToken cancellationToken = default);
    Task<GatewayMetadata> GetMetadataAsync(CancellationToken cancellationToken = default);
    async Task<GatewayBrowseMetadata> GetBrowseMetadataAsync(CancellationToken cancellationToken = default)
    {
        var albums = await ListAlbumsAsync(cancellationToken).ConfigureAwait(false);
        var metadata = await GetMetadataAsync(cancellationToken).ConfigureAwait(false);
        var faceModelVersions = metadata.Faces.GroupBy(face => face.ModelVersion, StringComparer.OrdinalIgnoreCase)
            .Select(group => new GatewayFaceModelCount(group.Key, group.Count())).ToArray();
        return new GatewayBrowseMetadata(albums, metadata.AlbumImages, metadata.Locations, [], faceModelVersions);
    }
    Task<IReadOnlyList<PersonSummary>> ListPeopleAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PersonSummary>> ListPeopleLiveAsync(CancellationToken cancellationToken = default)
        => ListPeopleAsync(cancellationToken);
    Task<GatewayPeopleBrowseSnapshot> GetPeopleBrowseSnapshotAsync(string view, string? modelVersion = null,
        long? personId = null, int limit = 500, CancellationToken cancellationToken = default)
        => Task.FromException<GatewayPeopleBrowseSnapshot>(new NotSupportedException("people_browse_unavailable"));
    Task<SourceFolder> RegisterSourceAsync(string path, CancellationToken cancellationToken = default);
    Task<bool> RemoveSourceAsync(long sourceId, CancellationToken cancellationToken = default);
    Task<string> StartScanAsync(long sourceId, CancellationToken cancellationToken = default);
    Task<ScanJobInfo?> GetScanJobAsync(string jobId, CancellationToken cancellationToken = default);
    Task<bool> CancelScanAsync(string jobId, CancellationToken cancellationToken = default);
    Task<int> RemoveRecycledRecordsAsync(IReadOnlyList<long> imageIds, CancellationToken cancellationToken = default);
    Task<string> BackupAsync(string destinationPath, CancellationToken cancellationToken = default);
    Task<bool> PurgeVideoAsync(long id, CancellationToken cancellationToken = default)
        => Task.FromException<bool>(new NotSupportedException("video_purge_unavailable"));
    Task<bool> PurgeMissingImageAsync(long id, CancellationToken cancellationToken = default)
        => Task.FromException<bool>(new NotSupportedException("当前网关不支持彻底删除缺失记录。"));
}
