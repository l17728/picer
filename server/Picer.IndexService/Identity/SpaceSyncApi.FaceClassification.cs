using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Picer.Core.Data;
using Picer.Core.Identity;
using Picer.Core.People;
using Picer.Core.Gateway;
using Picer.Core.Search;
using Picer.Core.Video;
using System.Globalization;

namespace Picer.IndexService.Identity;

public sealed partial class SpaceSyncApi
{
    private static IResult ApplyFaceClassification(HttpContext context, string path, byte[] payload, PicerDatabase database,
        AuthorizedDevice device)
    {
        using var transaction = database.BeginTransaction();
        using var state = database.Command("""
            SELECT epoch FROM mirror_revision WHERE id=1
            AND EXISTS(SELECT 1 FROM sync_space_state WHERE id=1 AND state='active')
            """);
        state.Transaction = transaction;
        var epoch = state.ExecuteScalar() as string;
        if (epoch is null || context.Request.Headers["X-Picer-Mirror-Epoch"].ToString() != epoch)
            return Results.Conflict(new { error = "remote_baseline_required" });
        var protector = context.RequestServices.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(path is "/api/sync/v2/people/confirm-new-video-durable" or "/api/sync/v2/people/undo-new-video-durable"
                ? "Picer.VideoNamingUndo" : "Picer.FaceClassificationUndo", device.SpaceId, device.DeviceId, epoch)
            .ToTimeLimitedDataProtector();
        try
        {
            var durable = path.EndsWith("-durable", StringComparison.Ordinal);
            var operationId = context.Request.Headers["X-Picer-Face-Operation"].ToString();
            if (durable && !Guid.TryParseExact(operationId, "N", out _))
                return Results.BadRequest(new { error = "face_operation_id_required" });
            var payloadHash = path + ":" + Convert.ToHexString(SHA256.HashData(payload));
            using var operation = database.Command("""
                SELECT payload_hash,response FROM face_classification_receipts
                WHERE epoch=$epoch AND device_id=$device AND operation_id=$id
                """);
            operation.Transaction = transaction;
            operation.Parameters.AddWithValue("$epoch", epoch);
            operation.Parameters.AddWithValue("$device", device.DeviceId);
            operation.Parameters.AddWithValue("$id", operationId);
            if (durable)
            {
                using var reader = operation.ExecuteReader();
                if (reader.Read())
                    return reader.GetString(0) == payloadHash
                        ? Results.Content(reader.GetString(1), "application/json")
                        : Results.Conflict(new { error = "face_operation_id_conflict" });
            }
            if (path == "/api/sync/v2/catalog/edit-durable")
                return Complete(ApplyManualCatalogChange(database, payload, transaction));
            if (path == "/api/sync/v2/people/confirm-new-video-durable")
            {
                var change = DeviceAuthorization.ReadDocument<FaceClassificationChange>(payload, 256 * 1024);
                if (change.Action != "create_video_person")
                    return Results.BadRequest(new { error = "video_face_naming_invalid" });
                if (change.FaceIds is not { Length: > 0 and <= 5000 } || change.FaceIds.Any(id => id <= 0))
                    return Results.BadRequest(new { error = "video_face_naming_invalid" });
                var namingFaceIds = change.FaceIds.Distinct().ToArray();
                var before = VideoFaceTimelineService.ReadReviewStates(database, namingFaceIds, transaction);
                var namingOperation = DeviceAuthorization.Digest($"durable-video-person:{epoch}:{device.DeviceId}:{operationId}")[..32];
                var naming = database.ConfirmNewPerson(new(change.NewPersonName ?? "", change.FaceIds), epoch,
                    transaction, namingOperation, video: true);
                var after = VideoFaceTimelineService.ReadReviewStates(database, namingFaceIds, transaction);
                var undo = protector.Protect(JsonSerializer.Serialize(new VideoFaceReviewUndo(before, after), DeviceAuthorization.Json),
                    TimeSpan.FromHours(8));
                return Complete(new FaceClassificationChangeResult(namingFaceIds.Length, undo, naming.Edits)
                    { Person = naming.Person });
            }
            if (path == "/api/sync/v2/people/undo-new-video-durable")
            {
                var request = DeviceAuthorization.ReadDocument<FaceClassificationUndoRequest>(payload, 8 * 1024 * 1024);
                var videoUndo = JsonSerializer.Deserialize<VideoFaceReviewUndo>(protector.Unprotect(request.Token), DeviceAuthorization.Json)
                    ?? throw new InvalidOperationException("video_naming_undo_invalid");
                VideoFaceTimelineService.UndoReviewBatch(database, videoUndo, transaction);
                var undoFaceIds = videoUndo.Before.Select(face => face.FaceId).ToHashSet();
                var undoEdits = database.GetPendingMetadataEdits(transaction).Where(edit => undoFaceIds.Contains(edit.EntityId)
                    && edit.Kind is "video-face-state" or "video-face-rejection").ToArray();
                return Complete(new FaceClassificationChangeResult(undoFaceIds.Count, null,
                    database.AcceptMetadataEditsInTransaction(undoEdits, transaction)));
            }

            var people = new PeopleService(database);
            FaceClassificationUndo receipt;
            string? token;
            if (path.EndsWith("/classify", StringComparison.Ordinal) || path.EndsWith("/classify-durable", StringComparison.Ordinal))
            {
                var change = DeviceAuthorization.ReadDocument<FaceClassificationChange>(payload, 256 * 1024);
                if (change.Action == "create_person")
                {
                    if (!durable || device.Kind != "gui")
                        return Results.BadRequest(new { error = "face_person_naming_requires_durable_gui" });
                    var namingOperation = DeviceAuthorization.Digest($"durable-face-person:{epoch}:{device.DeviceId}:{operationId}")[..32];
                    var created = people.ConfirmNewPersonWithUndo(change, epoch, namingOperation, transaction, out var naming);
                    var undo = protector.Protect(JsonSerializer.Serialize(created, DeviceAuthorization.Json), TimeSpan.FromHours(8));
                    return Complete(new FaceClassificationChangeResult(created.Changed, undo, naming.Edits) { Person = naming.Person });
                }
                receipt = people.ApplyClassificationChange(change, transaction);
                token = receipt.Changed == 0 ? null
                    : protector.Protect(JsonSerializer.Serialize(receipt, DeviceAuthorization.Json), TimeSpan.FromHours(8));
            }
            else
            {
                var request = DeviceAuthorization.ReadDocument<FaceClassificationUndoRequest>(payload, 8 * 1024 * 1024);
                receipt = JsonSerializer.Deserialize<FaceClassificationUndo>(protector.Unprotect(request.Token), DeviceAuthorization.Json)
                    ?? throw new InvalidOperationException("face_classification_receipt_invalid");
                people.UndoClassificationChange(receipt, transaction);
                token = null;
            }
            var ids = receipt.After.Select(value => value.FaceId).ToHashSet();
            var edits = database.GetPendingMetadataEdits(transaction).Where(edit => ids.Contains(edit.EntityId)
                && edit.Kind is "face-state" or "face-rejection").ToArray();
            var accepted = database.AcceptMetadataEditsInTransaction(edits, transaction);
            return Complete(new FaceClassificationChangeResult(receipt.Changed, token, accepted));

            IResult Complete(FaceClassificationChangeResult result)
            {
                if (durable)
                {
                    operation.CommandText = """
                        INSERT INTO face_classification_receipts(epoch,device_id,operation_id,payload_hash,response)
                        VALUES($epoch,$device,$id,$hash,$response)
                        """;
                    operation.Parameters.AddWithValue("$hash", payloadHash);
                    operation.Parameters.AddWithValue("$response", JsonSerializer.Serialize(result, DeviceAuthorization.Json));
                    operation.ExecuteNonQuery();
                }
                transaction.Commit();
                return Results.Json(result);
            }
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { error = path == "/api/sync/v2/catalog/edit-durable"
                ? "catalog_change_invalid" : "face_classification_change_invalid" });
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or CryptographicException
            || exception is SqliteException { SqliteErrorCode: 19 })
        {
            return Results.Conflict(new { error = "face_classification_conflict" });
        }
    }

    private static FaceClassificationChangeResult ApplyManualCatalogChange(PicerDatabase database, byte[] payload,
        SqliteTransaction transaction)
    {
        var change = DeviceAuthorization.ReadDocument<ManualCatalogChange>(payload, 2 * 1024 * 1024);
        if (change.ImageIds is not { Length: <= 50000 } || change.ImageIds.Any(id => id <= 0))
            throw new ArgumentException("catalog_images_invalid");
        var ids = change.ImageIds.ToHashSet();
        using (var images = database.Command("""
            SELECT COUNT(*) FROM images WHERE status='active' AND id IN (SELECT value FROM json_each($ids))
            """))
        {
            images.Transaction = transaction;
            images.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
            if ((long)images.ExecuteScalar()! != ids.Count) throw new InvalidOperationException("catalog_image_unavailable");
        }
        IReadOnlyList<Tag> tags = [];
        Album? album = null;
        switch (change.Action)
        {
            case "create-tag-album":
                var linked = SemanticEngine.AddTagWithAlbum(database, RequireName(change.Name), ids, transaction);
                tags = [linked.Tag];
                album = linked.Album;
                break;
            case "create-album" when ids.Count == 0:
                var name = RequireName(change.Name);
                album = SemanticEngine.FindAlbumByName(database, name, transaction)
                    ?? SemanticEngine.AddAlbum(database, name, transaction: transaction);
                break;
            case "photo-tags" when ids.Count > 0 && change.Tags is { Length: > 0 } changes &&
                (long)ids.Count * changes.Length <= 50000:
                var normalized = changes.Select(tag => (RequireName(tag?.Name), tag!.Assigned)).ToArray();
                if (normalized.Select(tag => tag.Item1).Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
                    throw new ArgumentException("catalog_tags_ambiguous");
                tags = SemanticEngine.ApplyPhotoTagChanges(database, ids, normalized, transaction, ensureTagAlbums: true);
                break;
            default:
                throw new ArgumentException("catalog_action_invalid");
        }
        var albums = album is not null ? new[] { album } : tags.Select(tag => SemanticEngine.FindAlbumByName(database, tag.Name, transaction))
            .OfType<Album>().Where(linked => linked.Description == SemanticEngine.TagAlbumDescription).ToArray();
        var albumIds = albums.Select(linked => linked.Id).ToHashSet();
        var tagIds = tags.Select(tag => tag.Id.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        var imageIds = ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        var edits = database.GetPendingMetadataEdits(transaction).Where(edit =>
            edit.Kind == "tag-link" && ids.Contains(edit.EntityId) && tagIds.Contains(edit.Field) ||
            edit.Kind == "album-link" && albumIds.Contains(edit.EntityId) && imageIds.Contains(edit.Field)).ToArray();
        var accepted = database.AcceptMetadataEditsInTransaction(edits, transaction);
        return new FaceClassificationChangeResult(ids.Count, null, accepted) { Tags = tags, Albums = albums };

        static string RequireName(string? value) => value?.Trim() is { Length: > 0 and <= 100 } name
            ? name : throw new ArgumentException("catalog_name_invalid");
    }
}
