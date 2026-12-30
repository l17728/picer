using Microsoft.Data.Sqlite;
using Picer.Core.People;
using Picer.Core.Search;
using System.Text.Json;

namespace Picer.Core.Data;

public sealed record FaceOperationAudit(int History, int Matched, int MissingRejection)
{
    public int ArchivedDuplicates { get; init; }
    public string Summary => $"历史分类操作（全部模型）复核记录 {History} 条" +
        (Matched == 0 ? "" : $"，其中归属已核实 {Matched} 条（缺少拒绝记录 {MissingRejection} 条）") +
        (ArchivedDuplicates == 0 ? "" : $"，重复操作已归档 {ArchivedDuplicates} 条");
}

public sealed partial class PicerDatabase
{
    private FaceClassificationJournal FaceJournal => new(DatabasePath + ".face-journal");

    internal string StageFaceClassification(string epoch, FaceClassificationChange change, Guid? operationId = null) =>
        FaceJournal.Append(epoch, change, operationId);

    public bool HasStagedFaceClassifications() => !_isInMemory && FaceJournal.Read().Count > 0;

    internal void ImportStagedFaceClassifications(JsonSerializerOptions json, CancellationToken token)
    {
        if (_isInMemory) return;
        var journal = FaceJournal;
        foreach (var item in journal.Read())
        {
            token.ThrowIfCancellationRequested();
            if (journal.Claim(item.Path) is not { } claimed) continue;
            using var command = Command("""
                INSERT OR IGNORE INTO face_classification_outbox(operation_id,epoch,route,payload)
                VALUES($id,$epoch,$route,$payload)
                """);
            command.Parameters.AddWithValue("$id", item.Entry.Id);
            command.Parameters.AddWithValue("$epoch", item.Entry.Epoch);
            command.Parameters.AddWithValue("$route", item.Entry.Change.Action == "create_video_person"
                ? "confirm-new-video" : "classify");
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(item.Entry.Change, json));
            command.ExecuteNonQuery();
            File.Delete(claimed);
        }
    }

    private void MigrateFaceClassificationOutbox()
    {
        using var transaction = BeginTransaction();
        using var command = Command("""
            CREATE TABLE IF NOT EXISTS face_classification_outbox(
                seq INTEGER PRIMARY KEY AUTOINCREMENT, operation_id TEXT NOT NULL UNIQUE,
                epoch TEXT NOT NULL, route TEXT NOT NULL, payload TEXT NOT NULL,
                state TEXT NOT NULL DEFAULT 'pending', attempted INTEGER NOT NULL DEFAULT 0,
                changed INTEGER NOT NULL DEFAULT 0, undo_token TEXT);
            CREATE INDEX IF NOT EXISTS ix_face_classification_outbox_pending ON face_classification_outbox(state,seq);
            CREATE TABLE IF NOT EXISTS face_classification_receipts(
                epoch TEXT NOT NULL, device_id TEXT NOT NULL, operation_id TEXT NOT NULL,
                payload_hash TEXT NOT NULL, response TEXT NOT NULL,
                PRIMARY KEY(epoch,device_id,operation_id));
            PRAGMA user_version=95;
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public string EnqueueFaceClassification(string id, string epoch, string route, string payload)
    {
        using var transaction = BeginTransaction();
        using var command = Command("""
            INSERT INTO face_classification_outbox(operation_id,epoch,route,payload)
            SELECT $id,$epoch,$route,$payload WHERE NOT EXISTS (
                SELECT 1 FROM face_classification_outbox
                WHERE epoch=$epoch AND route=$route AND payload=$payload AND state IN ('pending','received'));
            SELECT operation_id FROM face_classification_outbox
            WHERE epoch=$epoch AND route=$route AND payload=$payload AND state IN ('pending','received') ORDER BY seq LIMIT 1;
            """);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$epoch", epoch);
        command.Parameters.AddWithValue("$route", route);
        command.Parameters.AddWithValue("$payload", payload);
        var queuedId = (string?)command.ExecuteScalar() ?? throw new InvalidOperationException("face_operation_not_queued");
        transaction.Commit();
        return queuedId;
    }

    public (string Id, string Epoch, string Route, string Payload)? NextFaceClassification()
    {
        using var command = Command("""
            SELECT operation_id,epoch,route,payload FROM face_classification_outbox
            WHERE state IN ('pending','received') ORDER BY seq LIMIT 1
            """);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)) : null;
    }

    public bool MarkFaceClassificationAttempted(string id)
    {
        using var command = Command("""
            UPDATE face_classification_outbox SET attempted=1 WHERE operation_id=$id AND state='pending'
            """);
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() == 1;
    }

    public void CompleteFaceClassification(string id, string? undoToken, bool needsReview, int changed = 0)
    {
        using var command = Command("""
            UPDATE face_classification_outbox SET state=$state,undo_token=$undo,changed=$changed WHERE operation_id=$id
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$state", needsReview ? "review" : "saved");
        command.Parameters.AddWithValue("$undo", (object?)undoToken ?? DBNull.Value);
        command.Parameters.AddWithValue("$changed", changed);
        command.ExecuteNonQuery();
    }

    public void RecordFaceClassificationReceipt(string id, string epoch, FaceClassificationChangeResult receipt)
    {
        using var transaction = BeginTransaction();
        using var command = Command("""
            INSERT OR IGNORE INTO face_classification_receipts(epoch,device_id,operation_id,payload_hash,response)
            VALUES($epoch,'client-mirror',$id,'', $response);
            UPDATE face_classification_outbox SET state='received',changed=$changed,undo_token=$undo
            WHERE operation_id=$id AND state='pending';
            """);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$epoch", epoch);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$response", JsonSerializer.Serialize(receipt));
        command.Parameters.AddWithValue("$changed", receipt.Changed);
        command.Parameters.AddWithValue("$undo", (object?)receipt.UndoToken ?? DBNull.Value);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public FaceClassificationChangeResult? ReadFaceClassificationReceipt(string id, string epoch)
    {
        using var command = Command("""
            SELECT response FROM face_classification_receipts
            WHERE epoch=$epoch AND device_id='client-mirror' AND operation_id=$id
            """);
        command.Parameters.AddWithValue("$epoch", epoch);
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<FaceClassificationChangeResult>(json) : null;
    }

    public HashSet<long> GetQueuedFaceRemovalIds()
    {
        var epoch = GetMirrorCheckpoint()?.Epoch;
        HashSet<long> result = _isInMemory ? [] : FaceJournal.Read().Where(item =>
            item.Entry.Epoch == epoch && item.Entry.Change.Action is "ignore" or "move" or "unassign" or "resolve_conflict" or "reject" or "create_person")
            .SelectMany(item => item.Entry.Change.FaceIds).ToHashSet();
        using var command = Command("""
            SELECT DISTINCT item.value FROM face_classification_outbox queued,
                json_each(queued.payload,'$.faceIds') item
            WHERE queued.route='classify' AND queued.state IN ('pending','received')
              AND queued.epoch=(SELECT epoch FROM mirror_checkpoint WHERE id=1)
              AND json_extract(queued.payload,'$.action') IN ('ignore','move','unassign','resolve_conflict','reject','create_person')
            """);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetInt64(0));
        return result;
    }

    public HashSet<long> GetQueuedVideoPersonFaceIds()
    {
        var epoch = GetMirrorCheckpoint()?.Epoch;
        HashSet<long> result = _isInMemory ? [] : FaceJournal.Read()
            .Where(item => item.Entry.Epoch == epoch && item.Entry.Change.Action == "create_video_person")
            .SelectMany(item => item.Entry.Change.FaceIds).ToHashSet();
        using var command = Command("""
            SELECT DISTINCT item.value FROM face_classification_outbox queued,
                json_each(queued.payload,'$.faceIds') item
            WHERE queued.route='confirm-new-video' AND queued.state IN ('pending','received') AND queued.epoch=$epoch
            """);
        command.Parameters.AddWithValue("$epoch", (object?)epoch ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetInt64(0));
        return result;
    }

    public (int Changed, string? UndoToken)? GetSavedFaceClassification(string id)
    {
        using var command = Command("""
            SELECT changed,undo_token FROM face_classification_outbox WHERE operation_id=$id AND state='saved'
            """);
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1)) : null;
    }

    public string? GetFaceClassificationState(string id)
    {
        using var command = Command("SELECT state FROM face_classification_outbox WHERE operation_id=$id");
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() as string
            ?? (!_isInMemory && FaceJournal.Read().Any(item => item.Entry.Id == id) ? "pending" : null);
    }

    public string? GetLastFaceClassificationUndo(string epoch)
    {
        if (!_isInMemory && FaceJournal.HasPhotoClassifications(epoch)) return null;
        using var command = Command("""
            SELECT original.undo_token FROM face_classification_outbox original
            WHERE original.epoch=$epoch AND original.route='classify'
                AND original.state='saved' AND original.undo_token IS NOT NULL
            AND NOT EXISTS(SELECT 1 FROM face_classification_outbox WHERE epoch=$epoch AND state IN ('pending','received')
                AND route IN ('classify','undo-classification'))
            AND NOT EXISTS(SELECT 1 FROM face_classification_outbox undo
                WHERE undo.epoch=original.epoch AND undo.route='undo-classification'
                    AND undo.state IN ('saved','review')
                    AND json_extract(undo.payload,'$.token')=original.undo_token)
            ORDER BY original.seq DESC LIMIT 1
            """);
        command.Parameters.AddWithValue("$epoch", epoch);
        return command.ExecuteScalar() as string;
    }

    public bool CancelLastUnsentFaceClassification(string epoch)
    {
        if (!_isInMemory && FaceJournal.CancelLastPhotoClassification(epoch) is { } journalResult)
            return journalResult;
        using var command = Command("""
            UPDATE face_classification_outbox SET state='canceled'
            WHERE seq=(SELECT MAX(seq) FROM face_classification_outbox WHERE epoch=$epoch AND state IN ('saved','pending','received')
                AND route IN ('classify','undo-classification'))
              AND state='pending' AND attempted=0 AND route='classify'
            """);
        command.Parameters.AddWithValue("$epoch", epoch);
        return command.ExecuteNonQuery() == 1;
    }

    public bool CancelUnsentVideoNaming(string epoch, string operationId)
    {
        if (!_isInMemory && FaceJournal.CancelVideoNaming(epoch, operationId) is { } journalResult)
            return journalResult;
        using var command = Command("""
            UPDATE face_classification_outbox SET state='canceled'
            WHERE operation_id=$id AND epoch=$epoch AND route='confirm-new-video'
                AND state='pending' AND attempted=0
            """);
        command.Parameters.AddWithValue("$id", operationId);
        command.Parameters.AddWithValue("$epoch", epoch);
        return command.ExecuteNonQuery() == 1;
    }

    public (string OperationId, string? UndoToken, long[] FaceIds)? GetLatestVideoNaming(string epoch, long videoId)
    {
        using var command = Command("""
            SELECT original.operation_id, original.undo_token, original.payload FROM face_classification_outbox original
            WHERE original.epoch=$epoch AND original.route='confirm-new-video' AND original.state IN ('pending','received','saved')
              AND EXISTS(SELECT 1 FROM json_each(original.payload,'$.faceIds') face
                  JOIN video_effective_faces owned ON owned.id=face.value WHERE owned.reference_id=$video)
              AND NOT EXISTS(SELECT 1 FROM face_classification_outbox undo
                  WHERE undo.epoch=original.epoch AND undo.route='undo-new-video' AND undo.state<>'canceled'
                    AND json_extract(undo.payload,'$.token')=original.undo_token)
            ORDER BY original.seq DESC LIMIT 1
            """);
        command.Parameters.AddWithValue("$epoch", epoch);
        command.Parameters.AddWithValue("$video", videoId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        using var payload = JsonDocument.Parse(reader.GetString(2));
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
            payload.RootElement.GetProperty("faceIds").EnumerateArray().Select(id => id.GetInt64()).ToArray());
    }

    // Review rows are historical attempts, not a list of unassigned faces. Never
    // infer a receipt or rewrite the journal from a matching projection.
    public FaceOperationAudit ReadFaceOperationAudit()
    {
        using var command = Command("""
            WITH history AS (
                SELECT epoch,route,CASE WHEN json_valid(payload) THEN payload ELSE '{}' END AS body
                FROM face_classification_outbox WHERE state='review' AND route<>'catalog-edit'
            ), matches AS (
                SELECT json_extract(body,'$.faceIds[0]') AS face,
                    json_extract(body,'$.expectedSuggestedPersonId') AS suggestion,
                    CASE WHEN route='classify' AND epoch=(SELECT epoch FROM mirror_checkpoint LIMIT 1)
                      AND json_extract(body,'$.action')='resolve_conflict'
                      AND json_array_length(body,'$.faceIds')=1
                      AND json_extract(body,'$.expectedManualPersonId')=json_extract(body,'$.personId')
                      AND json_extract(body,'$.expectedSuggestedPersonId')>0
                      AND EXISTS (
                        SELECT 1 FROM face_person_assignments a
                        JOIN detected_faces f ON f.id=a.face_id AND f.is_archived=0
                        JOIN metadata_edits m ON m.kind='face-state' AND m.field='state'
                          AND m.entity_id=a.face_id AND m.server_version>0
                        WHERE a.face_id=json_extract(body,'$.faceIds[0]') AND a.state='confirmed'
                          AND a.person_id=json_extract(body,'$.personId')
                          AND json_extract(m.value,'$.PersonId')=a.person_id
                          AND json_extract(m.value,'$.ModelVersion')=f.model_version
                          AND json_extract(m.value,'$.State')='confirmed'
                          AND json_extract(m.value,'$.ConflictResolved')=1)
                    THEN 1 ELSE 0 END AS matched
                FROM history
            )
            SELECT count(*),count(*) FILTER (WHERE matched=1),
                count(*) FILTER (WHERE matched=1 AND NOT EXISTS (
                    SELECT 1 FROM face_person_rejections x WHERE x.face_id=matches.face AND x.person_id=matches.suggestion)),
                (SELECT count(*) FROM face_classification_outbox WHERE state='archived-duplicate')
            FROM matches
            """);
        using var row = command.ExecuteReader();
        row.Read();
        return new(row.GetInt32(0), row.GetInt32(1), row.GetInt32(2)) { ArchivedDuplicates = row.GetInt32(3) };
    }

    // Only retire a duplicate after the original success receipt, current
    // assignment and both server winners agree in the same mirror epoch.
    public int ArchiveDuplicateFaceReviews(IReadOnlyList<MetadataEdit> winners)
    {
        using var probe = Command("SELECT 1 FROM face_classification_outbox WHERE state='review' AND route='classify' LIMIT 1");
        if (probe.ExecuteScalar() is null) return 0;
        var remote = winners.Where(e => e.ServerVersion > 0 && e.Kind is "face-state" or "face-rejection")
            .Select(e => (e.OperationId, e.ServerVersion)).ToHashSet();
        using var transaction = BeginTransaction();
        using var query = Command("""
            WITH candidates AS (
                SELECT q.operation_id AS duplicate_id, q.epoch, m.entity_id AS face,
                       m.operation_id AS original_edit, m.server_version AS original_version,
                       f.model_version AS model, a.person_id AS target, p.id AS suggestion,
                       n.operation_id AS rejection_edit, n.server_version AS rejection_version, n.value AS rejection_value,
                       x.face_id AS rejected, s.operation_id AS original_id
                FROM face_classification_outbox q
                JOIN face_classification_outbox s ON s.state='saved' AND s.route=q.route
                    AND s.epoch=q.epoch AND s.payload=q.payload AND s.seq<q.seq AND s.changed=1
                JOIN face_classification_receipts r ON r.operation_id=s.operation_id
                    AND r.epoch=s.epoch AND r.device_id='client-mirror'
                JOIN mirror_checkpoint c ON c.epoch=q.epoch
                JOIN detected_faces f ON f.id=json_extract(q.payload,'$.faceIds[0]') AND f.is_archived=0
                JOIN face_person_assignments a ON a.face_id=f.id AND a.state='confirmed'
                    AND a.person_id=json_extract(q.payload,'$.personId')
                    AND a.person_id=json_extract(q.payload,'$.expectedManualPersonId')
                JOIN people p ON p.id=json_extract(q.payload,'$.expectedSuggestedPersonId') AND p.id<>a.person_id
                JOIN metadata_edits m ON m.kind='face-state' AND m.entity_id=f.id AND m.field='state'
                    AND m.server_version>0 AND json_extract(m.value,'$.ConflictResolved')=1
                    AND json_extract(m.value,'$.PersonId')=a.person_id AND json_extract(m.value,'$.State')='confirmed'
                    AND json_extract(m.value,'$.ModelVersion')=f.model_version
                LEFT JOIN metadata_edits n ON n.kind='face-rejection' AND n.entity_id=f.id AND n.field=CAST(p.id AS TEXT)
                LEFT JOIN face_person_rejections x ON x.face_id=f.id AND x.person_id=p.id
                WHERE q.state='review' AND q.route='classify' AND q.attempted=1
                  AND json_extract(q.payload,'$.action')='resolve_conflict' AND json_array_length(q.payload,'$.faceIds')=1
                  AND json_extract(r.response,'$.Changed')=1
                  AND EXISTS (SELECT 1 FROM json_each(r.response,'$.Edits') e
                      WHERE json_extract(e.value,'$.Kind')='face-state' AND json_extract(e.value,'$.EntityId')=f.id
                        AND json_extract(e.value,'$.OperationId')=m.operation_id
                        AND json_extract(e.value,'$.ServerVersion')=m.server_version AND json_extract(e.value,'$.Value')=m.value)
                  AND NOT EXISTS (SELECT 1 FROM metadata_edit_conflicts k WHERE k.state='pending'
                      AND k.kind IN ('face-state','face-rejection') AND k.entity_id=f.id)
                  AND NOT EXISTS (SELECT 1 FROM face_classification_receipts d WHERE d.epoch=q.epoch AND d.operation_id=q.operation_id)
                  AND (SELECT action FROM face_corrections WHERE face_id=f.id
                       AND action IN ('model_conflict_resolved','model_conflict_reopened') ORDER BY id DESC LIMIT 1)='model_conflict_resolved'
            )
            SELECT duplicate_id, original_edit, original_version, rejection_edit, rejection_version
            FROM candidates WHERE rejected IS NOT NULL AND rejection_version>0
              AND json_extract(rejection_value,'$.Rejected')=1
              AND json_extract(rejection_value,'$.ModelVersion')=model
            """);
        query.Transaction = transaction;
        var ids = new HashSet<string>();
        using (var rows = query.ExecuteReader())
            while (rows.Read())
                if (remote.Contains((rows.GetString(1), rows.GetInt64(2))) &&
                    remote.Contains((rows.GetString(3), rows.GetInt64(4))))
                    ids.Add(rows.GetString(0));
        using var archive = Command("""
            UPDATE face_classification_outbox SET state='archived-duplicate'
            WHERE state='review' AND operation_id IN (SELECT value FROM json_each($ids))
            """);
        archive.Transaction = transaction;
        archive.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        var count = archive.ExecuteNonQuery();
        transaction.Commit();
        return count;
    }

    public (int Pending, int Review) GetFaceClassificationQueueCounts()
        => GetManualOperationQueueCounts(catalog: false);

    public (int Pending, int Review) GetManualCatalogQueueCounts()
        => GetManualOperationQueueCounts(catalog: true);

    private (int Pending, int Review) GetManualOperationQueueCounts(bool catalog)
    {
        var staged = catalog || _isInMemory ? 0 : FaceJournal.Read().Count;
        using var command = Command("""
            SELECT count(*) FILTER (WHERE state IN ('pending','received')),count(*) FILTER (WHERE state='review')
            FROM face_classification_outbox
            WHERE (route='catalog-edit')=$catalog
            """);
        command.Parameters.AddWithValue("$catalog", catalog);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0) + staged, reader.GetInt32(1));
    }

    public void ApplyManualCatalogReceipt(FaceClassificationChangeResult receipt)
    {
        using var transaction = BeginTransaction();
        foreach (var tag in receipt.Tags ?? [])
        {
            CheckIdentity("SELECT id,name FROM tags WHERE id=$id OR name=$name", tag.Id, tag.Name);
            UpsertMirroredTag(tag, transaction);
        }
        foreach (var album in receipt.Albums ?? [])
        {
            ClearLegacyDerivedAlbumConflict(album, transaction);
            CheckIdentity("SELECT id,name FROM albums WHERE id=$id OR name=$name", album.Id, album.Name);
            UpsertMirroredAlbum(album, transaction);
        }
        MergeMetadataEditsInTransaction(receipt.Edits, transaction, applyOnlyChangedFields: true);
        transaction.Commit();

        void CheckIdentity(string sql, long id, string name)
        {
            using var command = Command(sql);
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$name", name);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (reader.GetInt64(0) != id || reader.GetString(1) != name)
                    throw new InvalidOperationException("catalog_mirror_identity_conflict");
        }
    }

    public void UpsertAccountMirrorAlbums(IEnumerable<Album> albums)
    {
        using var transaction = BeginTransaction();
        foreach (var album in albums)
        {
            ClearLegacyDerivedAlbumConflict(album, transaction);
            UpsertMirroredAlbum(album, transaction);
        }
        transaction.Commit();
    }

    private void ClearLegacyDerivedAlbumConflict(Album album, SqliteTransaction transaction)
    {
        // Older clients backfilled automatic albums in the account mirror, including
        // unconfirmed add registers. Only discard an entirely derived copy.
        using var find = Command("""
            SELECT a.id FROM albums a JOIN tags t ON t.name=a.name
            WHERE (a.id=$id OR a.name=$name) AND (a.id<>$id OR a.name<>$name)
              AND a.description=$marker AND a.creator_id IS NULL
              AND EXISTS (SELECT 1 FROM metadata_edits e WHERE e.kind='album-link' AND e.entity_id=a.id)
              AND NOT EXISTS (
                  SELECT 1 FROM metadata_edits e WHERE e.kind='album-link' AND e.entity_id=a.id
                  AND (e.server_version<>0 OR e.base_version<>0 OR e.value<>'1'
                       OR NOT EXISTS (SELECT 1 FROM image_tags it WHERE it.tag_id=t.id AND CAST(it.image_id AS TEXT)=e.field)))
              AND NOT EXISTS (
                  SELECT 1 FROM album_images ai WHERE ai.album_id=a.id
                  AND NOT EXISTS (SELECT 1 FROM metadata_edits e WHERE e.kind='album-link'
                                  AND e.entity_id=a.id AND e.field=CAST(ai.image_id AS TEXT)))
            """);
        find.Transaction = transaction;
        find.Parameters.AddWithValue("$id", album.Id);
        find.Parameters.AddWithValue("$name", album.Name);
        find.Parameters.AddWithValue("$marker", SemanticEngine.TagAlbumDescription);
        var ids = new List<long>();
        using (var reader = find.ExecuteReader())
            while (reader.Read()) ids.Add(reader.GetInt64(0));
        using var remove = Command("""
            DELETE FROM metadata_edits WHERE kind='album-link' AND entity_id IN (SELECT value FROM json_each($ids));
            DELETE FROM albums WHERE id IN (SELECT value FROM json_each($ids));
            """);
        remove.Transaction = transaction;
        remove.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        remove.ExecuteNonQuery();
    }
}
