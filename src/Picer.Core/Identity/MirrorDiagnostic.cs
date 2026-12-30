using System.Net;
using Microsoft.Data.Sqlite;
using Picer.Core.Data;

namespace Picer.Core.Identity;

// Numeric enum values are part of the diagnostic upload protocol. Append only.
public enum MirrorStage
{
    Idle, FaceQueue, Descriptions, MetadataEdits, FaceReviews, Sources, Preferences, Changes,
    Tags, Albums, People, Images, Videos, Metadata, FaceVectors, Relationships, Faces,
    Training, VideoMetadata, Links, Checkpoint, PendingCheck, CatalogCheck, Publication
}

public enum MirrorIssue
{
    None, PendingEdits, SnapshotExpired, SnapshotRequired, Conflict, Unauthorized, Dns,
    Connection, Tls, Timeout, DatabaseBusy, Database, InvalidData, InvalidState,
    Http, Other, MissingCatalog, Incomplete, BaselineRequired
}

public sealed record MirrorFailure(Guid Trace, DateTime Utc, MirrorStage Stage, MirrorIssue Issue,
    int HttpStatus, int SqliteCode, long ElapsedMs)
{
    public static MirrorFailure From(Exception error, MirrorStage stage, Guid trace, long elapsed)
    {
        var issue = error switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.Conflict } http =>
                http.Message.EndsWith("(read_snapshot_expired)", StringComparison.Ordinal) ? MirrorIssue.SnapshotExpired :
                http.Message.EndsWith("(read_snapshot_required)", StringComparison.Ordinal) ? MirrorIssue.SnapshotRequired : MirrorIssue.Conflict,
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } or UnauthorizedAccessException => MirrorIssue.Unauthorized,
            HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => MirrorIssue.Dns,
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => MirrorIssue.Tls,
            HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => MirrorIssue.Connection,
            HttpRequestException => MirrorIssue.Http,
            TimeoutException or OperationCanceledException => MirrorIssue.Timeout,
            SqliteException { SqliteErrorCode: 5 or 6 } => MirrorIssue.DatabaseBusy,
            SqliteException => MirrorIssue.Database,
            InvalidOperationException { Message: "mirror_catalog_missing" } => MirrorIssue.MissingCatalog,
            InvalidOperationException { Message: "manual_edits_still_pending" } => MirrorIssue.PendingEdits,
            InvalidOperationException { Message: "remote_mirror_metadata_incomplete" } => MirrorIssue.Incomplete,
            InvalidOperationException { Message: "remote_baseline_required" or "description_delta_baseline_required" } => MirrorIssue.BaselineRequired,
            InvalidOperationException => MirrorIssue.InvalidState,
            InvalidDataException or System.Text.Json.JsonException => MirrorIssue.InvalidData,
            _ => MirrorIssue.Other
        };
        return new(trace, DateTime.UtcNow, stage, issue,
            error is HttpRequestException { StatusCode: { } code } ? (int)code : 0,
            error is SqliteException db ? db.SqliteExtendedErrorCode : 0, elapsed);
    }
}

public sealed record MirrorDiagnostic(DateTime? LastPullUtc, DateTime? LastSuccessUtc,
    MirrorFailure? LastFailure, int ConsecutiveFailures, bool RetryPending, bool CanPublish,
    MirrorCounts Counts, MirrorCatalogCheck? Catalog);

public sealed record MirrorCatalogCheck(DateTime Utc, long RemoteMedia, long RemoteMetadata,
    bool EpochMatches, int MissingAlbumLinks, int MissingTagLinks);

public sealed record MirrorCounts(long? MediaRevision, long? MetadataRevision, int Descriptions,
    int AlbumLinks, int TagLinks, int OtherEdits, int FaceQueue, int FaceReviews, int Conflicts,
    bool StagedFaces, int SceneTexts, int SceneLayouts, int MissingSceneMembers)
{
    public int CatalogReviews { get; init; }
    public FaceOperationAudit? FaceAudit { get; init; }
    public int Pending => Descriptions + AlbumLinks + TagLinks + OtherEdits + FaceQueue;

    public static MirrorCounts Read(PicerDatabase database)
    {
        using var db = database.OpenReadOnlyConnection();
        var checkpoint = db.GetMirrorCheckpoint();
        var staged = db.HasStagedFaceClassifications();
        var audit = db.ReadFaceOperationAudit();
        using var query = db.Command("""
            SELECT (SELECT COUNT(*) FROM description_outbox WHERE acknowledged=0),
                (SELECT COUNT(*) FROM metadata_edits WHERE server_version=0 AND kind='album-link'),
                (SELECT COUNT(*) FROM metadata_edits WHERE server_version=0 AND kind='tag-link'),
                (SELECT COUNT(*) FROM metadata_edits WHERE server_version=0 AND kind IN
                    ('person','face-state','face-rejection','video-face-state','video-face-rejection')),
                (SELECT COUNT(*) FROM face_classification_outbox WHERE state IN ('pending','received')),
                (SELECT COUNT(*) FROM face_classification_outbox WHERE state='review' AND route='catalog-edit'),
                (SELECT COUNT(*) FROM metadata_edit_conflicts WHERE state='pending'),
                (SELECT COUNT(*) FROM scene_group_descriptions WHERE state='accepted'
                    AND provider<>'picer-local-layout' AND length(trim(summary))>0),
                (SELECT COUNT(*) FROM scene_group_descriptions WHERE state='accepted' AND provider='picer-local-layout'),
                (SELECT COUNT(*) FROM scene_group_descriptions s WHERE state='accepted' AND
                    (NOT json_valid(image_ids_json) OR EXISTS (SELECT 1 FROM json_each(s.image_ids_json) j
                      WHERE NOT EXISTS (SELECT 1 FROM images i WHERE i.id=j.value))))
            """);
        using var row = query.ExecuteReader();
        row.Read();
        return new(checkpoint?.MediaRevision, checkpoint?.MetadataRevision, row.GetInt32(0), row.GetInt32(1),
            row.GetInt32(2), row.GetInt32(3), row.GetInt32(4), audit.History, row.GetInt32(6), staged,
            row.GetInt32(7), row.GetInt32(8), row.GetInt32(9))
            { FaceAudit = audit, CatalogReviews = row.GetInt32(5) };
    }

    public static MirrorCatalogCheck Compare(PicerDatabase database, string epoch, long media, long metadata,
        HashSet<long> albums, HashSet<long> tags, HashSet<string>? missing = null)
    {
        using var db = database.OpenReadOnlyConnection();
        var same = db.GetMirrorCheckpoint()?.Epoch == epoch;
        using var query = db.Command("""
            SELECT kind,entity_id,CAST(field AS INTEGER),operation_id FROM metadata_edits
            WHERE server_version=0 AND kind IN ('album-link','tag-link')
            """);
        using var row = query.ExecuteReader();
        int missingAlbums = 0, missingTags = 0;
        while (row.Read())
        {
            var album = row.GetString(0) == "album-link";
            if (album ? albums.Contains(row.GetInt64(1)) : tags.Contains(row.GetInt64(2))) continue;
            if (album) missingAlbums++;
            else missingTags++;
            if (same) missing?.Add(row.GetString(3));
        }
        return new(DateTime.UtcNow, media, metadata, same, missingAlbums, missingTags);
    }
}
