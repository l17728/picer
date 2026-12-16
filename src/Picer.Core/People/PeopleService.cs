using Picer.Core.Data;

using Microsoft.Data.Sqlite;

namespace Picer.Core.People;

public sealed record PersonRecord(long Id, string DisplayName, string Description, IReadOnlyList<string> Aliases);
public sealed record PersonSummary(long Id, string DisplayName, int ConfirmedFaceCount, int PhotoCount);
public sealed record FaceMoveResult(int Requested, int Changed, int AlreadyAssigned);
public sealed record ConfirmedVideoFaceEmbedding(long VideoFaceId, long PersonId, string ModelVersion, float[] Embedding);
public sealed record FaceIgnoreResult(int Requested, int Changed, int AlreadyIgnored);
public sealed record PersonQueryMention(PersonRecord Person, string MatchedName, string RemainingQuery);

/// <summary>
/// Stores user-confirmed identities separately from clustering suggestions.
/// User assignments and rejections always take precedence over later model runs.
/// </summary>
public sealed partial class PeopleService(PicerDatabase database)
{
    public void RecordTrainingAction(FaceUserActionEvent action)
        => RecordTrainingAction(action, null);

    private void RecordTrainingAction(FaceUserActionEvent action, SqliteTransaction? transaction)
    {
        using var command = database.Command("""
            INSERT INTO face_user_action_events(face_id, person_id, action, occurred_utc, source, correlation_id)
            VALUES($face,$person,$action,$time,$source,$correlation)
            """);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$face", action.FaceId);
        command.Parameters.AddWithValue("$person", (object?)action.PersonId ?? DBNull.Value);
        command.Parameters.AddWithValue("$action", action.Action);
        command.Parameters.AddWithValue("$time", action.OccurredUtc.ToString("o"));
        command.Parameters.AddWithValue("$source", action.Source);
        command.Parameters.AddWithValue("$correlation", (object?)action.CorrelationId ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<FaceUserActionEvent> GetTrainingActions(long faceId)
    {
        using var command = database.Command("SELECT face_id,person_id,action,occurred_utc,source,correlation_id FROM face_user_action_events WHERE face_id=$face ORDER BY occurred_utc");
        command.Parameters.AddWithValue("$face", faceId);
        using var reader = command.ExecuteReader();
        var result = new List<FaceUserActionEvent>();
        while (reader.Read()) result.Add(new FaceUserActionEvent(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetString(2), DateTime.Parse(reader.GetString(3)), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return result;
    }

    public IReadOnlyList<string> GetConfirmedPersonNamesForImage(long imageId)
    {
        using var command = database.Command("""
            SELECT DISTINCT p.display_name
            FROM detected_faces f
            JOIN face_person_assignments a ON a.face_id=f.id AND a.state='confirmed'
            JOIN people p ON p.id=a.person_id
            WHERE f.image_id=$image
            ORDER BY p.display_name COLLATE NOCASE
            """);
        command.Parameters.AddWithValue("$image", imageId);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    public IReadOnlyList<string> GetConfirmedPersonNamesForVideo(long videoId)
    {
        using var command = database.Command("""
            SELECT DISTINCT p.display_name
            FROM video_effective_faces f
            JOIN people p ON p.id=f.assigned_person_id
            WHERE f.reference_id=$video AND f.assignment_state='confirmed'
            ORDER BY p.display_name COLLATE NOCASE
            """);
        command.Parameters.AddWithValue("$video", videoId);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    public PersonRecord Create(string displayName, IEnumerable<string>? aliases = null)
    {
        displayName = NormalizeName(displayName);
        EnsureDisplayNameAvailable(displayName);
        using var transaction = database.BeginTransaction();
        using var insert = database.Command("""
            INSERT INTO people(display_name, created_utc, updated_utc)
            VALUES ($name, $now, $now); SELECT last_insert_rowid();
            """);
        insert.Transaction = transaction;
        insert.Parameters.AddWithValue("$name", displayName);
        insert.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
        var id = (long)insert.ExecuteScalar()!;
        AddAliasCore(id, displayName, transaction);
        foreach (var alias in aliases ?? [])
            AddAliasCore(id, NormalizeName(alias), transaction);
        transaction.Commit();
        return Get(id)!;
    }

    public PersonRecord CreateAndAssignFaces(string displayName, IEnumerable<long> faceIds)
    {
        displayName = NormalizeName(displayName);
        EnsureDisplayNameAvailable(displayName);
        var ids = faceIds.Distinct().ToArray();
        using var transaction = database.BeginTransaction();
        var personId = CreateAndAssignFaces(displayName, ids, transaction);
        transaction.Commit();
        return Get(personId)!;
    }

    internal long CreateAndAssignFaces(string displayName, IReadOnlyList<long> ids, SqliteTransaction transaction)
    {
        var personId = CreatePersonCore(displayName, transaction);
        foreach (var faceId in ids)
        {
            EnsureFaceExists(faceId, transaction);
            using var old = database.Command("SELECT person_id FROM face_person_assignments WHERE face_id=$face");
            old.Transaction = transaction;
            old.Parameters.AddWithValue("$face", faceId);
            var previous = old.ExecuteScalar();
            var oldPersonId = previous is null ? (long?)null : Convert.ToInt64(previous);
            AssignCore(faceId, personId, "confirmed", "user", null, transaction);
            if (oldPersonId is not null && oldPersonId != personId)
            {
                using var reject = database.Command("""
                    INSERT OR IGNORE INTO face_person_rejections(face_id, person_id, created_utc)
                    VALUES($face, $person, $now)
                    """);
                reject.Transaction = transaction;
                reject.Parameters.AddWithValue("$face", faceId);
                reject.Parameters.AddWithValue("$person", oldPersonId.Value);
                reject.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
                reject.ExecuteNonQuery();
            }
            InsertCorrection(faceId, oldPersonId, personId, "create_and_move", transaction);
        }
        return personId;
    }

    public PersonRecord CreateAndAssignVideoFaces(string displayName, IReadOnlyList<long> ids)
    {
        using var transaction = database.BeginTransaction();
        var personId = CreateAndAssignVideoFaces(displayName, ids, transaction);
        transaction.Commit();
        return Get(personId)!;
    }

    internal long CreateAndAssignVideoFaces(string displayName, IReadOnlyList<long> ids, SqliteTransaction transaction)
    {
        if (ids.Count == 0) throw new ArgumentException("video_face_naming_empty", nameof(ids));
        var personId = CreatePersonCore(displayName, transaction);
        foreach (var id in ids.Distinct())
        {
            database.RequireOwnedVideoFace(id, transaction);
            Picer.Core.Video.VideoFaceTimelineService.ConfirmCore(database, id, personId, transaction);
        }
        return personId;
    }

    private long CreatePersonCore(string displayName, SqliteTransaction transaction)
    {
        displayName = NormalizeName(displayName);
        EnsureDisplayNameAvailable(displayName, transaction: transaction);
        using var insert = database.Command("""
            INSERT INTO people(display_name, created_utc, updated_utc)
            VALUES ($name, $now, $now); SELECT last_insert_rowid();
            """);
        insert.Transaction = transaction;
        insert.Parameters.AddWithValue("$name", displayName);
        insert.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
        var personId = (long)insert.ExecuteScalar()!;
        AddAliasCore(personId, displayName, transaction);
        return personId;
    }

    public void Rename(long personId, string displayName)
    {
        displayName = NormalizeName(displayName);
        EnsureDisplayNameAvailable(displayName, personId);
        using var transaction = database.BeginTransaction();
        EnsurePersonExists(personId, transaction);
        using var update = database.Command("UPDATE people SET display_name=$name, updated_utc=$now WHERE id=$id");
        update.Transaction = transaction;
        update.Parameters.AddWithValue("$name", displayName);
        update.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
        update.Parameters.AddWithValue("$id", personId);
        update.ExecuteNonQuery();
        database.RecordMetadataEdit("person", personId, "name", displayName, transaction);
        AddAliasCore(personId, displayName, transaction);
        transaction.Commit();
    }

    public void AddAlias(long personId, string alias)
    {
        using var transaction = database.BeginTransaction();
        EnsurePersonExists(personId, transaction);
        AddAliasCore(personId, NormalizeName(alias), transaction);
        transaction.Commit();
    }

    public void RemoveAlias(long personId, string alias)
    {
        alias = NormalizeName(alias);
        using var transaction = database.BeginTransaction();
        EnsurePersonExists(personId, transaction);
        database.RecordMetadataEdit("person", personId, PicerDatabase.AliasField(alias), string.Empty, transaction);
        database.RemovePersonAliasProjection(personId, PicerDatabase.AliasField(alias), transaction);
        transaction.Commit();
    }

    public void SetDescription(long personId, string? description)
    {
        using var transaction = database.BeginTransaction();
        using var command = database.Command("UPDATE people SET description=$description, updated_utc=$now WHERE id=$id");
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$description", (description ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
        command.Parameters.AddWithValue("$id", personId);
        if (command.ExecuteNonQuery() == 0) throw new InvalidOperationException("人物不存在。");
        database.RecordMetadataEdit("person", personId, "description", (description ?? string.Empty).Trim(), transaction);
        transaction.Commit();
    }

    public void Merge(long sourcePersonId, long targetPersonId)
    {
        if (sourcePersonId == targetPersonId) throw new ArgumentException("不能将人物合并到自己。");
        using var transaction = database.BeginTransaction();
        EnsurePersonExists(sourcePersonId, transaction);
        EnsurePersonExists(targetPersonId, transaction);
        var retirements=database.RecordCatalogRetirement("person",sourcePersonId,transaction);
        var movedFaces=new List<long>();var movedAliases=new List<string>();
        using(var faces=database.Command("SELECT face_id FROM face_person_assignments WHERE person_id=$id AND state='confirmed'"))
        {
            faces.Transaction=transaction;faces.Parameters.AddWithValue("$id",sourcePersonId);
            using var rows=faces.ExecuteReader();while(rows.Read()) movedFaces.Add(rows.GetInt64(0));
        }
        using(var aliases=database.Command("SELECT alias FROM person_aliases WHERE person_id=$id"))
        {
            aliases.Transaction=transaction;aliases.Parameters.AddWithValue("$id",sourcePersonId);
            using var rows=aliases.ExecuteReader();while(rows.Read()) movedAliases.Add(rows.GetString(0));
        }
        using (var description = database.Command("""
            UPDATE people SET description=(
                SELECT description FROM people WHERE id=$source
            ), updated_utc=$now
            WHERE id=$target AND trim(description)='' AND EXISTS(
                SELECT 1 FROM people WHERE id=$source AND trim(description)<>''
            )
            """))
        {
            description.Transaction = transaction;
            description.Parameters.AddWithValue("$source", sourcePersonId);
            description.Parameters.AddWithValue("$target", targetPersonId);
            description.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
            if(description.ExecuteNonQuery()>0)
            {
                using var copied=database.Command("SELECT description FROM people WHERE id=$id");copied.Transaction=transaction;
                copied.Parameters.AddWithValue("$id",targetPersonId);
                database.RecordMetadataEdit("person",targetPersonId,"description",(string)copied.ExecuteScalar()!,transaction);
            }
        }
        using (var corrections = database.Command("""
            INSERT INTO face_corrections(face_id,old_person_id,new_person_id,action,created_utc)
            SELECT face_id,$source,$target,'merge_person',$now FROM face_person_assignments WHERE person_id=$source
            """))
        {
            corrections.Transaction = transaction;
            corrections.Parameters.AddWithValue("$source", sourcePersonId);
            corrections.Parameters.AddWithValue("$target", targetPersonId);
            corrections.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
            corrections.ExecuteNonQuery();
        }
        using (var assignments = database.Command("UPDATE face_person_assignments SET person_id=$target,updated_utc=$now WHERE person_id=$source"))
        {
            assignments.Transaction = transaction;
            assignments.Parameters.AddWithValue("$source", sourcePersonId);
            assignments.Parameters.AddWithValue("$target", targetPersonId);
            assignments.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
            assignments.ExecuteNonQuery();
        }
        var movedVideoFaces=new List<long>();
        using(var affected=database.Command("SELECT DISTINCT id FROM video_effective_faces WHERE assigned_person_id=$source AND assignment_state='confirmed'"))
        {
            affected.Transaction=transaction;affected.Parameters.AddWithValue("$source",sourcePersonId);
            using var rows=affected.ExecuteReader();while(rows.Read()) movedVideoFaces.Add(rows.GetInt64(0));
        }
        using (var videoAssignments = database.Command("""
            UPDATE video_detected_faces SET
                assigned_person_id=CASE WHEN assigned_person_id=$source THEN $target ELSE assigned_person_id END,
                suggested_person_id=CASE WHEN suggested_person_id=$source THEN $target ELSE suggested_person_id END,
                updated_utc=$now
            WHERE assigned_person_id=$source OR suggested_person_id=$source
            """))
        {
            videoAssignments.Transaction = transaction;
            videoAssignments.Parameters.AddWithValue("$source", sourcePersonId);
            videoAssignments.Parameters.AddWithValue("$target", targetPersonId);
            videoAssignments.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
            videoAssignments.ExecuteNonQuery();
        }
        foreach(var face in movedFaces) database.RecordFaceManualState(face,transaction);
        foreach(var face in movedVideoFaces) database.RecordVideoFaceManualState(face,transaction);
        MergeRejections("face_person_rejections", "face_id", sourcePersonId, targetPersonId, transaction);
        var rejectedFaces=new List<long>();
        using(var rejections=database.Command("SELECT face_id FROM face_person_rejections WHERE person_id=$id"))
        {
            rejections.Transaction=transaction;rejections.Parameters.AddWithValue("$id",targetPersonId);
            using var rows=rejections.ExecuteReader();while(rows.Read()) rejectedFaces.Add(rows.GetInt64(0));
        }
        foreach(var face in rejectedFaces)
        {
            using var clear=database.Command("""
                DELETE FROM face_person_rejections WHERE face_id=$face AND person_id=$person
                    AND EXISTS(SELECT 1 FROM face_person_assignments WHERE face_id=$face AND person_id=$person AND state='confirmed')
                """);
            clear.Transaction=transaction;clear.Parameters.AddWithValue("$face",face);clear.Parameters.AddWithValue("$person",targetPersonId);
            database.RecordFacePersonRejection(face,targetPersonId,clear.ExecuteNonQuery()==0,transaction);
        }
        MergeRejections("video_face_person_rejections", "video_face_id", sourcePersonId, targetPersonId, transaction);
        var rejectedVideoFaces=new List<long>();
        using(var rejections=database.Command("SELECT DISTINCT r.video_face_id FROM video_face_person_rejections r JOIN video_effective_faces f ON f.id=r.video_face_id WHERE r.person_id=$person"))
        {
            rejections.Transaction=transaction;rejections.Parameters.AddWithValue("$person",targetPersonId);
            using var rows=rejections.ExecuteReader();while(rows.Read()) rejectedVideoFaces.Add(rows.GetInt64(0));
        }
        foreach(var face in rejectedVideoFaces)
        {
            using var clear=database.Command("DELETE FROM video_face_person_rejections WHERE video_face_id=$face AND person_id=$person AND EXISTS(SELECT 1 FROM video_detected_faces WHERE id=$face AND assigned_person_id=$person AND assignment_state='confirmed')");
            clear.Transaction=transaction;clear.Parameters.AddWithValue("$face",face);clear.Parameters.AddWithValue("$person",targetPersonId);
            database.RecordVideoFacePersonRejection(face,targetPersonId,clear.ExecuteNonQuery()==0,transaction);
        }
        using (var duplicateAliases = database.Command("""
            DELETE FROM person_aliases AS source_alias
            WHERE source_alias.person_id=$source AND EXISTS(
                SELECT 1 FROM person_aliases target_alias
                WHERE target_alias.person_id=$target AND target_alias.alias=source_alias.alias)
            """))
        {
            duplicateAliases.Transaction = transaction;
            duplicateAliases.Parameters.AddWithValue("$source", sourcePersonId);
            duplicateAliases.Parameters.AddWithValue("$target", targetPersonId);
            duplicateAliases.ExecuteNonQuery();
        }
        using (var aliases = database.Command("UPDATE person_aliases SET person_id=$target WHERE person_id=$source"))
        {
            aliases.Transaction = transaction;
            aliases.Parameters.AddWithValue("$source", sourcePersonId);
            aliases.Parameters.AddWithValue("$target", targetPersonId);
            aliases.ExecuteNonQuery();
        }
        foreach(var alias in movedAliases)
            database.RecordMetadataEdit("person",targetPersonId,PicerDatabase.AliasField(alias),alias,transaction);
        using (var remove = database.Command("DELETE FROM people WHERE id=$source"))
        {
            remove.Transaction = transaction;
            remove.Parameters.AddWithValue("$source", sourcePersonId);
            remove.ExecuteNonQuery();
        }
        database.SealCatalogRetirements(retirements,transaction);
        transaction.Commit();
    }

    private void MergeRejections(string table, string itemColumn, long sourcePersonId, long targetPersonId,
        Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        using (var copy = database.Command($"""
            INSERT OR IGNORE INTO {table}({itemColumn},person_id,created_utc)
            SELECT {itemColumn},$target,created_utc FROM {table} WHERE person_id=$source
            """))
        {
            copy.Transaction = transaction;
            copy.Parameters.AddWithValue("$source", sourcePersonId);
            copy.Parameters.AddWithValue("$target", targetPersonId);
            copy.ExecuteNonQuery();
        }
        using var remove = database.Command($"DELETE FROM {table} WHERE person_id=$source");
        remove.Transaction = transaction;
        remove.Parameters.AddWithValue("$source", sourcePersonId);
        remove.ExecuteNonQuery();
    }

    private void EnsureDisplayNameAvailable(string displayName, long? exceptPersonId = null, SqliteTransaction? transaction = null)
    {
        using var command = database.Command("""
            SELECT p.id FROM people p LEFT JOIN person_aliases a ON a.person_id=p.id
            WHERE (trim(p.display_name)=$name COLLATE NOCASE OR trim(a.alias)=$name COLLATE NOCASE)
              AND ($except IS NULL OR p.id<>$except) LIMIT 1
            """);
        command.Parameters.AddWithValue("$name", displayName);
        command.Parameters.AddWithValue("$except", (object?)exceptPersonId ?? DBNull.Value);
        if (transaction is not null) command.Transaction = transaction;
        if (command.ExecuteScalar() is not null)
            throw new InvalidOperationException($"人物“{displayName}”已经存在，请直接归入已有人物，不能重复创建。");
    }

    public void ConfirmFace(long faceId, long personId) => Assign(faceId, personId, "confirmed", "user", null);

    public bool SuggestFace(long faceId, long personId, double confidence, string? expectedEpoch = null)
    {
        using var transaction = database.BeginTransaction();
        VerifyFaceMutationEpoch(expectedEpoch, transaction);
        if (database.IsFaceConflictResolved(faceId, transaction)) return false;
        using var rejected = database.Command("SELECT 1 FROM face_person_rejections WHERE face_id=$face AND person_id=$person");
        rejected.Parameters.AddWithValue("$face", faceId);
        rejected.Parameters.AddWithValue("$person", personId);
        if (rejected.ExecuteScalar() is not null) return false;

        using var existing = database.Command("SELECT state FROM face_person_assignments WHERE face_id=$face");
        existing.Parameters.AddWithValue("$face", faceId);
        if (string.Equals(existing.ExecuteScalar() as string, "confirmed", StringComparison.Ordinal)) return false;

        using var samePhoto = database.Command("""
            SELECT 1
            FROM detected_faces candidate
            JOIN detected_faces sibling ON sibling.image_id=candidate.image_id AND sibling.id<>candidate.id
            JOIN face_person_assignments assignment ON assignment.face_id=sibling.id
            WHERE candidate.id=$face AND assignment.person_id=$person
            LIMIT 1
            """);
        samePhoto.Parameters.AddWithValue("$face", faceId);
        samePhoto.Parameters.AddWithValue("$person", personId);
        if (samePhoto.ExecuteScalar() is not null) return false;

        EnsureFaceExists(faceId, transaction);
        EnsurePersonExists(personId, transaction);
        AssignCore(faceId, personId, "suggested", "cluster", confidence, transaction);
        transaction.Commit();
        return true;
    }

    public int ClearAutomaticSuggestions(IEnumerable<long> faceIds, string? expectedEpoch = null)
    {
        var ids = faceIds.Distinct().ToArray();
        if (ids.Length == 0) return 0;
        using var transaction = database.BeginTransaction();
        VerifyFaceMutationEpoch(expectedEpoch, transaction);
        var changed = 0;
        foreach (var faceId in ids)
        {
            using var command = database.Command(
                "DELETE FROM face_person_assignments WHERE face_id=$face AND state='suggested'");
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$face", faceId);
            changed += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return changed;
    }

    private void VerifyFaceMutationEpoch(string? expectedEpoch, Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        if (expectedEpoch is null) return;
        using var query = database.Command("SELECT epoch FROM mirror_revision WHERE id=1");
        query.Transaction = transaction;
        if (query.ExecuteScalar() as string != expectedEpoch) throw new InvalidOperationException("space_epoch_reset_required");
    }

    public void MarkNotThisPerson(long faceId, long personId)
    {
        using var transaction = database.BeginTransaction();
        MarkNotThisPersonCore(faceId, personId, transaction, suggestionOnly: false);
        transaction.Commit();
    }

    private bool MarkNotThisPersonCore(long faceId, long personId, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        bool suggestionOnly)
    {
        EnsureFaceExists(faceId, transaction);
        EnsurePersonExists(personId, transaction);
        if (suggestionOnly)
        {
            using var assignment = database.Command("SELECT state FROM face_person_assignments WHERE face_id=$face AND person_id=$person");
            assignment.Transaction = transaction;
            assignment.Parameters.AddWithValue("$face", faceId);
            assignment.Parameters.AddWithValue("$person", personId);
            if (assignment.ExecuteScalar() is string state && state != "suggested")
                throw new InvalidOperationException("face_suggestion_now_confirmed");
        }
        int changed;
        using (var reject = database.Command("""
            INSERT OR IGNORE INTO face_person_rejections(face_id, person_id, created_utc)
            VALUES($face, $person, $now)
            """))
        {
            reject.Transaction = transaction;
            reject.Parameters.AddWithValue("$face", faceId);
            reject.Parameters.AddWithValue("$person", personId);
            reject.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
            changed = reject.ExecuteNonQuery();
        }
        using (var remove = database.Command("DELETE FROM face_person_assignments WHERE face_id=$face AND person_id=$person"))
        {
            remove.Transaction = transaction;
            remove.Parameters.AddWithValue("$face", faceId);
            remove.Parameters.AddWithValue("$person", personId);
            changed += remove.ExecuteNonQuery();
        }
        if (changed > 0 || !suggestionOnly)
            InsertCorrection(faceId, personId, null, "not_this_person", transaction);
        return changed > 0;
    }

    public void MoveFace(long faceId, long newPersonId)
        => MoveFaces([faceId], newPersonId);

    public FaceMoveResult MoveFaces(IEnumerable<long> faceIds, long newPersonId)
    {
        var ids = faceIds.Distinct().ToArray();
        if (ids.Length == 0) return new FaceMoveResult(0, 0, 0);
        using var transaction = database.BeginTransaction();
        var result = MoveFacesCore(ids, newPersonId, transaction);
        transaction.Commit();
        foreach (var faceId in ids) RecordTrainingAction(new FaceUserActionEvent(faceId, newPersonId, "assign", DateTime.UtcNow));
        return result;
    }

    private FaceMoveResult MoveFacesCore(long[] ids, long newPersonId, SqliteTransaction transaction)
    {
        var alreadyAssigned = 0;
        EnsurePersonExists(newPersonId, transaction);
        foreach (var faceId in ids)
        {
            EnsureFaceExists(faceId, transaction);
            using var old = database.Command("SELECT person_id,state FROM face_person_assignments WHERE face_id=$face");
            old.Transaction = transaction;
            old.Parameters.AddWithValue("$face", faceId);
            using var oldReader = old.ExecuteReader();
            var hasOld = oldReader.Read();
            var oldPersonId = hasOld ? oldReader.GetInt64(0) : (long?)null;
            var wasAlreadyAssigned = hasOld && oldPersonId == newPersonId && oldReader.GetString(1) == "confirmed";
            oldReader.Close();
            if (wasAlreadyAssigned) alreadyAssigned++;
            AssignCore(faceId, newPersonId, "confirmed", "user", null, transaction);
            if (oldPersonId is not null && oldPersonId != newPersonId)
            {
                using var reject = database.Command("""
                    INSERT OR IGNORE INTO face_person_rejections(face_id, person_id, created_utc)
                    VALUES($face, $person, $now)
                    """);
                reject.Transaction = transaction;
                reject.Parameters.AddWithValue("$face", faceId);
                reject.Parameters.AddWithValue("$person", oldPersonId.Value);
                reject.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
                reject.ExecuteNonQuery();
            }
            InsertCorrection(faceId, oldPersonId, newPersonId, "move", transaction);
        }
        return new FaceMoveResult(ids.Length, ids.Length - alreadyAssigned, alreadyAssigned);
    }

    public void MoveFaceToUnassigned(long faceId)
    {
        using var transaction = database.BeginTransaction();
        MoveFaceToUnassignedCore(faceId, transaction);
        transaction.Commit();
    }

    private void MoveFaceToUnassignedCore(long faceId, SqliteTransaction transaction)
    {
        EnsureFaceExists(faceId, transaction);
        using var old = database.Command("SELECT person_id FROM face_person_assignments WHERE face_id=$face");
        old.Transaction = transaction;
        old.Parameters.AddWithValue("$face", faceId);
        var value = old.ExecuteScalar();
        var oldPersonId = value is null ? (long?)null : Convert.ToInt64(value);
        using var assignment = database.Command("DELETE FROM face_person_assignments WHERE face_id=$face");
        assignment.Transaction = transaction;
        assignment.Parameters.AddWithValue("$face", faceId);
        assignment.ExecuteNonQuery();
        using var review = database.Command("DELETE FROM face_review_states WHERE face_id=$face");
        review.Transaction = transaction;
        review.Parameters.AddWithValue("$face", faceId);
        review.ExecuteNonQuery();
        InsertCorrection(faceId, oldPersonId, null, "move_to_unassigned", transaction);
    }

    public bool IgnoreFace(long faceId) => IgnoreFaces([faceId]).Changed > 0;

    public FaceIgnoreResult IgnoreFaces(IEnumerable<long> faceIds)
    {
        var ids = faceIds.Distinct().ToArray();
        if (ids.Length == 0) return new FaceIgnoreResult(0, 0, 0);
        using var transaction = database.BeginTransaction();
        var result = IgnoreFacesCore(ids, transaction);
        transaction.Commit();
        foreach (var faceId in ids) RecordTrainingAction(new FaceUserActionEvent(faceId, null, "ignore", DateTime.UtcNow));
        return result;
    }

    private FaceIgnoreResult IgnoreFacesCore(long[] ids, SqliteTransaction transaction)
    {
        var changed = 0;
        foreach (var faceId in ids)
        {
            EnsureFaceExists(faceId, transaction);
            using var currentReview = database.Command("SELECT state FROM face_review_states WHERE face_id=$face");
            currentReview.Transaction = transaction;
            currentReview.Parameters.AddWithValue("$face", faceId);
            var wasIgnored = string.Equals(currentReview.ExecuteScalar() as string, "ignored", StringComparison.Ordinal);
            using var old = database.Command("SELECT person_id FROM face_person_assignments WHERE face_id=$face");
            old.Transaction = transaction;
            old.Parameters.AddWithValue("$face", faceId);
            var value = old.ExecuteScalar();
            var oldPersonId = value is null ? (long?)null : Convert.ToInt64(value);
            using var assignment = database.Command("DELETE FROM face_person_assignments WHERE face_id=$face");
            assignment.Transaction = transaction;
            assignment.Parameters.AddWithValue("$face", faceId);
            assignment.ExecuteNonQuery();
            using var candidate = database.Command("DELETE FROM face_candidate_members WHERE face_id=$face");
            candidate.Transaction = transaction;
            candidate.Parameters.AddWithValue("$face", faceId);
            candidate.ExecuteNonQuery();
            using var review = database.Command("""
                INSERT INTO face_review_states(face_id,state,updated_utc) VALUES($face,'ignored',$now)
                ON CONFLICT(face_id) DO UPDATE SET state='ignored',updated_utc=excluded.updated_utc
                """);
            review.Transaction = transaction;
            review.Parameters.AddWithValue("$face", faceId);
            review.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
            review.ExecuteNonQuery();
            if (!wasIgnored || oldPersonId is not null)
            {
                InsertCorrection(faceId, oldPersonId, null, "ignore", transaction);
                changed++;
            }
        }
        return new FaceIgnoreResult(ids.Length, changed, ids.Length - changed);
    }

    public PersonRecord? FindByName(string name)
    {
        name = NormalizeName(name);
        using var command = database.Command("""
            SELECT p.id FROM people p
            LEFT JOIN person_aliases a ON a.person_id=p.id
            WHERE p.display_name=$name COLLATE NOCASE OR a.alias=$name COLLATE NOCASE
            LIMIT 1
            """);
        command.Parameters.AddWithValue("$name", name);
        var value = command.ExecuteScalar();
        return value is null ? null : Get(Convert.ToInt64(value));
    }

    public PersonQueryMention? FindMention(string query) => FindMentions(query).FirstOrDefault();

    /// <summary>Resolve explicit, non-overlapping names/aliases without guessing identity.</summary>
    public IReadOnlyList<PersonQueryMention> FindMentions(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        using var command = database.Command("""
            SELECT id,display_name FROM people
            UNION SELECT person_id,alias FROM person_aliases
            """);
        var names = new List<(long Id, string Name)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) names.Add((reader.GetInt64(0), reader.GetString(1)));
        // An explicitly named self profile may also be addressed by the other pronoun.
        var self = names.Where(value => value.Name is "我" or "本人").Select(value => value.Id).Distinct().ToArray();
        if (self.Length == 1) { names.Add((self[0], "我")); names.Add((self[0], "本人")); }
        var candidates = new List<(long Id, string Name, int Position)>();
        foreach (var name in names.Distinct().Where(value => value.Name.Length > 0))
        {
            for (var from = 0; from <= query.Length - name.Name.Length;)
            {
                var position = query.IndexOf(name.Name, from, StringComparison.OrdinalIgnoreCase);
                if (position < 0) break;
                from = position + name.Name.Length;
                if (HasMentionBoundary(query, position, name.Name)) candidates.Add((name.Id, name.Name, position));
            }
        }
        var occupied = new bool[query.Length];
        var selected = new List<(long Id, string Name, int Position)>();
        foreach (var group in candidates.GroupBy(value => (value.Position, Length: value.Name.Length))
                     .OrderByDescending(group => group.Key.Length).ThenBy(group => group.Key.Position))
        {
            if (group.Any(value => occupied.Skip(value.Position).Take(value.Name.Length).Any(flag => flag))) continue;
            // Ambiguous aliases still reserve their span: do not fall back to a shorter name inside them.
            Array.Fill(occupied, true, group.Key.Position, group.Key.Length);
            if (group.Select(value => value.Id).Distinct().Count() == 1) selected.Add(group.First());
        }
        return selected.OrderBy(value => value.Position).DistinctBy(value => value.Id).Select(value =>
        {
            var remaining = query.Remove(value.Position, value.Name.Length)
                .Replace("找一下", "", StringComparison.OrdinalIgnoreCase)
                .Replace("查找", "", StringComparison.OrdinalIgnoreCase)
                .Replace("照片", "", StringComparison.OrdinalIgnoreCase)
                .Trim(' ', '，', ',', '。', '的', '在');
            return new PersonQueryMention(Get(value.Id)!, value.Name, remaining);
        }).ToArray();
    }

    private static bool HasMentionBoundary(string query, int position, string name)
    {
        static bool Word(char value) => char.IsLetterOrDigit(value) || value == '_';
        static bool Han(char value) => value is >= '\u3400' and <= '\u9fff';
        var end = position + name.Length;
        if (!Han(name[0]) && position > 0 && !Han(query[position - 1]) && Word(query[position - 1])) return false;
        if (!Han(name[^1]) && end < query.Length && !Han(query[end]) && Word(query[end])) return false;
        if (!name.Any(Han)) return true;
        var left = position == 0 || !Word(query[position - 1]) ||
            new[] { "找一下", "查找", "看看", "寻找", "关于", "包含", "中的", "找", "看", "和", "与", "及", "跟", "的", "是" }
                .Any(prefix => query[..position].EndsWith(prefix, StringComparison.Ordinal));
        var right = end == query.Length || !Word(query[end]) ||
            new[] { "的", "在", "和", "与", "及", "跟", "穿", "戴", "于", "一起", "照片", "视频", "合影" }
                .Any(suffix => query[end..].StartsWith(suffix, StringComparison.Ordinal));
        return left && right;
    }

    public IReadOnlyList<long> GetImageIds(long personId, bool confirmedOnly = true)
    {
        using var command = database.Command("""
            SELECT DISTINCT f.image_id
            FROM detected_faces f
            JOIN face_person_assignments a ON a.face_id=f.id
            WHERE a.person_id=$person AND ($confirmed=0 OR a.state='confirmed')
            ORDER BY f.image_id
            """);
        command.Parameters.AddWithValue("$person", personId);
        command.Parameters.AddWithValue("$confirmed", confirmedOnly ? 1 : 0);
        var ids = new List<long>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public PersonRecord? Get(long personId)
    {
        using var person = database.Command("SELECT display_name,description FROM people WHERE id=$id");
        person.Parameters.AddWithValue("$id", personId);
        using var personReader = person.ExecuteReader();
        if (!personReader.Read()) return null;
        var name = personReader.GetString(0);
        var description = personReader.GetString(1);
        personReader.Close();
        using var aliases = database.Command("SELECT alias FROM person_aliases WHERE person_id=$id ORDER BY alias COLLATE NOCASE");
        aliases.Parameters.AddWithValue("$id", personId);
        var values = new List<string>();
        using var reader = aliases.ExecuteReader();
        while (reader.Read()) values.Add(reader.GetString(0));
        return new PersonRecord(personId, name, description, values);
    }

    public IReadOnlyList<PersonSummary> GetAll()
    {
        using var command = database.Command("""
            SELECT p.id, p.display_name,
                   COUNT(DISTINCT CASE WHEN a.state='confirmed' THEN 'p:'||a.face_id END) +
                   COUNT(DISTINCT CASE WHEN vf.assignment_state='confirmed' THEN 'v:'||vf.id END),
                   COUNT(DISTINCT CASE WHEN a.state='confirmed' THEN 'p:'||f.image_id END) +
                   COUNT(DISTINCT CASE WHEN vf.assignment_state='confirmed' THEN 'v:'||vf.video_id END)
            FROM people p
            LEFT JOIN face_person_assignments a ON a.person_id=p.id
            LEFT JOIN detected_faces f ON f.id=a.face_id
            LEFT JOIN video_detected_faces vf ON vf.assigned_person_id=p.id AND EXISTS(SELECT 1 FROM video_effective_faces owned WHERE owned.id=vf.id)
            GROUP BY p.id, p.display_name
            ORDER BY p.display_name COLLATE NOCASE
            """);
        var people = new List<PersonSummary>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) people.Add(new PersonSummary(
            reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3)));
        return people;
    }

    public IReadOnlyList<PersonSummary> GetNames()
    {
        using var command = database.Command("SELECT id,display_name FROM people ORDER BY display_name COLLATE NOCASE");
        using var reader = command.ExecuteReader();
        var result = new List<PersonSummary>();
        while (reader.Read()) result.Add(new(reader.GetInt64(0), reader.GetString(1), 0, 0));
        return result;
    }

    public IReadOnlyList<ConfirmedVideoFaceEmbedding> GetConfirmedVideoFaceEmbeddings(string? modelVersion = null, string? ownerKey = null)
    {
        using var command = database.Command("""
            SELECT id,assigned_person_id,model_version,embedding FROM video_detected_faces
            WHERE assignment_state='confirmed' AND assigned_person_id IS NOT NULL AND embedding IS NOT NULL
              AND EXISTS(SELECT 1 FROM video_effective_faces owned WHERE owned.id=video_detected_faces.id)
              AND ($model IS NULL OR model_version=$model)
              AND ($owner IS NULL OR owner_key=$owner)
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$owner", (object?)ownerKey ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var values = new List<ConfirmedVideoFaceEmbedding>();
        while (reader.Read())
        {
            var bytes = (byte[])reader[3];
            var embedding = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, embedding, 0, bytes.Length);
            values.Add(new ConfirmedVideoFaceEmbedding(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), embedding));
        }
        return values;
    }

    private void Assign(long faceId, long personId, string state, string assignedBy, double? confidence)
    {
        using var transaction = database.BeginTransaction();
        EnsureFaceExists(faceId, transaction);
        EnsurePersonExists(personId, transaction);
        AssignCore(faceId, personId, state, assignedBy, confidence, transaction);
        transaction.Commit();
    }

    private void AssignCore(long faceId, long personId, string state, string assignedBy,
        double? confidence, Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        using var command = database.Command("""
            INSERT INTO face_person_assignments(face_id, person_id, state, confidence, assigned_by, updated_utc)
            VALUES($face, $person, $state, $confidence, $by, $now)
            ON CONFLICT(face_id) DO UPDATE SET person_id=excluded.person_id, state=excluded.state,
                confidence=excluded.confidence, assigned_by=excluded.assigned_by, updated_utc=excluded.updated_utc
            """);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$face", faceId);
        command.Parameters.AddWithValue("$person", personId);
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$confidence", (object?)confidence ?? DBNull.Value);
        command.Parameters.AddWithValue("$by", assignedBy);
        command.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
        command.ExecuteNonQuery();
        using var review = database.Command("DELETE FROM face_review_states WHERE face_id=$face");
        review.Transaction = transaction;
        review.Parameters.AddWithValue("$face", faceId);
        review.ExecuteNonQuery();
        if (state == "confirmed" && assignedBy == "user")
        {
            using var clearRejection=database.Command("DELETE FROM face_person_rejections WHERE face_id=$face AND person_id=$person");
            clearRejection.Transaction=transaction;clearRejection.Parameters.AddWithValue("$face",faceId);clearRejection.Parameters.AddWithValue("$person",personId);
            if(clearRejection.ExecuteNonQuery()>0) database.RecordFacePersonRejection(faceId,personId,false,transaction);
            InsertCorrection(faceId, null, personId, "review_active", transaction);
        }
    }

    private void AddAliasCore(long personId, string alias, Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        using var command = database.Command("INSERT OR IGNORE INTO person_aliases(person_id, alias, created_utc) VALUES($id,$alias,$now)");
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", personId);
        command.Parameters.AddWithValue("$alias", alias);
        command.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
        command.ExecuteNonQuery();
        database.RecordMetadataEdit("person", personId, PicerDatabase.AliasField(alias), alias, transaction);
    }

    private void InsertCorrection(long faceId, long? oldPersonId, long? newPersonId, string action,
        Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        using var command = database.Command("""
            INSERT INTO face_corrections(face_id, old_person_id, new_person_id, action, created_utc)
            VALUES($face,$old,$new,$action,$now)
            """);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$face", faceId);
        command.Parameters.AddWithValue("$old", (object?)oldPersonId ?? DBNull.Value);
        command.Parameters.AddWithValue("$new", (object?)newPersonId ?? DBNull.Value);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
        command.ExecuteNonQuery();
        database.RecordFaceManualState(faceId,transaction);
        if(oldPersonId is { } rejectedPerson && oldPersonId!=newPersonId)
        {
            using var rejected=database.Command("SELECT 1 FROM face_person_rejections WHERE face_id=$face AND person_id=$person");
            rejected.Transaction=transaction;rejected.Parameters.AddWithValue("$face",faceId);rejected.Parameters.AddWithValue("$person",rejectedPerson);
            if(rejected.ExecuteScalar() is not null) database.RecordFacePersonRejection(faceId,rejectedPerson,true,transaction);
        }
    }

    private void EnsurePersonExists(long personId, Microsoft.Data.Sqlite.SqliteTransaction transaction) =>
        EnsureExists("people", personId, "Person", transaction);

    private void EnsureFaceExists(long faceId, Microsoft.Data.Sqlite.SqliteTransaction transaction) =>
        EnsureExists("detected_faces", faceId, "Face", transaction);

    private void EnsureExists(string table, long id, string label, Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        using var command = database.Command($"SELECT 1 FROM {table} WHERE id=$id");
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteScalar() is null) throw new KeyNotFoundException($"{label} {id} was not found.");
    }

    private static string NormalizeName(string value)
    {
        var normalized = value.Trim();
        if (normalized.Length is < 1 or > 100) throw new ArgumentException("Name must contain 1 to 100 characters.", nameof(value));
        return normalized;
    }

    private static string Format(DateTime value) => value.ToUniversalTime().ToString("o");
}
