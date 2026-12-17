using Microsoft.Data.Sqlite;
using Picer.Core.Data;
using System.Text.Json.Serialization;

namespace Picer.Core.People;

public sealed record FaceClassificationChange(long[] FaceIds, string Action, long? PersonId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ExpectedManualPersonId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ExpectedSuggestedPersonId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NewPersonName = null);
public sealed record FaceClassificationState(long FaceId, string ModelVersion, string Rows, long Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ConflictResolved = false);
public sealed record FaceClassificationUndo(FaceClassificationState[] Before, FaceClassificationState[] After, int Changed);
public sealed record FaceClassificationUndoRequest(string Token);
public sealed record VideoNamingUndoRequest(string Token, long[] FaceIds);
public sealed record FaceClassificationChangeResult(int Changed, string? UndoToken, IReadOnlyList<MetadataEdit> Edits)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Picer.Core.Search.Tag>? Tags { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Picer.Core.Search.Album>? Albums { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PersonRecord? Person { get; init; }
}

public sealed partial class PeopleService
{
    public FaceClassificationUndo ConfirmNewPersonWithUndo(FaceClassificationChange change, string epoch,
        string operationId, SqliteTransaction transaction, out Picer.Core.Gateway.FacePersonNamingResult naming)
    {
        if (change.FaceIds is not { Length: > 0 and <= 5000 } || change.FaceIds.Any(id => id <= 0))
            throw new ArgumentException("invalid_face_person_naming");
        var ids = change.FaceIds.Distinct().ToArray();
        var before = ids.Select(id => ReadClassificationState(id, transaction)).ToArray();
        naming = database.ConfirmNewPerson(new(change.NewPersonName ?? "", ids), epoch, transaction, operationId);
        foreach (var id in ids)
            RecordTrainingAction(new(id, naming.Person.Id, "create_person", DateTime.UtcNow), transaction);
        return new(before, ids.Select(id => ReadClassificationState(id, transaction)).ToArray(), ids.Length);
    }

    public FaceClassificationUndo ApplyClassificationChange(FaceClassificationChange change)
    {
        using var transaction = database.BeginTransaction();
        var result = ApplyClassificationChange(change, transaction);
        transaction.Commit();
        return result;
    }

    public FaceClassificationUndo ApplyClassificationChange(FaceClassificationChange change, SqliteTransaction transaction)
    {
        if (change.FaceIds is not { Length: > 0 and <= 5000 } || change.FaceIds.Any(id => id <= 0)
            || change.Action is not ("ignore" or "move" or "unassign" or "resolve_conflict" or "reject")
            || (change.Action is "move" or "resolve_conflict" or "reject") != (change.PersonId is > 0)
            || change.Action == "resolve_conflict" && (change.FaceIds.Length != 1
                || change.ExpectedManualPersonId is not > 0 || change.ExpectedSuggestedPersonId is not > 0))
            throw new ArgumentException("face_classification_change_invalid");

        var ids = change.FaceIds.Distinct().ToArray();
        var before = ids.Select(id => ReadClassificationState(id, transaction)).ToArray();
        int changed;
        switch (change.Action)
        {
            case "resolve_conflict":
                ResolveAssignmentConflict(change, transaction);
                changed = 1;
                break;
            case "ignore":
                changed = IgnoreFacesCore(ids, transaction).Changed;
                break;
            case "move":
                changed = MoveFacesCore(ids, change.PersonId!.Value, transaction).Changed;
                break;
            case "reject":
                changed = 0;
                foreach (var id in ids)
                {
                    if (!MarkNotThisPersonCore(id, change.PersonId!.Value, transaction, suggestionOnly: true)) continue;
                    changed++;
                    RecordTrainingAction(new(id, change.PersonId, "reject", DateTime.UtcNow), transaction);
                }
                break;
            default:
                foreach (var id in ids) MoveFaceToUnassignedCore(id, transaction);
                changed = ids.Length;
                break;
        }
        if (change.Action is "move" or "ignore" or "resolve_conflict")
        {
            var action = change.Action == "ignore" ? "ignore" : "assign";
            foreach (var id in ids)
                RecordTrainingAction(new(id, change.PersonId, action, DateTime.UtcNow), transaction);
        }
        return new(before, ids.Select(id => ReadClassificationState(id, transaction)).ToArray(), changed);
    }

    public FaceClassificationState[] UndoClassificationChange(FaceClassificationUndo receipt)
    {
        using var transaction = database.BeginTransaction();
        UndoClassificationChange(receipt, transaction);
        var restored = receipt.Before.Select(face => ReadClassificationState(face.FaceId, transaction)).ToArray();
        transaction.Commit();
        return restored;
    }

    public void UndoClassificationChange(FaceClassificationUndo receipt, SqliteTransaction transaction)
    {
        var afterByFace = receipt.After.ToDictionary(state => state.FaceId);
        foreach (var expected in receipt.After)
        {
            if (ReadClassificationState(expected.FaceId, transaction) != expected)
                throw new InvalidOperationException("face_classification_undo_conflict");
        }
        foreach (var before in receipt.Before)
        {
            using var restore = ClassificationCommand("""
                DELETE FROM face_person_assignments WHERE face_id=$face;
                DELETE FROM face_review_states WHERE face_id=$face;
                DELETE FROM face_candidate_members WHERE face_id=$face;
                DELETE FROM face_person_rejections WHERE face_id=$face;
                INSERT INTO face_person_assignments(face_id,person_id,state,confidence,assigned_by,updated_utc)
                SELECT $face,json_extract(value,'$[0]'),json_extract(value,'$[1]'),json_extract(value,'$[2]'),
                    json_extract(value,'$[3]'),json_extract(value,'$[4]') FROM json_each($rows,'$.assignment');
                INSERT INTO face_review_states(face_id,state,updated_utc)
                SELECT $face,json_extract(value,'$[0]'),json_extract(value,'$[1]') FROM json_each($rows,'$.review');
                INSERT INTO face_candidate_members(face_id,cluster_id,similarity)
                SELECT $face,json_extract(value,'$[0]'),json_extract(value,'$[1]') FROM json_each($rows,'$.candidate');
                INSERT INTO face_person_rejections(face_id,person_id,created_utc)
                SELECT $face,json_extract(value,'$[0]'),json_extract(value,'$[1]') FROM json_each($rows,'$.rejections');
                """, before.FaceId, transaction);
            restore.Parameters.AddWithValue("$rows", before.Rows);
            restore.ExecuteNonQuery();

            var after = afterByFace[before.FaceId];
            using var changed = ClassificationCommand("""
                WITH old_rejections AS (SELECT json_extract(value,'$[0]') person_id FROM json_each($before,'$.rejections')),
                     new_rejections AS (SELECT json_extract(value,'$[0]') person_id FROM json_each($after,'$.rejections'))
                SELECT person_id,1 FROM old_rejections WHERE person_id NOT IN (SELECT person_id FROM new_rejections)
                UNION ALL
                SELECT person_id,0 FROM new_rejections WHERE person_id NOT IN (SELECT person_id FROM old_rejections)
                """, before.FaceId, transaction);
            changed.Parameters.AddWithValue("$before", before.Rows);
            changed.Parameters.AddWithValue("$after", after.Rows);
            var rejections = new List<(long Person, bool Rejected)>();
            using (var reader = changed.ExecuteReader())
                while (reader.Read()) rejections.Add((reader.GetInt64(0), reader.GetBoolean(1)));
            foreach (var rejection in rejections)
                database.RecordFacePersonRejection(before.FaceId, rejection.Person, rejection.Rejected, transaction);
            database.SetFaceConflictResolved(before.FaceId, before.ConflictResolved, transaction);
            InsertCorrection(before.FaceId, null, null, "undo_classification", transaction);
            RecordTrainingAction(new(before.FaceId, null, "undo_classification", DateTime.UtcNow), transaction);
        }
    }

    private FaceClassificationState ReadClassificationState(long faceId, SqliteTransaction transaction)
    {
        using var command = ClassificationCommand("""
            SELECT model_version, json_object(
                'assignment',(SELECT json_group_array(json_array(person_id,state,confidence,assigned_by,updated_utc))
                    FROM face_person_assignments WHERE face_id=$face),
                'review',(SELECT json_group_array(json_array(state,updated_utc))
                    FROM face_review_states WHERE face_id=$face),
                'candidate',(SELECT json_group_array(json_array(cluster_id,similarity))
                    FROM face_candidate_members WHERE face_id=$face),
                'rejections',(SELECT json_group_array(json_array(person_id,created_utc))
                    FROM (SELECT person_id,created_utc FROM face_person_rejections WHERE face_id=$face ORDER BY person_id))
            ), COALESCE((SELECT MAX(id) FROM face_corrections WHERE face_id=$face AND action<>'model_conflict_detected'),0)
            FROM detected_faces WHERE id=$face
            """, faceId, transaction);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("face_classification_missing");
        var state = new FaceClassificationState(faceId, reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
        reader.Close();
        return state with { ConflictResolved = database.IsFaceConflictResolved(faceId, transaction) };
    }

    private SqliteCommand ClassificationCommand(string sql, long faceId, SqliteTransaction transaction)
    {
        var command = database.Command(sql);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$face", faceId);
        return command;
    }
}
