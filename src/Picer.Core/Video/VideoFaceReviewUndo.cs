using System.Text.Json;
using Microsoft.Data.Sqlite;
using Picer.Core.Data;

namespace Picer.Core.Video;

public sealed record VideoFaceReviewState(long FaceId, string ModelVersion, long? AssignedPersonId, string? AssignmentState,
    long? SuggestedPersonId, double? Confidence, string UpdatedUtc, string RejectedPeople);

public sealed record VideoFaceReviewUndo(VideoFaceReviewState[] Before, VideoFaceReviewState[] After);
public sealed record VideoReviewHistoryResult(bool NeedsReview, long[] FaceIds);

public sealed partial class VideoFaceTimelineService
{
    public VideoFaceReviewUndo ApplyReversibleReviewBatch(IReadOnlyList<VideoFaceReviewChange> changes, long? videoId = null)
    {
        using var transaction = database.BeginTransaction();
        var ids = changes.Select(change => change.FaceId).Distinct().ToArray();
        var before = ReadReviewStates(database, ids, transaction);
        ApplyReviewBatch(changes, transaction);
        var after = ReadReviewStates(database, ids, transaction);
        var receipt = new VideoFaceReviewUndo(before, after);
        if (videoId is long referenceId) SaveReviewHistory(referenceId, receipt, transaction);
        transaction.Commit();
        return receipt;
    }

    public VideoFaceReviewState[] UndoReviewBatch(VideoFaceReviewUndo receipt)
    {
        using var transaction = database.BeginTransaction();
        UndoReviewBatch(database, receipt, transaction);
        var restored = ReadReviewStates(database, receipt.Before.Select(face => face.FaceId), transaction);
        transaction.Commit();
        return restored;
    }

    public VideoReviewHistoryResult? UndoLatestSavedReview(long videoId)
    {
        using var transaction = database.BeginTransaction();
        var history = new List<(string Id, VideoFaceReviewUndo Receipt)>();
        using (var read = HistoryCommand("""
            SELECT operation_id,payload FROM face_classification_outbox
            WHERE epoch=$epoch AND route=$route AND state='saved' ORDER BY seq DESC
            """, videoId, transaction))
        using (var reader = read.ExecuteReader())
            while (reader.Read())
                history.Add((reader.GetString(0), JsonSerializer.Deserialize<VideoFaceReviewUndo>(reader.GetString(1))!));
        if (history.Count == 0) return null;
        var latest = history[0];
        var ids = latest.Receipt.Before.Select(face => face.FaceId).ToArray();
        try { UndoReviewBatch(database, latest.Receipt, transaction); }
        catch (InvalidOperationException exception) when (exception.Message == "video_face_review_undo_conflict")
        {
            ConsumeReviewHistory(latest.Id, transaction);
            transaction.Commit();
            return new(true, ids);
        }

        var restored = ReadReviewStates(database, ids, transaction).ToDictionary(face => face.FaceId);
        var transitions = latest.Receipt.Before.Where(face => (restored[face.FaceId] with { UpdatedUtc = face.UpdatedUtc }) == face)
            .ToDictionary(face => face.FaceId);
        foreach (var previous in history.Skip(1))
        {
            if (transitions.Count == 0) break;
            var changed = false;
            for (var i = 0; i < previous.Receipt.After.Length; i++)
            {
                var expected = previous.Receipt.After[i];
                if (!transitions.Remove(expected.FaceId, out var before) || before != expected) continue;
                previous.Receipt.After[i] = restored[expected.FaceId];
                changed = true;
            }
            if (!changed) continue;
            using var update = database.Command("UPDATE face_classification_outbox SET payload=$payload WHERE operation_id=$id");
            update.Transaction = transaction;
            update.Parameters.AddWithValue("$id", previous.Id);
            update.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(previous.Receipt));
            update.ExecuteNonQuery();
        }
        ConsumeReviewHistory(latest.Id, transaction);
        transaction.Commit();
        return new(false, ids);
    }

    public void EndSavedReviewHistory(long videoId)
    {
        using var transaction = database.BeginTransaction();
        using var clear = HistoryCommand("""
            UPDATE face_classification_outbox SET state='canceled'
            WHERE epoch=$epoch AND route=$route AND state='saved'
            """, videoId, transaction);
        clear.ExecuteNonQuery();
        transaction.Commit();
    }

    private void SaveReviewHistory(long videoId, VideoFaceReviewUndo receipt, SqliteTransaction transaction)
    {
        using var save = HistoryCommand("""
            INSERT INTO face_classification_outbox(operation_id,epoch,route,payload,state)
            VALUES($id,$epoch,$route,$payload,'saved')
            """, videoId, transaction);
        save.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        save.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(receipt));
        save.ExecuteNonQuery();
    }

    private SqliteCommand HistoryCommand(string sql, long videoId, SqliteTransaction transaction)
    {
        using var checkpoint = database.Command("SELECT epoch FROM mirror_checkpoint WHERE id=1");
        checkpoint.Transaction = transaction;
        var command = database.Command(sql);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$epoch", checkpoint.ExecuteScalar() as string ?? "");
        command.Parameters.AddWithValue("$route", FormattableString.Invariant($"video-review-history:{videoId}"));
        return command;
    }

    private void ConsumeReviewHistory(string id, SqliteTransaction transaction)
    {
        using var command = database.Command("UPDATE face_classification_outbox SET state='canceled' WHERE operation_id=$id");
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public static void UndoReviewBatch(Picer.Core.Data.PicerDatabase database, VideoFaceReviewUndo receipt, SqliteTransaction transaction)
    {
        if (receipt.After.Any(after => ReadReviewState(database, after.FaceId, transaction) != after))
            throw new InvalidOperationException("video_face_review_undo_conflict");
        for (var index = 0; index < receipt.Before.Length; index++)
        {
            var before = receipt.Before[index];
            var after = receipt.After[index];
            RestoreReviewState(database, before, after, transaction);
        }
    }

    public static VideoFaceReviewState[] ReadReviewStates(PicerDatabase database,
        IEnumerable<long> faceIds, SqliteTransaction transaction)
        => faceIds.Select(id => ReadReviewState(database, id, transaction)).ToArray();

    private static VideoFaceReviewState ReadReviewState(Picer.Core.Data.PicerDatabase database, long faceId, SqliteTransaction transaction)
    {
        using var command = database.Command("""
            SELECT face.model_version, face.assigned_person_id, face.assignment_state, face.suggested_person_id,
                face.match_confidence, COALESCE(face.updated_utc, face.created_utc),
                (SELECT json_group_array(person_id) FROM
                    (SELECT person_id FROM video_face_person_rejections WHERE video_face_id=$face ORDER BY person_id))
            FROM video_detected_faces face
            WHERE face.id=$face AND EXISTS(SELECT 1 FROM video_effective_faces owned WHERE owned.id=face.id)
            """);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$face", faceId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("video_face_review_undo_conflict");
        return new(faceId, reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.IsDBNull(4) ? null : reader.GetDouble(4), reader.GetString(5), reader.GetString(6));
    }

    private static void RestoreReviewState(Picer.Core.Data.PicerDatabase database, VideoFaceReviewState before, VideoFaceReviewState after, SqliteTransaction transaction)
    {
        using var update = database.Command("""
            UPDATE video_detected_faces
            SET assigned_person_id=$person, assignment_state=$state, suggested_person_id=$suggestion,
                match_confidence=$confidence, updated_utc=$utc
            WHERE id=$face
            """);
        update.Transaction = transaction;
        update.Parameters.AddWithValue("$face", before.FaceId);
        update.Parameters.AddWithValue("$person", (object?)before.AssignedPersonId ?? DBNull.Value);
        update.Parameters.AddWithValue("$state", (object?)before.AssignmentState ?? DBNull.Value);
        update.Parameters.AddWithValue("$suggestion", (object?)before.SuggestedPersonId ?? DBNull.Value);
        update.Parameters.AddWithValue("$confidence", (object?)before.Confidence ?? DBNull.Value);
        update.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
        update.ExecuteNonQuery();
        if (before.AssignedPersonId != after.AssignedPersonId || before.AssignmentState != after.AssignmentState)
            database.RecordVideoFaceManualState(before.FaceId, transaction);

        var previous = JsonSerializer.Deserialize<long[]>(before.RejectedPeople)!;
        var current = JsonSerializer.Deserialize<long[]>(after.RejectedPeople)!;
        foreach (var person in previous.Except(current)) RestoreRejection(database, before.FaceId, person, true, transaction);
        foreach (var person in current.Except(previous)) RestoreRejection(database, before.FaceId, person, false, transaction);
    }

    private static void RestoreRejection(Picer.Core.Data.PicerDatabase database, long faceId, long personId, bool rejected, SqliteTransaction transaction)
    {
        using var command = database.Command(rejected
            ? "INSERT INTO video_face_person_rejections(video_face_id,person_id,created_utc) VALUES($face,$person,$utc)"
            : "DELETE FROM video_face_person_rejections WHERE video_face_id=$face AND person_id=$person");
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$face", faceId);
        command.Parameters.AddWithValue("$person", personId);
        if (rejected) command.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
        database.RecordVideoFacePersonRejection(faceId, personId, rejected, transaction);
    }
}
