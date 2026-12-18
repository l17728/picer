using Microsoft.Data.Sqlite;

namespace Picer.Core.People;

public sealed partial class PeopleService
{
    // The existing correction ledger follows a face through image ownership changes.
    internal const string ConflictDetected = "model_conflict_detected";
    internal const string ConflictResolved = "model_conflict_resolved";
    internal const string ConflictReopened = "model_conflict_reopened";

    public void RecordAssignmentConflicts(IReadOnlyList<(long Face, long Manual, long Suggested)> conflicts, string? expectedEpoch)
    {
        if (conflicts.Count == 0) return;
        using var transaction = database.BeginTransaction();
        VerifyFaceMutationEpoch(expectedEpoch, transaction);
        using var command = database.Command("""
            INSERT INTO face_corrections(face_id,old_person_id,new_person_id,action,created_utc)
            SELECT a.face_id,a.person_id,$suggested,'model_conflict_detected',$now
            FROM face_person_assignments a JOIN people p ON p.id=$suggested
            WHERE a.face_id=$face AND a.state='confirmed' AND a.person_id=$manual AND a.person_id<>p.id
              AND COALESCE((SELECT action FROM face_corrections WHERE face_id=a.face_id
                  AND action IN ('model_conflict_resolved','model_conflict_reopened') ORDER BY id DESC LIMIT 1),'')<>'model_conflict_resolved'
              AND COALESCE((SELECT new_person_id FROM face_corrections WHERE face_id=a.face_id
                  AND action='model_conflict_detected' AND old_person_id=a.person_id AND created_utc>=a.updated_utc
                  ORDER BY id DESC LIMIT 1),0)<>p.id;
            """);
        command.Transaction = transaction;
        var face = command.Parameters.Add("$face", SqliteType.Integer);
        var manual = command.Parameters.Add("$manual", SqliteType.Integer);
        var suggested = command.Parameters.Add("$suggested", SqliteType.Integer);
        command.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
        foreach (var conflict in conflicts)
        {
            face.Value = conflict.Face;
            manual.Value = conflict.Manual;
            suggested.Value = conflict.Suggested;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private void ResolveAssignmentConflict(FaceClassificationChange change, SqliteTransaction transaction)
    {
        var faceId = change.FaceIds[0];
        using var current = ClassificationCommand("""
            SELECT a.person_id,c.new_person_id FROM face_person_assignments a
            JOIN face_corrections c ON c.id=(SELECT id FROM face_corrections WHERE face_id=$face
                AND action='model_conflict_detected' AND old_person_id=a.person_id AND created_utc>=a.updated_utc
                ORDER BY id DESC LIMIT 1)
            JOIN people p ON p.id=c.new_person_id
            WHERE a.face_id=$face AND a.state='confirmed'
            """, faceId, transaction);
        using (var row = current.ExecuteReader())
            if (!row.Read() || row.GetInt64(0) != change.ExpectedManualPersonId || row.GetInt64(1) != change.ExpectedSuggestedPersonId
                || (change.PersonId != row.GetInt64(0) && change.PersonId != row.GetInt64(1))
                || database.IsFaceConflictResolved(faceId, transaction))
                throw new InvalidOperationException("face_assignment_conflict_changed");
        MoveFacesCore([faceId], change.PersonId!.Value, transaction);
        if (change.PersonId == change.ExpectedManualPersonId)
        {
            // Keeping the manual assignment rejects the conflicting model suggestion,
            // while moving to the suggested person already rejects the old assignment.
            var rejectedPersonId = change.ExpectedSuggestedPersonId!.Value;
            using var reject = ClassificationCommand("""
                INSERT OR IGNORE INTO face_person_rejections(face_id, person_id, created_utc)
                VALUES($face, $person, $now)
                """, faceId, transaction);
            reject.Parameters.AddWithValue("$person", rejectedPersonId);
            reject.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
            if (reject.ExecuteNonQuery() > 0)
                database.RecordFacePersonRejection(faceId, rejectedPersonId, true, transaction);
        }
        database.SetFaceConflictResolved(faceId, true, transaction);
        database.RecordFaceManualState(faceId, transaction);
    }
}
