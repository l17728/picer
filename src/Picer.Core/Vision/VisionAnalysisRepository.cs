using System.Text.Json;
using Microsoft.Data.Sqlite;
using Picer.Core.Data;
using Picer.Core.Models;
using Picer.Core.People;

namespace Picer.Core.Vision;

public sealed class VisionAnalysisRepository(PicerDatabase database)
{
    // A durable decision can hide the same detection on another reference to the exact photo.
    // Perceptual similarity is suitable for display grouping, but not for inheriting decisions.
    private const string SameFaceSource = """
        FROM images copy CROSS JOIN detected_faces duplicate ON duplicate.image_id=copy.id
        WHERE copy.status='active' AND duplicate.is_archived=0 AND duplicate.model_version=f.model_version
          AND duplicate.ordinal=f.ordinal AND duplicate.id<>f.id
          AND copy.id IN (SELECT i.id UNION ALL
              SELECT identical.id FROM images identical WHERE identical.sha256=i.sha256 AND i.sha256<>'')
        """;

    private const string ReviewedFaceCopy = "NOT EXISTS (SELECT 1 " + SameFaceSource + """
          AND (EXISTS (SELECT 1 FROM face_person_assignments da WHERE da.face_id=duplicate.id AND da.state='confirmed')
            OR EXISTS (SELECT 1 FROM face_review_states dr WHERE dr.face_id=duplicate.id AND dr.state='ignored')))
        """;

    public PicerDatabase Database => database;
    public void UpsertTrainingJob(string jobId, string endpoint, string status, string stage, int progress, string? artifactId = null, string? error = null)
    {
        using var command = database.Command("""
            INSERT INTO face_training_jobs(job_id,endpoint,status,stage,progress,artifact_id,error,updated_utc)
            VALUES($id,$endpoint,$status,$stage,$progress,$artifact,$error,$updated)
            ON CONFLICT(job_id) DO UPDATE SET endpoint=excluded.endpoint,status=excluded.status,stage=excluded.stage,
              progress=MAX(face_training_jobs.progress,excluded.progress),
              artifact_id=COALESCE(excluded.artifact_id,face_training_jobs.artifact_id),
              error=excluded.error,updated_utc=excluded.updated_utc
            WHERE face_training_jobs.endpoint=excluded.endpoint
              AND (face_training_jobs.status IN ('queued','running','recoverable') OR face_training_jobs.status=excluded.status)
            """);
        command.Parameters.AddWithValue("$id", jobId); command.Parameters.AddWithValue("$endpoint", endpoint);
        command.Parameters.AddWithValue("$status", status); command.Parameters.AddWithValue("$stage", stage);
        command.Parameters.AddWithValue("$progress", progress); command.Parameters.AddWithValue("$artifact", (object?)artifactId ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value); command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<(string JobId, string Endpoint, string Status, string Stage, int Progress, string? ArtifactId)> GetActiveTrainingJobs()
    {
        using var command = database.Command("SELECT job_id,endpoint,status,stage,progress,artifact_id FROM face_training_jobs WHERE status IN ('queued','running','recoverable') ORDER BY updated_utc");
        using var reader = command.ExecuteReader(); var result = new List<(string,string,string,string,int,string?)>();
        while (reader.Read()) result.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return result;
    }
    public IReadOnlyList<FaceTrainingArtifactSummary> GetFaceTrainingHistory(int limit = 20)
    {
        using var command = database.Command("SELECT artifact_id,dataset_id,model_version,false_accept_rate,false_reject_rate,state,created_utc,applied_utc FROM face_training_artifacts ORDER BY created_utc DESC LIMIT $limit");
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        using var reader = command.ExecuteReader(); var result = new List<FaceTrainingArtifactSummary>();
        while (reader.Read()) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDouble(3), reader.GetDouble(4), reader.GetString(5), DateTime.Parse(reader.GetString(6)), reader.IsDBNull(7) ? null : DateTime.Parse(reader.GetString(7))));
        return result;
    }

    public IReadOnlyList<FaceTrainingArtifactSummary> GetFaceTrainingHistory(string modelVersion, int limit = 50)
    {
        var summaries = GetFaceTrainingHistory(limit * 3)
            .Where(value => string.Equals(value.ModelVersion, modelVersion, StringComparison.OrdinalIgnoreCase))
            .Take(limit).ToArray();
        using var command = database.Command("SELECT artifact_id,artifact_json FROM face_training_artifacts WHERE model_version=$model");
        command.Parameters.AddWithValue("$model", modelVersion);
        var accuracy = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read() && !reader.IsDBNull(1))
        {
            try
            {
                using var json = JsonDocument.Parse(reader.GetString(1));
                if (TryGetPropertyIgnoreCase(json.RootElement, "metrics", out var metrics) &&
                    TryGetPropertyIgnoreCase(metrics, "validationAccuracy", out var value))
                    accuracy[reader.GetString(0)] = value.GetDouble();
            }
            catch (JsonException) { }
        }
        return summaries.Select(value => value with { ValidationAccuracy = accuracy.GetValueOrDefault(value.ArtifactId) }).ToArray();
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    public TrainingArtifactData? GetFaceTrainingArtifact(string artifactId, string modelVersion)
    {
        using var command = database.Command("SELECT artifact_json FROM face_training_artifacts WHERE artifact_id=$id AND model_version=$model");
        command.Parameters.AddWithValue("$id", artifactId); command.Parameters.AddWithValue("$model", modelVersion);
        var json = command.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<TrainingArtifactData>(json); }
        catch (JsonException) { return null; }
    }

    public double? GetBestFaceTrainingValidationAccuracy(string modelVersion)
    {
        using var command = database.Command("SELECT artifact_json FROM face_training_artifacts WHERE model_version=$model ORDER BY created_utc");
        command.Parameters.AddWithValue("$model", modelVersion);
        double? best = null;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            try
            {
                using var json = JsonDocument.Parse(reader.GetString(0));
                if ((json.RootElement.TryGetProperty("metrics", out var metrics) ||
                     json.RootElement.TryGetProperty("Metrics", out metrics)) &&
                    (metrics.TryGetProperty("validationAccuracy", out var accuracy) ||
                     metrics.TryGetProperty("ValidationAccuracy", out accuracy)))
                    best = Math.Max(best ?? 0, accuracy.GetDouble());
            }
            catch (JsonException) { }
        }
        return best;
    }

    public void ApplyAgentTrainingArtifact(TrainingArtifactData artifact, SqliteTransaction? externalTransaction = null,
        bool preserveStoredDocument = false, IReadOnlyCollection<long>? replacePeople = null)
    {
        if (artifact is null || string.IsNullOrWhiteSpace(artifact.ArtifactId) || string.IsNullOrWhiteSpace(artifact.ModelVersion) ||
            artifact.Prototypes is not { Count: > 0 and <= 10000 } || artifact.Metrics is null ||
            artifact.Prototypes.Any(value => value is null || value.PersonId <= 0 || value.SampleCount < 0 ||
                value.Centroid is not { Length: > 0 and <= 4096 } || value.Centroid.Any(number => !float.IsFinite(number)) ||
                !double.IsFinite(value.Threshold) || value.Threshold is < 0 or > 1) ||
            artifact.Prototypes.Select(value => value.PersonId).Distinct().Count() != artifact.Prototypes.Count)
            throw new ArgumentException("invalid_training_artifact");
        using var ownedTransaction = externalTransaction is null ? database.BeginTransaction() : null;
        var transaction = externalTransaction ?? ownedTransaction!;
        ValidateStoredTrainingModel(artifact.ArtifactId, artifact.ModelVersion, transaction);
        using (var clear = database.Command("DELETE FROM face_person_prototypes WHERE model_version=$model AND ($all=1 OR person_id IN (SELECT value FROM json_each($people)))"))
        {
            clear.Transaction = transaction; clear.Parameters.AddWithValue("$model", artifact.ModelVersion);
            clear.Parameters.AddWithValue("$all", replacePeople is null ? 1 : 0);
            clear.Parameters.AddWithValue("$people", JsonSerializer.Serialize(replacePeople ?? [])); clear.ExecuteNonQuery();
        }
        using var insert = database.Command("""
            INSERT INTO face_person_prototypes(person_id,centroid,threshold,sample_count,model_version,updated_utc)
            VALUES($person,$centroid,$threshold,$count,$model,$updated)
            """);
        insert.Transaction = transaction;
        var now = DateTime.UtcNow.ToString("O");
        foreach (var prototype in artifact.Prototypes)
        {
            insert.Parameters.Clear();
            insert.Parameters.AddWithValue("$person", prototype.PersonId);
            insert.Parameters.AddWithValue("$centroid", ToBytes(prototype.Centroid));
            insert.Parameters.AddWithValue("$threshold", prototype.Threshold);
            insert.Parameters.AddWithValue("$count", prototype.SampleCount);
            insert.Parameters.AddWithValue("$model", artifact.ModelVersion);
            insert.Parameters.AddWithValue("$updated", now);
            insert.ExecuteNonQuery();
        }
        if (preserveStoredDocument)
        {
            using var state = database.Command("""
                UPDATE face_training_artifacts SET state='superseded' WHERE model_version=$model AND state='active'
                    AND ($all=1 OR endpoint=(SELECT endpoint FROM face_training_artifacts WHERE artifact_id=$id));
                UPDATE face_training_artifacts SET state='active',applied_utc=$now WHERE artifact_id=$id AND model_version=$model;
                """);
            state.Transaction = transaction; state.Parameters.AddWithValue("$model", artifact.ModelVersion);
            state.Parameters.AddWithValue("$all", replacePeople is null ? 1 : 0);
            state.Parameters.AddWithValue("$now", now); state.Parameters.AddWithValue("$id", artifact.ArtifactId); state.ExecuteNonQuery();
        }
        else RecordAgentTrainingArtifact(artifact, artifact.ModelVersion, transaction);
        ownedTransaction?.Commit();
    }

    private void ValidateStoredTrainingModel(string artifactId, string modelVersion, SqliteTransaction transaction)
    {
        using var stored = database.Command("SELECT model_version FROM face_training_artifacts WHERE artifact_id=$id");
        stored.Transaction = transaction; stored.Parameters.AddWithValue("$id", artifactId);
        if (stored.ExecuteScalar() is string existingModel && existingModel != modelVersion)
            throw new ArgumentException("training_artifact_model_mismatch");
    }

    public void RecordAgentTrainingArtifact(TrainingArtifactData artifact, string modelVersion, SqliteTransaction? externalTransaction = null)
    {
        var json = JsonSerializer.Serialize(artifact);
        using var ownedTransaction = externalTransaction is null ? database.BeginTransaction() : null;
        var transaction = externalTransaction ?? ownedTransaction!;
        ValidateStoredTrainingModel(artifact.ArtifactId, modelVersion, transaction);
        using (var supersede = database.Command("UPDATE face_training_artifacts SET state='superseded' WHERE model_version=$model AND state='active'"))
        {
            supersede.Transaction = transaction;
            supersede.Parameters.AddWithValue("$model", modelVersion);
            supersede.ExecuteNonQuery();
        }
        using var insert = database.Command("""
            INSERT OR REPLACE INTO face_training_artifacts
                (artifact_id,dataset_id,endpoint,model_version,artifact_json,false_accept_rate,false_reject_rate,state,created_utc,applied_utc)
            VALUES($id,'agent','modelserver',$model,$json,$far,$frr,'active',$created,$applied)
            """);
        insert.Transaction = transaction;
        insert.Parameters.AddWithValue("$id", artifact.ArtifactId);
        insert.Parameters.AddWithValue("$model", modelVersion);
        insert.Parameters.AddWithValue("$json", json);
        insert.Parameters.AddWithValue("$far", artifact.Metrics.FalseAcceptRate);
        insert.Parameters.AddWithValue("$frr", artifact.Metrics.FalseRejectRate);
        insert.Parameters.AddWithValue("$created", artifact.CreatedUtc.ToString("O"));
        insert.Parameters.AddWithValue("$applied", DateTime.UtcNow.ToString("O"));
        insert.ExecuteNonQuery();
        ownedTransaction?.Commit();
    }

    /// <summary>Returns the most recently superseded Agent artifact for a model.
    /// This is deliberately separate from the active artifact so a rejected
    /// attempt can never become a rollback target.</summary>
    public TrainingArtifactData? GetPreviousAgentTrainingArtifact(string modelVersion, bool useStoredIdentity = false)
    {
        using var command = database.Command("""
            SELECT artifact_json,artifact_id FROM face_training_artifacts
            WHERE model_version=$model AND state='superseded'
                AND (dataset_id='agent' OR ($stored=1 AND endpoint LIKE 'source:%' AND dataset_id LIKE '%:agent'))
            ORDER BY COALESCE(applied_utc, created_utc) DESC
            LIMIT 1
            """);
        command.Parameters.AddWithValue("$model", modelVersion);
        command.Parameters.AddWithValue("$stored", useStoredIdentity ? 1 : 0);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var json = row.GetString(0);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var artifact = JsonSerializer.Deserialize<TrainingArtifactData>(json);
            return useStoredIdentity && artifact is not null ? artifact with { ArtifactId = row.GetString(1) } : artifact;
        }
        catch (JsonException) { return null; }
    }
    public bool IsCurrent(ImageRecord image, string analyzer, string modelVersion)
    {
        using var command = database.Command("""
            SELECT 1 FROM vision_analyses
            WHERE image_id = $image_id AND analyzer = $analyzer
              AND model_version = $model_version
              AND source_file_size = $file_size
              AND picer_same_instant(source_modified_utc, $modified_utc)
              AND status = 'completed'
            """);
        command.Parameters.AddWithValue("$image_id", image.Id);
        command.Parameters.AddWithValue("$analyzer", analyzer);
        command.Parameters.AddWithValue("$model_version", modelVersion);
        command.Parameters.AddWithValue("$file_size", image.FileSize);
        command.Parameters.AddWithValue("$modified_utc", Format(image.ModifiedUtc));
        return command.ExecuteScalar() is not null;
    }

    public void SaveCompleted(ImageRecord image, IImageFaceAnalyzer analyzer, FaceAnalysisResult result)
    {
        if (result.ModelVersion is not null && !string.Equals(result.ModelVersion, analyzer.ModelVersion, StringComparison.Ordinal))
            throw new InvalidDataException("face_result_model_mismatch");
        var uniqueFaces = DeduplicateDetections(result.Faces);
        using var transaction = database.BeginTransaction();
        FaceDetectionReconciler.Save(database, image.Id, analyzer.ModelVersion, uniqueFaces, transaction);

        UpsertAnalysis(image, analyzer, "completed", uniqueFaces.Count, null, transaction);
        transaction.Commit();
    }

    /// <summary>
    /// Records a completed analysis whose face rows were persisted by the index service itself
    /// (remote mode). Those rows reach this database through metadata synchronization, so only
    /// the per-image analysis marker is written here; writing the faces locally would race the
    /// mirror and duplicate what the service already stored.
    /// </summary>
    public void SaveServiceCompleted(ImageRecord image, IImageFaceAnalyzer analyzer, int faceCount)
    {
        using var transaction = database.BeginTransaction();
        UpsertAnalysis(image, analyzer, "completed", faceCount, null, transaction);
        transaction.Commit();
    }

    /// <summary>Ids of the photos that already have at least one live face in the given model space.</summary>
    public HashSet<long> GetFailedImageIds(string analyzer, string modelVersion)
    {
        using var command = database.Command("SELECT image_id FROM vision_analyses WHERE analyzer=$analyzer AND model_version=$model AND status='failed'");
        command.Parameters.AddWithValue("$analyzer", analyzer);
        command.Parameters.AddWithValue("$model", modelVersion);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public HashSet<long> GetImageIdsWithFaces(string modelVersion)
    {
        using var command = database.Command("SELECT DISTINCT image_id FROM detected_faces WHERE is_archived=0 AND model_version=$model");
        command.Parameters.AddWithValue("$model", modelVersion);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Reads the active training artifact of one model space from another library through an
    /// already open connection, together with that library's person names and the calibrated
    /// threshold of that space. In remote mode the GUI only reads the photo space, so an
    /// artifact trained while the library was local exists solely in the local index.
    /// Prototypes reference persons by id, which is why the caller must confirm the person
    /// mapping before applying the artifact elsewhere.
    /// </summary>
    public static (TrainingArtifactData Artifact, IReadOnlyDictionary<long, string> PersonNames, FaceModelSetting? Setting)? ReadActiveTrainingArtifact(
        SqliteConnection connection, string modelVersion)
    {
        string json;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT artifact_json FROM face_training_artifacts WHERE model_version=$model AND state='active' ORDER BY applied_utc DESC, created_utc DESC LIMIT 1";
            command.Parameters.AddWithValue("$model", modelVersion);
            if (command.ExecuteScalar() is not string stored) return null;
            json = stored;
        }
        var artifact = JsonSerializer.Deserialize<TrainingArtifactData>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (artifact is null || artifact.Prototypes is null || !string.Equals(artifact.ModelVersion, modelVersion, StringComparison.Ordinal)) return null;
        var names = new Dictionary<long, string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, display_name FROM people";
            using var reader = command.ExecuteReader();
            while (reader.Read()) names[reader.GetInt64(0)] = reader.GetString(1);
        }
        FaceModelSetting? setting = null;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT match_threshold, calibrated_same_pairs, calibrated_different_pairs FROM face_model_settings WHERE model_version=$model";
            command.Parameters.AddWithValue("$model", modelVersion);
            using var reader = command.ExecuteReader();
            if (reader.Read())
                setting = new(modelVersion, reader.GetDouble(0), reader.GetInt32(1), reader.GetInt32(2));
        }
        return (artifact, names, setting);
    }

    private static IReadOnlyList<FaceDetection> DeduplicateDetections(IReadOnlyList<FaceDetection> faces)
    {
        var unique = new List<FaceDetection>(faces.Count);
        foreach (var face in faces.OrderByDescending(value => value.Confidence))
        {
            Validate(face);
            if (unique.Any(existing => IntersectionOverUnion(existing.Box, face.Box) >= 0.90 &&
                                       EmbeddingsMatch(existing.Embedding, face.Embedding))) continue;
            unique.Add(face);
        }
        return unique;
    }

    private static bool EmbeddingsMatch(IReadOnlyList<float>? left, IReadOnlyList<float>? right)
    {
        if (left is null || right is null) return true;
        var length = Math.Min(left.Count, right.Count);
        double dot = 0, leftNorm = 0, rightNorm = 0;
        for (var index = 0; index < length; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }
        return length > 0 && leftNorm > 0 && rightNorm > 0 &&
               dot / Math.Sqrt(leftNorm * rightNorm) >= 0.995;
    }

    public void SaveFailure(ImageRecord image, IImageFaceAnalyzer analyzer, string errorCode)
    {
        using var transaction = database.BeginTransaction();
        UpsertAnalysis(image, analyzer, "failed", 0, errorCode, transaction);
        transaction.Commit();
    }

    public VisionAnalysisRecord? Get(long imageId, string analyzer)
    {
        using var command = database.Command("""
            SELECT image_id, analyzer, model_version, source_file_size, source_modified_utc,
                   status, face_count, error_code, analyzed_utc
            FROM vision_analyses WHERE image_id = $image_id AND analyzer = $analyzer
            """);
        command.Parameters.AddWithValue("$image_id", imageId);
        command.Parameters.AddWithValue("$analyzer", analyzer);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new VisionAnalysisRecord(
            reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
            Parse(reader.GetString(4)), reader.GetString(5), reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetString(7), Parse(reader.GetString(8)));
    }

    public int GetFaceCount(long imageId)
    {
        using var command = database.Command("SELECT COUNT(*) FROM detected_faces WHERE is_archived=0 AND image_id = $image_id");
        command.Parameters.AddWithValue("$image_id", imageId);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public IReadOnlyList<long> GetFaceIds(long imageId)
    {
        using var command = database.Command("SELECT id FROM detected_faces WHERE is_archived=0 AND image_id = $image_id ORDER BY ordinal");
        command.Parameters.AddWithValue("$image_id", imageId);
        var ids = new List<long>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public VisionAnalysisSummary GetSummary()
    {
        using var command = database.Command("""
            SELECT
                (SELECT COUNT(*) FROM images WHERE status='active'),
                (SELECT COUNT(*) FROM vision_analyses WHERE analyzer='face' AND status='completed'),
                (SELECT COUNT(*) FROM vision_analyses WHERE analyzer='face' AND status='failed'),
                (SELECT COUNT(*) FROM detected_faces)
            """);
        using var reader = command.ExecuteReader();
        reader.Read();
        return new VisionAnalysisSummary(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    /// <summary>
    /// Returns a mutually exclusive partition for one model space.  Manual
    /// identity and ignored states have precedence over suggestions and
    /// candidate clusters, so the five buckets always conserve the total.
    /// </summary>
    public FacePartitionCounts GetFacePartitionCounts(string modelVersion)
    {
        if (string.IsNullOrWhiteSpace(modelVersion)) return new(0, 0, 0, 0, 0, 0);
        using var command = database.Command($$"""
            WITH faces AS (
                SELECT f.image_id, f.ordinal, MIN(f.id) AS id, $model AS model_version
                FROM detected_faces f
                JOIN images i ON i.id=f.image_id AND i.status='active'
                WHERE f.is_archived=0 AND f.model_version=$model
                GROUP BY f.image_id, f.ordinal
            )
            SELECT
                EXISTS(SELECT 1 FROM detected_faces rf JOIN face_review_states rr ON rr.face_id=rf.id
                       WHERE rf.image_id=f.image_id AND rf.ordinal=f.ordinal AND rr.state='ignored')
                OR (NOT EXISTS(SELECT 1 FROM detected_faces nf JOIN face_person_assignments na ON na.face_id=nf.id
                    WHERE nf.image_id=f.image_id AND nf.ordinal=f.ordinal AND na.state='confirmed')
                    AND EXISTS(SELECT 1 {{SameFaceSource}}
                        AND EXISTS(SELECT 1 FROM face_review_states dr WHERE dr.face_id=duplicate.id AND dr.state='ignored'))),
                EXISTS(SELECT 1 FROM detected_faces nf JOIN face_person_assignments na ON na.face_id=nf.id
                       WHERE nf.image_id=f.image_id AND nf.ordinal=f.ordinal AND na.state='confirmed')
                OR EXISTS(SELECT 1 {{SameFaceSource}}
                    AND EXISTS(SELECT 1 FROM face_person_assignments da WHERE da.face_id=duplicate.id AND da.state='confirmed')),
                EXISTS(SELECT 1 FROM detected_faces sf JOIN face_person_assignments sa ON sa.face_id=sf.id
                       WHERE sf.model_version=$model AND sf.image_id=f.image_id AND sf.ordinal=f.ordinal AND sa.state='suggested'),
                EXISTS(SELECT 1 FROM face_candidate_members cm
                       JOIN face_candidate_clusters cc ON cc.id=cm.cluster_id
                       JOIN detected_faces cf ON cf.id=cm.face_id
                       WHERE cc.model_version=$model AND cf.image_id=f.image_id AND cf.ordinal=f.ordinal)
            FROM faces f JOIN images i ON i.id=f.image_id
            """);
        command.Parameters.AddWithValue("$model", modelVersion);
        var ignored = 0; var named = 0; var suggested = 0; var candidate = 0; var unassigned = 0;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetBoolean(0)) ignored++;
            else if (reader.GetBoolean(1)) named++;
            else if (reader.GetBoolean(2)) suggested++;
            else if (reader.GetBoolean(3)) candidate++;
            else unassigned++;
        }
        return new(ignored + named + suggested + candidate + unassigned,
            ignored, named, suggested, candidate, unassigned);
    }

    public IReadOnlyList<UnassignedFaceRecord> GetUnassignedFaces(int limit = 500, string? modelVersion = null)
    {
        using var command = database.Command($$"""
            WITH ranked_faces AS (
                SELECT f.*, ROW_NUMBER() OVER (
                    PARTITION BY f.model_version, COALESCE(NULLIF(i.sha256,''), printf('image:%d', i.id)), f.ordinal
                    ORDER BY
                        CASE WHEN EXISTS (SELECT 1 FROM face_person_assignments pa WHERE pa.face_id=f.id)
                                  OR EXISTS (SELECT 1 FROM face_review_states pr WHERE pr.face_id=f.id)
                             THEN 1 ELSE 0 END,
                        CASE WHEN EXISTS (SELECT 1 FROM face_candidate_members pcm WHERE pcm.face_id=f.id)
                             THEN 1 ELSE 0 END,
                        f.id) AS duplicate_rank
                FROM detected_faces f JOIN images i ON i.id=f.image_id AND i.status='active'
                WHERE f.is_archived=0 AND ($model IS NULL OR f.model_version=$model)
                  AND {{ReviewedFaceCopy}}
                  AND NOT EXISTS (
                      SELECT 1 FROM face_candidate_members cm
                      JOIN face_candidate_clusters cc ON cc.id=cm.cluster_id
                      JOIN detected_faces cf ON cf.id=cm.face_id
                      WHERE cc.model_version=f.model_version
                        AND cf.image_id=f.image_id AND cf.ordinal=f.ordinal)
            )
            SELECT f.id, f.image_id, i.path, i.thumb_path, f.ordinal,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence,
                   a.person_id,
                   p.display_name,
                   a.state,
                   i.sha256, i.ahash, i.width, i.height
            FROM ranked_faces f
            JOIN images i ON i.id=f.image_id AND i.status='active'
            LEFT JOIN face_person_assignments a ON a.face_id=f.id
            LEFT JOIN people p ON p.id=a.person_id
            LEFT JOIN face_review_states r ON r.face_id=f.id
            WHERE f.duplicate_rank=1 AND (a.face_id IS NULL OR a.state='suggested') AND r.face_id IS NULL
              AND ($model IS NULL OR f.model_version=$model)
              AND NOT EXISTS (
                  SELECT 1 FROM face_candidate_members cm
                  JOIN face_candidate_clusters cc ON cc.id=cm.cluster_id
                  JOIN detected_faces cf ON cf.id=cm.face_id
                  WHERE cc.model_version=f.model_version
                    AND cf.image_id=f.image_id AND cf.ordinal=f.ordinal)
            ORDER BY f.created_utc DESC, f.id DESC
            LIMIT $limit
            """);
        var requestedLimit = Math.Clamp(limit, 1, 5000);
        command.Parameters.AddWithValue("$limit", Math.Min(20000, requestedLimit * 4));
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var values = new List<UnassignedFaceRecord>();
        var deduplicator = new FaceSourceDeduplicator();
        using var reader = command.ExecuteReader();
        while (reader.Read() && values.Count < requestedLimit)
        {
            if (deduplicator.IsDuplicateAndAdd(ReadSelectedFaceSignature(reader, 13))) continue;
            values.Add(new UnassignedFaceRecord(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4),
                new NormalizedFaceBox(reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)),
                reader.GetFloat(9), reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12)));
        }
        return values;
    }

    public FaceWorkQueueCounts GetFaceWorkQueueCounts(string? modelVersion = null)
    {
        using var command = database.Command($$"""
            WITH ranked_faces AS (
                SELECT f.*, i.sha256, i.ahash, i.width, i.height,
                       ROW_NUMBER() OVER (
                           PARTITION BY f.model_version, COALESCE(NULLIF(i.sha256,''), printf('image:%d', i.id)), f.ordinal
                           ORDER BY
                               CASE WHEN a.face_id IS NULL AND r.face_id IS NULL THEN 0 ELSE 1 END,
                               CASE WHEN EXISTS (SELECT 1 FROM face_candidate_members pcm WHERE pcm.face_id=f.id) THEN 1 ELSE 0 END,
                               f.id) AS duplicate_rank,
                       a.state AS assignment_state
                FROM detected_faces f
                JOIN images i ON i.id=f.image_id AND i.status='active'
                LEFT JOIN face_person_assignments a ON a.face_id=f.id
                LEFT JOIN face_review_states r ON r.face_id=f.id
                WHERE f.is_archived=0 AND ($model IS NULL OR f.model_version=$model)
                  AND {{ReviewedFaceCopy}}
            )
            SELECT assignment_state, sha256, ahash, width, height,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence
            FROM ranked_faces f
            WHERE f.duplicate_rank=1 AND (f.assignment_state IS NULL OR f.assignment_state='suggested')
              AND NOT EXISTS (SELECT 1 FROM face_review_states rr WHERE rr.face_id=f.id)
              AND NOT EXISTS (
                  SELECT 1 FROM face_candidate_members cm
                  JOIN face_candidate_clusters cc ON cc.id=cm.cluster_id
                  JOIN detected_faces cf ON cf.id=cm.face_id
                  WHERE cc.model_version=f.model_version
                    AND cf.image_id=f.image_id AND cf.ordinal=f.ordinal)
            ORDER BY CASE f.assignment_state WHEN 'suggested' THEN 0 ELSE 1 END, f.id
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var deduplicator = new FaceSourceDeduplicator();
        var suggested = 0;
        var unassigned = 0;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var signature = new FaceSourceSignature(
                reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt64(2),
                reader.GetInt32(3), reader.GetInt32(4),
                new NormalizedFaceBox(reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)));
            if (deduplicator.IsDuplicateAndAdd(signature)) continue;
            if (string.Equals(reader.IsDBNull(0) ? null : reader.GetString(0), "suggested", StringComparison.Ordinal)) suggested++;
            else unassigned++;
        }
        var candidate = 0;
        using (var candidates = database.Command($$"""
            SELECT i.sha256, i.ahash, i.width, i.height,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence
            FROM face_candidate_members cm
            JOIN face_candidate_clusters cc ON cc.id=cm.cluster_id
            JOIN detected_faces f ON f.id=cm.face_id AND f.model_version=cc.model_version AND f.is_archived=0
            JOIN images i ON i.id=f.image_id AND i.status='active'
            LEFT JOIN face_person_assignments a ON a.face_id=f.id
            LEFT JOIN face_review_states r ON r.face_id=f.id
            WHERE a.face_id IS NULL AND r.face_id IS NULL AND {{ReviewedFaceCopy}}
              AND ($model IS NULL OR cc.model_version=$model)
            """))
        {
            candidates.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
            var candidateDeduplicator = new FaceSourceDeduplicator();
            using var candidateReader = candidates.ExecuteReader();
            while (candidateReader.Read())
            {
                var signature = new FaceSourceSignature(
                    candidateReader.IsDBNull(0) ? null : candidateReader.GetString(0), candidateReader.GetInt64(1),
                    candidateReader.GetInt32(2), candidateReader.GetInt32(3),
                    new NormalizedFaceBox(candidateReader.GetFloat(4), candidateReader.GetFloat(5),
                        candidateReader.GetFloat(6), candidateReader.GetFloat(7)));
                if (!candidateDeduplicator.IsDuplicateAndAdd(signature)) candidate++;
            }
        }
        return new FaceWorkQueueCounts(suggested + unassigned + candidate, suggested, unassigned, candidate);
    }

    public IReadOnlyList<UnassignedFaceRecord> GetConfirmedFaces(long personId, int limit = 500, string? modelVersion = null)
    {
        using var command = database.Command("""
            WITH ranked_faces AS (
                SELECT f.*, ROW_NUMBER() OVER (
                    PARTITION BY f.model_version, COALESCE(NULLIF(i.sha256,''), printf('image:%d', i.id)), f.ordinal
                    ORDER BY f.id) AS duplicate_rank
                FROM detected_faces f JOIN images i ON i.id=f.image_id AND i.status='active'
                JOIN face_person_assignments person ON person.face_id=f.id AND person.state='confirmed' AND person.person_id=$person
                WHERE f.is_archived=0 AND ($model IS NULL OR f.model_version=$model)
            )
            SELECT f.id, f.image_id, i.path, i.thumb_path, f.ordinal,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence,
                   i.sha256, i.ahash, i.width, i.height
            FROM face_person_assignments a
            JOIN ranked_faces f ON f.id=a.face_id AND f.duplicate_rank=1
            JOIN images i ON i.id=f.image_id AND i.status='active'
            WHERE a.person_id=$person AND a.state='confirmed'
              AND ($model IS NULL OR f.model_version=$model)
            ORDER BY f.created_utc DESC, f.id DESC
            LIMIT $limit
            """);
        command.Parameters.AddWithValue("$person", personId);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var requestedLimit = Math.Clamp(limit, 1, 5000);
        command.Parameters.AddWithValue("$limit", Math.Min(20000, requestedLimit * 4));
        var values = new List<UnassignedFaceRecord>();
        var deduplicator = new FaceSourceDeduplicator(collapseSameSourceIdentity: true);
        using var reader = command.ExecuteReader();
        while (reader.Read() && values.Count < requestedLimit)
        {
            if (deduplicator.IsDuplicateAndAdd(ReadSelectedFaceSignature(reader, 10), reader.GetInt64(1), reader.GetString(2))) continue;
            values.Add(new UnassignedFaceRecord(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4),
                new NormalizedFaceBox(reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)),
                reader.GetFloat(9)));
        }
        return values;
    }

    public IReadOnlyList<SuggestedPersonGroupRecord> GetSuggestedPersonGroups(string? modelVersion = null)
    {
        using var command = database.Command($$"""
            SELECT p.id, p.display_name, f.id, f.image_id, i.path, i.thumb_path, f.ordinal,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence,
                   i.sha256, i.ahash, i.width, i.height, f.embedding
            FROM face_person_assignments a
            JOIN people p ON p.id=a.person_id
            JOIN detected_faces f ON f.id=a.face_id
            JOIN images i ON i.id=f.image_id AND i.status='active'
            LEFT JOIN face_review_states r ON r.face_id=f.id
            WHERE a.state='suggested' AND r.face_id IS NULL AND f.is_archived=0
              AND {{ReviewedFaceCopy}}
              AND ($model IS NULL OR f.model_version=$model)
            ORDER BY p.display_name, f.created_utc DESC, f.id DESC
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var groups = new Dictionary<long, (string Name, List<UnassignedFaceRecord> Faces, FaceSourceDeduplicator Deduplicator)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var personId = reader.GetInt64(0);
            if (!groups.TryGetValue(personId, out var group))
            {
                group = (reader.GetString(1), [], new FaceSourceDeduplicator(collapseSameSourceIdentity: true));
                groups.Add(personId, group);
            }
            var signature = new FaceSourceSignature(
                reader.IsDBNull(12) ? null : reader.GetString(12), reader.GetInt64(13),
                reader.GetInt32(14), reader.GetInt32(15),
                new NormalizedFaceBox(reader.GetFloat(7), reader.GetFloat(8), reader.GetFloat(9), reader.GetFloat(10)),
                reader.IsDBNull(16) ? null : FromBytes((byte[])reader[16]));
            if (group.Deduplicator.IsDuplicateAndAdd(signature, reader.GetInt64(3), reader.GetString(4))) continue;
            group.Faces.Add(new UnassignedFaceRecord(
                reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt32(6),
                signature.Box, reader.GetFloat(11), personId, group.Name));
        }
        var suggestions = groups.Select(pair => new SuggestedPersonGroupRecord(pair.Key, pair.Value.Name, pair.Value.Faces))
            .Where(group => group.Faces.Count > 0).OrderByDescending(group => group.Faces.Count);
        reader.Close();
        var conflicts = ReadAssignmentConflictGroup(modelVersion);
        return conflicts.Faces.Count > 0 ? suggestions.Prepend(conflicts).ToArray() : suggestions.ToArray();
    }

    private SuggestedPersonGroupRecord ReadAssignmentConflictGroup(string? modelVersion)
    {
        using var command = database.Command($$"""
            WITH decisions AS (
                SELECT face_id,MAX(id) AS id FROM face_corrections
                WHERE action IN ('model_conflict_resolved','model_conflict_reopened') GROUP BY face_id
            ), conflicts AS (
                SELECT c.face_id,MAX(c.id) AS id FROM face_corrections c
                JOIN face_person_assignments a ON a.face_id=c.face_id AND a.state='confirmed'
                WHERE c.action='model_conflict_detected' AND c.old_person_id=a.person_id AND c.created_utc>=a.updated_utc
                GROUP BY c.face_id
            )
            SELECT f.id,f.image_id,i.path,i.thumb_path,f.ordinal,f.box_x,f.box_y,f.box_width,f.box_height,f.confidence,
                   manual.id,manual.display_name,suggested.id,suggested.display_name
            FROM conflicts x JOIN face_corrections c ON c.id=x.id
            JOIN detected_faces f ON f.id=x.face_id AND f.is_archived=0
            JOIN images i ON i.id=f.image_id AND i.status='active'
            JOIN people manual ON manual.id=c.old_person_id JOIN people suggested ON suggested.id=c.new_person_id
            LEFT JOIN decisions d ON d.face_id=f.id LEFT JOIN face_corrections state ON state.id=d.id
            WHERE COALESCE(state.action,'')<>'model_conflict_resolved' AND manual.id<>suggested.id
              AND ($model IS NULL OR f.model_version=$model)
              AND NOT EXISTS (SELECT 1 {{SameFaceSource}}
                AND (SELECT action FROM face_corrections dc WHERE dc.face_id=duplicate.id
                    AND dc.action IN ('model_conflict_resolved','model_conflict_reopened') ORDER BY dc.id DESC LIMIT 1)
                    ='model_conflict_resolved'
                AND (SELECT dc.id FROM face_corrections dc WHERE dc.face_id=duplicate.id
                    AND dc.action='model_conflict_detected' ORDER BY dc.id DESC LIMIT 1) IN (
                    SELECT dc.id FROM face_corrections dc WHERE dc.face_id=duplicate.id
                    AND dc.old_person_id=c.old_person_id AND dc.new_person_id=c.new_person_id))
            ORDER BY c.id DESC
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var faces = new List<UnassignedFaceRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            faces.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt32(4), new(reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)), reader.GetFloat(9),
                reader.GetInt64(12), reader.GetString(13), ManualPersonId: reader.GetInt64(10), ManualPersonName: reader.GetString(11)));
        return new(0, "冲突人脸", faces, IsAssignmentConflict: true);
    }

    public IReadOnlyList<UnassignedFaceRecord> GetPersonFaces(long personId, int limit = 500, string? modelVersion = null)
    {
        using var command = database.Command($$"""
            WITH person_faces AS (
                SELECT f.*,a.person_id,a.state
                FROM face_person_assignments a
                JOIN detected_faces f ON f.id=a.face_id
                JOIN images i ON i.id=f.image_id AND i.status='active'
                WHERE a.person_id=$person AND a.state IN ('confirmed','suggested')
                  AND ($model IS NULL OR f.model_version=$model)
                  AND (a.state='confirmed' OR {{ReviewedFaceCopy}})
            ), ranked_faces AS (
                SELECT f.*, ROW_NUMBER() OVER (
                    PARTITION BY f.model_version, COALESCE(NULLIF(i.sha256,''), printf('image:%d', i.id)), f.ordinal
                    ORDER BY CASE WHEN f.state='confirmed' THEN 0 ELSE 1 END, f.id) AS duplicate_rank
                FROM person_faces f JOIN images i ON i.id=f.image_id AND i.status='active'
            )
            SELECT f.id, f.image_id, i.path, i.thumb_path, f.ordinal,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence,
                   f.person_id,
                   p.display_name,
                   f.state,
                   i.sha256, i.ahash, i.width, i.height
            FROM ranked_faces f
            JOIN images i ON i.id=f.image_id AND i.status='active'
            JOIN people p ON p.id=f.person_id
            WHERE f.duplicate_rank=1
              AND ($model IS NULL OR f.model_version=$model)
            ORDER BY CASE f.state WHEN 'suggested' THEN 0 ELSE 1 END, f.created_utc DESC, f.id DESC
            LIMIT $limit
            """);
        command.Parameters.AddWithValue("$person", personId);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var requestedLimit = Math.Clamp(limit, 1, 5000);
        command.Parameters.AddWithValue("$limit", Math.Min(20000, requestedLimit * 4));
        var values = new List<UnassignedFaceRecord>();
        var deduplicator = new FaceSourceDeduplicator(collapseSameSourceIdentity: true);
        using var reader = command.ExecuteReader();
        while (reader.Read() && values.Count < requestedLimit)
        {
            if (deduplicator.IsDuplicateAndAdd(ReadSelectedFaceSignature(reader, 13), reader.GetInt64(1), reader.GetString(2))) continue;
            values.Add(new UnassignedFaceRecord(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4),
                new NormalizedFaceBox(reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)),
                reader.GetFloat(9), reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12)));
        }
        return values;
    }

    public IReadOnlyList<UnassignedFaceRecord> GetIgnoredFaces(int limit = 500, string? modelVersion = null)
    {
        using var command = database.Command("""
            WITH ranked_faces AS (
                SELECT f.*, ROW_NUMBER() OVER (
                    PARTITION BY f.model_version, COALESCE(NULLIF(i.sha256,''), printf('image:%d', i.id)), f.ordinal
                    ORDER BY f.id) AS duplicate_rank
                FROM detected_faces f JOIN images i ON i.id=f.image_id AND i.status='active'
                JOIN face_review_states ignored ON ignored.face_id=f.id AND ignored.state='ignored'
                WHERE f.is_archived=0 AND ($model IS NULL OR f.model_version=$model)
            )
            SELECT f.id, f.image_id, i.path, i.thumb_path, f.ordinal,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence,
                   i.sha256, i.ahash, i.width, i.height
            FROM face_review_states r
            JOIN ranked_faces f ON f.id=r.face_id AND f.duplicate_rank=1
            JOIN images i ON i.id=f.image_id AND i.status='active'
            WHERE r.state='ignored' AND ($model IS NULL OR f.model_version=$model)
            ORDER BY r.updated_utc DESC, f.id DESC
            LIMIT $limit
            """);
        var requestedLimit = Math.Clamp(limit, 1, 5000);
        command.Parameters.AddWithValue("$limit", Math.Min(20000, requestedLimit * 4));
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var values = new List<UnassignedFaceRecord>();
        var deduplicator = new FaceSourceDeduplicator();
        using var reader = command.ExecuteReader();
        while (reader.Read() && values.Count < requestedLimit)
        {
            if (deduplicator.IsDuplicateAndAdd(ReadSelectedFaceSignature(reader, 10))) continue;
            values.Add(new UnassignedFaceRecord(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4),
                new NormalizedFaceBox(reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)),
                reader.GetFloat(9)));
        }
        return values;
    }

    public IReadOnlyList<FaceEmbeddingRecord> GetEmbeddingsForMatching(string? modelVersion = null, string? ownerKey = null)
    {
        using var command = database.Command($$"""
            WITH shared_confirmed AS (
                SELECT f2.image_id, f2.ordinal, MIN(a2.person_id) AS person_id
                FROM detected_faces f2
                JOIN face_person_assignments a2 ON a2.face_id=f2.id AND a2.state='confirmed' AND f2.is_archived=0
                GROUP BY f2.image_id, f2.ordinal
            ), conflict_decisions AS (
                SELECT face_id,MAX(id) AS id FROM face_corrections
                WHERE action IN ('model_conflict_resolved','model_conflict_reopened') GROUP BY face_id
            )
            SELECT f.id, f.image_id, f.model_version,
                   COALESCE(a.person_id, shared.person_id) AS person_id,
                   CASE WHEN a.state='confirmed' OR shared.person_id IS NOT NULL THEN 'confirmed' ELSE a.state END AS state,
                   f.embedding,
                   i.sha256, i.ahash, i.width, i.height,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence,COALESCE(owner.owner_key,'local'),
                   COALESCE(a.state='confirmed',0), COALESCE(decision.action='model_conflict_resolved',0)
            FROM detected_faces f
            JOIN images i ON i.id=f.image_id AND i.status='active'
            LEFT JOIN sync_image_owners owner ON owner.image_id=f.image_id
            LEFT JOIN face_person_assignments a ON a.face_id=f.id
            LEFT JOIN shared_confirmed shared ON shared.image_id=f.image_id AND shared.ordinal=f.ordinal
            LEFT JOIN conflict_decisions review ON review.face_id=f.id
            LEFT JOIN face_corrections decision ON decision.id=review.id
            LEFT JOIN face_review_states r ON r.face_id=f.id
            WHERE f.is_archived=0 AND f.embedding IS NOT NULL AND r.face_id IS NULL
              AND ($model IS NULL OR f.model_version=$model)
              AND ($owner IS NULL OR owner.owner_key=$owner)
              AND (a.face_id IS NULL OR a.state IN ('suggested','confirmed') OR shared.person_id IS NOT NULL)
              AND (a.state='confirmed' OR shared.person_id IS NOT NULL OR {{ReviewedFaceCopy}})
            ORDER BY f.id
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var values = new List<FaceEmbeddingRecord>();
        command.Parameters.AddWithValue("$owner", (object?)ownerKey ?? DBNull.Value);
        var deduplicators = new Dictionary<string, FaceSourceDeduplicator>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var signature = ReadFaceSourceSignature(reader, 6);
            var owner = reader.GetString(15);
            if (!deduplicators.TryGetValue(owner, out var deduplicator))
                deduplicators.Add(owner, deduplicator = new FaceSourceDeduplicator());
            if (deduplicator.IsDuplicateAndAdd(signature)) continue;
            values.Add(new FaceEmbeddingRecord(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), FromBytes((byte[])reader[5]),
                reader.GetFloat(14), reader.GetFloat(12) * reader.GetFloat(13), reader.GetBoolean(16), reader.GetBoolean(17)));
        }
        return values;
    }

    public IReadOnlyDictionary<long, float[]> GetFaceEmbeddings(IEnumerable<long> faceIds)
    {
        var ids = faceIds.Distinct().ToArray();
        var result = new Dictionary<long, float[]>();
        foreach (var batch in ids.Chunk(400))
        {
            var names = batch.Select((_, index) => $"$face{index}").ToArray();
            using var command = database.Command($"SELECT id,embedding FROM detected_faces WHERE is_archived=0 AND embedding IS NOT NULL AND id IN ({string.Join(',', names)})");
            for (var index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(names[index], batch[index]);
            using var reader = command.ExecuteReader();
            while (reader.Read()) result[reader.GetInt64(0)] = FromBytes((byte[])reader[1]);
        }
        return result;
    }

    public IReadOnlyList<UnassignedFaceRecord> OrderByFeature(IReadOnlyList<UnassignedFaceRecord> faces) =>
        FaceFeatureOrderer.Order(faces, GetFaceEmbeddings(faces.Select(face => face.FaceId)));

    public IReadOnlyList<RejectedFaceEmbeddingRecord> GetRejectedFaceEmbeddings(string? modelVersion = null, string? ownerKey = null)
    {
        using var command = database.Command("""
            SELECT f.id, f.image_id, f.model_version, r.person_id, f.embedding,f.confidence,f.box_width*f.box_height
            FROM face_person_rejections r
            JOIN detected_faces f ON f.id=r.face_id
            JOIN images i ON i.id=f.image_id AND i.status='active'
            WHERE f.is_archived=0 AND f.embedding IS NOT NULL AND ($model IS NULL OR f.model_version=$model)
                AND ($owner IS NULL OR EXISTS(SELECT 1 FROM sync_image_owners o WHERE o.image_id=f.image_id AND o.owner_key=$owner))
            ORDER BY r.person_id, r.face_id
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var values = new List<RejectedFaceEmbeddingRecord>();
        command.Parameters.AddWithValue("$owner", (object?)ownerKey ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        while (reader.Read()) values.Add(new RejectedFaceEmbeddingRecord(reader.GetInt64(0), reader.GetInt64(1),
            reader.GetString(2), reader.GetInt64(3), FromBytes((byte[])reader[4]), reader.GetFloat(5), reader.GetFloat(6)));
        return values;
    }

    public IReadOnlyList<TrainedFacePrototype> GetTrainedFacePrototypes(string modelVersion)
    {
        using var command = database.Command("""
            SELECT person_id,centroid,threshold,sample_count
            FROM face_person_prototypes WHERE model_version=$model ORDER BY person_id
            """);
        command.Parameters.AddWithValue("$model", modelVersion);
        using var reader = command.ExecuteReader();
        var values = new List<TrainedFacePrototype>();
        while (reader.Read()) values.Add(new TrainedFacePrototype(reader.GetInt64(0),
            FromBytes((byte[])reader[1]), reader.GetDouble(2), reader.GetInt32(3)));
        return values;
    }

    public IReadOnlyDictionary<long, string> GetTrainingLeakageGroups(IEnumerable<long> imageIds)
    {
        var ids = imageIds.Distinct().ToArray();
        var result = new Dictionary<long, string>();
        foreach (var batch in ids.Chunk(400))
        {
            var names = batch.Select((_, index) => $"$id{index}").ToArray();
            using var command = database.Command($"""
                SELECT i.id,i.sha256,bgm.group_id
                FROM images i
                LEFT JOIN burst_group_members bgm ON bgm.image_id=i.id
                WHERE i.id IN ({string.Join(',', names)})
                """);
            for (var index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(names[index], batch[index]);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var imageId = reader.GetInt64(0);
                result[imageId] = !reader.IsDBNull(2) ? $"burst:{reader.GetInt64(2)}"
                    : !reader.IsDBNull(1) && !string.IsNullOrWhiteSpace(reader.GetString(1)) ? $"sha256:{reader.GetString(1)}"
                    : $"image:{imageId}";
            }
        }
        return result;
    }

    public IReadOnlyList<VideoTrainingFaceRecord> GetVideoTrainingFaces(string? modelVersion = null)
    {
        using var command = database.Command("""
            SELECT DISTINCT vf.id,vf.video_id,vf.assigned_person_id,'positive',vf.embedding,vf.confidence,vf.box_width*vf.box_height
            FROM video_detected_faces vf JOIN videos v ON v.content_id=vf.video_id AND v.status='active'
            WHERE ($model IS NULL OR vf.model_version=$model) AND vf.assignment_state='confirmed' AND vf.assigned_person_id IS NOT NULL AND vf.embedding IS NOT NULL
            UNION ALL
            SELECT DISTINCT vf.id,vf.video_id,r.person_id,'negative',vf.embedding,vf.confidence,vf.box_width*vf.box_height
            FROM video_face_person_rejections r
            JOIN video_detected_faces vf ON vf.id=r.video_face_id
            JOIN videos v ON v.content_id=vf.video_id AND v.status='active'
            WHERE ($model IS NULL OR vf.model_version=$model) AND vf.embedding IS NOT NULL
            ORDER BY 2,1,3
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var result = new List<VideoTrainingFaceRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.GetString(3), FromBytes((byte[])reader[4]), reader.GetFloat(5), reader.GetFloat(6)));
        return result;
    }

    public double? GetFaceMatchThreshold(string modelVersion)
    {
        using var command = database.Command("SELECT match_threshold FROM face_model_settings WHERE model_version=$version");
        command.Parameters.AddWithValue("$version", modelVersion);
        return command.ExecuteScalar() is { } value ? Convert.ToDouble(value) : null;
    }

    public IReadOnlyDictionary<long, FaceLearnedPolicy> GetLearnedFacePolicies(string modelVersion)
    {
        using var command = database.Command("""
            SELECT person_id,artifact_id,model_version,prototype,match_threshold
            FROM face_person_policies WHERE model_version=$model
            """);
        command.Parameters.AddWithValue("$model", modelVersion);
        var values = new Dictionary<long, FaceLearnedPolicy>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var value = new FaceLearnedPolicy(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                FromBytes((byte[])reader[3]), reader.GetDouble(4));
            values[value.PersonId] = value;
        }
        return values;
    }

    public float[]? GetActiveFaceAdapter(string modelVersion, string? ownerKey = null)
    {
        using var command = database.Command("""
            SELECT artifact_json FROM face_training_artifacts
            WHERE state='active' AND model_version=$model
                AND ($owner IS NULL OR endpoint NOT LIKE 'source:%' OR endpoint=$source)
            ORDER BY applied_utc DESC LIMIT 1
            """);
        command.Parameters.AddWithValue("$model", modelVersion);
        command.Parameters.AddWithValue("$owner", (object?)ownerKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$source", ownerKey?.StartsWith("publisher:", StringComparison.Ordinal) == true
            ? "source:" + ownerKey[10..] : DBNull.Value);
        if (command.ExecuteScalar() is not string json) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("adapter", out var adapter) ||
                !adapter.TryGetProperty("weights", out var weights) || weights.ValueKind != JsonValueKind.Array) return null;
            var values = weights.EnumerateArray().Select(value => value.GetSingle()).ToArray();
            return values.Length > 0 && values.All(float.IsFinite) ? values : null;
        }
        catch (JsonException) { return null; }
    }

    public string GetActiveFaceAdapterVersion(string modelVersion)
    {
        using var command = database.Command("SELECT artifact_id FROM face_training_artifacts WHERE state='active' AND model_version=$model ORDER BY applied_utc DESC LIMIT 1");
        command.Parameters.AddWithValue("$model", modelVersion);
        return command.ExecuteScalar() as string ?? "none";
    }

    public void ApplyLearnedFaceArtifact(string artifactId, string datasetId, string endpoint, string modelVersion,
        string artifactJson, double falseAcceptRate, double falseRejectRate,
        IReadOnlyCollection<FaceLearnedPolicy> policies, SqliteTransaction? externalTransaction = null,
        IReadOnlyCollection<long>? replacePeople = null)
    {
        using var ownedTransaction = externalTransaction is null ? database.BeginTransaction() : null;
        var transaction = externalTransaction ?? ownedTransaction!;
        ValidateStoredTrainingModel(artifactId, modelVersion, transaction);
        using (var supersede = database.Command("UPDATE face_training_artifacts SET state='superseded' WHERE state='active' AND model_version=$model AND ($all=1 OR endpoint=$endpoint)"))
        {
            supersede.Transaction = transaction; supersede.Parameters.AddWithValue("$model", modelVersion);
            supersede.Parameters.AddWithValue("$all", replacePeople is null ? 1 : 0);
            supersede.Parameters.AddWithValue("$endpoint", endpoint); supersede.ExecuteNonQuery();
        }
        using (var artifact = database.Command("""
            INSERT INTO face_training_artifacts(artifact_id,dataset_id,endpoint,model_version,artifact_json,
                false_accept_rate,false_reject_rate,state,created_utc,applied_utc)
            VALUES($id,$dataset,$endpoint,$model,$json,$far,$frr,'active',$now,$now)
            ON CONFLICT(artifact_id) DO UPDATE SET state='active',applied_utc=excluded.applied_utc
            """))
        {
            artifact.Transaction = transaction;
            artifact.Parameters.AddWithValue("$id", artifactId); artifact.Parameters.AddWithValue("$dataset", datasetId);
            artifact.Parameters.AddWithValue("$endpoint", endpoint); artifact.Parameters.AddWithValue("$model", modelVersion);
            artifact.Parameters.AddWithValue("$json", artifactJson); artifact.Parameters.AddWithValue("$far", falseAcceptRate);
            artifact.Parameters.AddWithValue("$frr", falseRejectRate); artifact.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            artifact.ExecuteNonQuery();
        }
        using (var clear = database.Command("""
            DELETE FROM face_person_policies WHERE
                (model_version=$model AND ($all=1 OR person_id IN (SELECT value FROM json_each($replace))))
                OR person_id IN (SELECT value FROM json_each($applied))
            """))
        {
            clear.Transaction = transaction; clear.Parameters.AddWithValue("$model", modelVersion);
            clear.Parameters.AddWithValue("$all", replacePeople is null ? 1 : 0);
            clear.Parameters.AddWithValue("$replace", JsonSerializer.Serialize(replacePeople ?? []));
            clear.Parameters.AddWithValue("$applied", JsonSerializer.Serialize(policies.Select(value => value.PersonId)));
            clear.ExecuteNonQuery();
        }
        foreach (var policy in policies)
        {
            using var insert = database.Command("""
                INSERT INTO face_person_policies(person_id,artifact_id,model_version,prototype,match_threshold,updated_utc)
                VALUES($person,$artifact,$model,$prototype,$threshold,$now)
                """);
            insert.Transaction = transaction;
            insert.Parameters.AddWithValue("$person", policy.PersonId); insert.Parameters.AddWithValue("$artifact", artifactId);
            insert.Parameters.AddWithValue("$model", modelVersion); insert.Parameters.AddWithValue("$prototype", ToBytes(policy.Prototype));
            insert.Parameters.AddWithValue("$threshold", policy.MatchThreshold); insert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            insert.ExecuteNonQuery();
        }
        ownedTransaction?.Commit();
    }

    public (string ArtifactId, string DatasetId, string Endpoint, string ModelVersion, string Json,
        double FalseAcceptRate, double FalseRejectRate)? GetPreviousLearnedFaceArtifact()
    {
        using var command = database.Command("""
            SELECT artifact_id,dataset_id,endpoint,model_version,artifact_json,false_accept_rate,false_reject_rate
            FROM face_training_artifacts WHERE state='superseded'
                AND CASE WHEN json_valid(artifact_json) THEN
                    COALESCE(json_type(artifact_json,'$.people'),json_type(artifact_json,'$.People'))='array' ELSE 0 END
            ORDER BY applied_utc DESC,created_utc DESC LIMIT 1
            """);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetDouble(5), reader.GetDouble(6)) : null;
    }

    public void SaveFaceMatchThreshold(string modelVersion, double threshold, int samePairs, int differentPairs)
    {
        if (string.IsNullOrWhiteSpace(modelVersion)) throw new ArgumentException("Model version is required.", nameof(modelVersion));
        if (threshold is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(threshold));
        using var command = database.Command("""
            INSERT INTO face_model_settings(model_version,match_threshold,calibrated_same_pairs,calibrated_different_pairs,updated_utc)
            VALUES($version,$threshold,$same,$different,$now)
            ON CONFLICT(model_version) DO UPDATE SET match_threshold=excluded.match_threshold,
                calibrated_same_pairs=excluded.calibrated_same_pairs,
                calibrated_different_pairs=excluded.calibrated_different_pairs,updated_utc=excluded.updated_utc
            """);
        command.Parameters.AddWithValue("$version", modelVersion);
        command.Parameters.AddWithValue("$threshold", threshold);
        command.Parameters.AddWithValue("$same", Math.Max(0, samePairs));
        command.Parameters.AddWithValue("$different", Math.Max(0, differentPairs));
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        command.ExecuteNonQuery();
    }

    public void ReplaceCandidateClusters(string modelVersion, IReadOnlyList<CandidateClusterDraft> clusters, string? expectedEpoch = null)
    {
        using var transaction = database.BeginTransaction();
        if (expectedEpoch is not null)
        {
            using var epoch = database.Command("SELECT epoch FROM mirror_revision WHERE id=1"); epoch.Transaction = transaction;
            if (epoch.ExecuteScalar() as string != expectedEpoch) throw new InvalidOperationException("space_epoch_reset_required");
        }
        using (var clear = database.Command("DELETE FROM face_candidate_clusters WHERE model_version=$version"))
        {
            clear.Transaction = transaction;
            clear.Parameters.AddWithValue("$version", modelVersion);
            clear.ExecuteNonQuery();
        }
        foreach (var cluster in clusters.Where(value => value.Members.Count >= 2))
        {
            using var insertCluster = database.Command("""
                INSERT INTO face_candidate_clusters(model_version, created_utc)
                VALUES($version,$now); SELECT last_insert_rowid();
                """);
            insertCluster.Transaction = transaction;
            insertCluster.Parameters.AddWithValue("$version", modelVersion);
            insertCluster.Parameters.AddWithValue("$now", Format(DateTime.UtcNow));
            var clusterId = (long)insertCluster.ExecuteScalar()!;
            foreach (var member in cluster.Members)
            {
                using var insertMember = database.Command("""
                    INSERT INTO face_candidate_members(cluster_id, face_id, similarity)
                    VALUES($cluster,$face,$similarity)
                    """);
                insertMember.Transaction = transaction;
                insertMember.Parameters.AddWithValue("$cluster", clusterId);
                insertMember.Parameters.AddWithValue("$face", member.FaceId);
                insertMember.Parameters.AddWithValue("$similarity", member.Similarity);
                insertMember.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    public IReadOnlyList<FaceCandidateClusterRecord> GetCandidateClusters(string? modelVersion = null)
    {
        using var command = database.Command($$"""
            SELECT c.id, c.model_version, f.id, f.image_id, i.path, i.thumb_path, f.ordinal,
                   f.box_x, f.box_y, f.box_width, f.box_height, f.confidence,
                   i.sha256, i.ahash, i.width, i.height
            FROM face_candidate_clusters c
            JOIN face_candidate_members m ON m.cluster_id=c.id
            JOIN detected_faces f ON f.id=m.face_id
            JOIN images i ON i.id=f.image_id AND i.status='active'
            LEFT JOIN face_person_assignments a ON a.face_id=f.id
            LEFT JOIN face_review_states r ON r.face_id=f.id
            WHERE a.face_id IS NULL AND r.face_id IS NULL AND f.is_archived=0
              AND {{ReviewedFaceCopy}}
              AND f.model_version=c.model_version
              AND ($model IS NULL OR c.model_version=$model)
              AND NOT EXISTS (
                  SELECT 1 FROM detected_faces sf
                  LEFT JOIN face_person_assignments sa ON sa.face_id=sf.id
                  LEFT JOIN face_review_states sr ON sr.face_id=sf.id
                  WHERE sf.image_id=f.image_id AND sf.ordinal=f.ordinal
                    AND sf.model_version=f.model_version
                    AND (sa.face_id IS NOT NULL OR sr.face_id IS NOT NULL))
            ORDER BY c.id, m.similarity DESC, f.id
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        var groups = new Dictionary<long, (string Version, List<UnassignedFaceRecord> Faces)>();
        var deduplicators = new Dictionary<long, FaceSourceDeduplicator>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var clusterId = reader.GetInt64(0);
            if (!groups.TryGetValue(clusterId, out var group))
            {
                group = (reader.GetString(1), []);
                groups.Add(clusterId, group);
                deduplicators.Add(clusterId, new FaceSourceDeduplicator(collapseSameSourceIdentity: true));
            }
            var signature = new FaceSourceSignature(
                reader.IsDBNull(12) ? null : reader.GetString(12), reader.GetInt64(13),
                reader.GetInt32(14), reader.GetInt32(15),
                new NormalizedFaceBox(reader.GetFloat(7), reader.GetFloat(8), reader.GetFloat(9), reader.GetFloat(10)));
            if (deduplicators[clusterId].IsDuplicateAndAdd(signature, reader.GetInt64(3), reader.GetString(4))) continue;
            group.Faces.Add(new UnassignedFaceRecord(
                reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt32(6),
                new NormalizedFaceBox(reader.GetFloat(7), reader.GetFloat(8), reader.GetFloat(9), reader.GetFloat(10)),
                reader.GetFloat(11)));
        }
        return groups.Where(pair => pair.Value.Faces.Count >= 2)
            .Select(pair => new FaceCandidateClusterRecord(pair.Key, pair.Value.Version, pair.Value.Faces)).ToArray();
    }

    private static FaceSourceSignature ReadFaceSourceSignature(SqliteDataReader reader, int offset) => new(
        reader.IsDBNull(offset) ? null : reader.GetString(offset), reader.GetInt64(offset + 1),
        reader.GetInt32(offset + 2), reader.GetInt32(offset + 3),
        new NormalizedFaceBox(reader.GetFloat(offset + 4), reader.GetFloat(offset + 5),
            reader.GetFloat(offset + 6), reader.GetFloat(offset + 7)));

    private static FaceSourceSignature ReadSelectedFaceSignature(SqliteDataReader reader, int signatureOffset) => new(
        reader.IsDBNull(signatureOffset) ? null : reader.GetString(signatureOffset),
        reader.GetInt64(signatureOffset + 1), reader.GetInt32(signatureOffset + 2),
        reader.GetInt32(signatureOffset + 3),
        new NormalizedFaceBox(reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)));

    private static bool IsDuplicateFaceSource(FaceSourceSignature left, FaceSourceSignature right)
    {
        var sameImage = !string.IsNullOrWhiteSpace(left.Sha256) &&
                        string.Equals(left.Sha256, right.Sha256, StringComparison.OrdinalIgnoreCase);
        var sameVisual = left.AverageHash != 0 && left.AverageHash == right.AverageHash &&
                         left.Width == right.Width && left.Height == right.Height;
        return (sameImage || sameVisual) && IntersectionOverUnion(left.Box, right.Box) >= 0.90;
    }

    private static double IntersectionOverUnion(NormalizedFaceBox left, NormalizedFaceBox right)
    {
        var intersectionWidth = Math.Max(0, Math.Min(left.X + left.Width, right.X + right.Width) - Math.Max(left.X, right.X));
        var intersectionHeight = Math.Max(0, Math.Min(left.Y + left.Height, right.Y + right.Height) - Math.Max(left.Y, right.Y));
        var intersection = intersectionWidth * intersectionHeight;
        var union = left.Width * left.Height + right.Width * right.Height - intersection;
        return union <= 0 ? 0 : intersection / union;
    }

    private sealed record FaceSourceSignature(string? Sha256, long AverageHash, int Width, int Height,
        NormalizedFaceBox Box, float[]? Embedding = null);

    private sealed class FaceSourceDeduplicator
    {
        private readonly bool _collapseSameSourceIdentity;
        private readonly HashSet<long> _imageIds = [];
        private readonly HashSet<string> _sourceHashes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sourceNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<FaceSourceSignature>> _bySha256 = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(long Hash, int Width, int Height), List<FaceSourceSignature>> _byVisual = [];
        private readonly List<FaceSourceSignature> _withEmbedding = [];

        public FaceSourceDeduplicator(bool collapseSameSourceIdentity = false) =>
            _collapseSameSourceIdentity = collapseSameSourceIdentity;

        public bool IsDuplicateAndAdd(FaceSourceSignature signature, long? imageId = null, string? path = null)
        {
            var sourceName = string.IsNullOrWhiteSpace(path) ? null : Path.GetFileName(path);
            if (_collapseSameSourceIdentity &&
                ((imageId is long id && _imageIds.Contains(id)) ||
                 (!string.IsNullOrWhiteSpace(signature.Sha256) && _sourceHashes.Contains(signature.Sha256)) ||
                 (!string.IsNullOrWhiteSpace(sourceName) && _sourceNames.Contains(sourceName)))) return true;

            if (!string.IsNullOrWhiteSpace(signature.Sha256) &&
                ContainsDuplicate(_bySha256.GetValueOrDefault(signature.Sha256), signature)) return true;
            var visualKey = (signature.AverageHash, signature.Width, signature.Height);
            if (signature.AverageHash != 0 &&
                ContainsDuplicate(_byVisual.GetValueOrDefault(visualKey), signature)) return true;
            if (signature.AverageHash != 0 && signature.Embedding is { Length: > 0 } &&
                _withEmbedding.Any(existing => IsNearDuplicateFaceSource(existing, signature))) return true;

            if (!string.IsNullOrWhiteSpace(signature.Sha256))
                Add(_bySha256, signature.Sha256, signature);
            if (signature.AverageHash != 0)
                Add(_byVisual, visualKey, signature);
            if (signature.Embedding is { Length: > 0 }) _withEmbedding.Add(signature);
            if (_collapseSameSourceIdentity)
            {
                if (imageId is long sourceImageId) _imageIds.Add(sourceImageId);
                if (!string.IsNullOrWhiteSpace(signature.Sha256)) _sourceHashes.Add(signature.Sha256);
                if (!string.IsNullOrWhiteSpace(sourceName)) _sourceNames.Add(sourceName);
            }
            return false;
        }

        private static bool ContainsDuplicate(List<FaceSourceSignature>? values, FaceSourceSignature candidate) =>
            values is not null && values.Any(existing => IsDuplicateFaceSource(existing, candidate));

        private static void Add<TKey>(Dictionary<TKey, List<FaceSourceSignature>> index, TKey key,
            FaceSourceSignature value) where TKey : notnull
        {
            if (!index.TryGetValue(key, out var values)) index.Add(key, values = []);
            values.Add(value);
        }
    }

    private static bool IsNearDuplicateFaceSource(FaceSourceSignature left, FaceSourceSignature right)
    {
        if (left.AverageHash == 0 || right.AverageHash == 0 ||
            left.Embedding is not { Length: > 0 } leftEmbedding ||
            right.Embedding is not { Length: > 0 } rightEmbedding) return false;
        if (HammingDistance(left.AverageHash, right.AverageHash) > 1) return false;
        var leftAspect = left.Height == 0 ? 0 : (double)left.Width / left.Height;
        var rightAspect = right.Height == 0 ? 0 : (double)right.Width / right.Height;
        if (leftAspect <= 0 || rightAspect <= 0 || Math.Abs(leftAspect - rightAspect) / leftAspect > 0.01) return false;
        return IntersectionOverUnion(left.Box, right.Box) >= 0.75 &&
               CosineSimilarity(leftEmbedding, rightEmbedding) >= 0.99;
    }

    private static int HammingDistance(long left, long right) =>
        System.Numerics.BitOperations.PopCount(unchecked((ulong)(left ^ right)));

    private static double CosineSimilarity(IReadOnlyList<float> left, IReadOnlyList<float> right)
    {
        var length = Math.Min(left.Count, right.Count);
        double dot = 0, leftNorm = 0, rightNorm = 0;
        for (var index = 0; index < length; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }
        return length == 0 || leftNorm <= 0 || rightNorm <= 0 ? -1 : dot / Math.Sqrt(leftNorm * rightNorm);
    }

    public int GetIgnoredFaceCount(string? modelVersion = null)
    {
        using var command = database.Command("""
            SELECT COUNT(*) FROM face_review_states r
            JOIN detected_faces f ON f.id=r.face_id
            JOIN images i ON i.id=f.image_id AND i.status='active'
            WHERE r.state='ignored' AND ($model IS NULL OR f.model_version=$model)
            """);
        command.Parameters.AddWithValue("$model", (object?)modelVersion ?? DBNull.Value);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>Verifies exact face IDs without display pagination or duplicate-photo
    /// collapsing. UI collections intentionally show one representative per source
    /// photo, so they are not suitable for confirming a batch mutation.</summary>
    public IReadOnlySet<long> GetIgnoredFaceIds(IEnumerable<long> faceIds)
    {
        var ids = faceIds.Distinct().ToArray();
        var ignored = new HashSet<long>();
        const int batchSize = 400;
        for (var offset = 0; offset < ids.Length; offset += batchSize)
        {
            var batch = ids.Skip(offset).Take(batchSize).ToArray();
            var placeholders = Enumerable.Range(0, batch.Length).Select(index => $"$id{index}");
            using var command = database.Command($"SELECT face_id FROM face_review_states WHERE state='ignored' AND face_id IN ({string.Join(',', placeholders)})");
            for (var index = 0; index < batch.Length; index++) command.Parameters.AddWithValue($"$id{index}", batch[index]);
            using var reader = command.ExecuteReader();
            while (reader.Read()) ignored.Add(reader.GetInt64(0));
        }
        return ignored;
    }

    public void RemoveFaceFromCandidateCluster(long clusterId, long faceId)
    {
        using var command = database.Command("DELETE FROM face_candidate_members WHERE cluster_id=$cluster AND face_id=$face");
        command.Parameters.AddWithValue("$cluster", clusterId);
        command.Parameters.AddWithValue("$face", faceId);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<ImageFaceRecord> GetFaces(long imageId)
    {
        using var command = database.Command("""
            SELECT f.id, f.ordinal, f.box_x, f.box_y, f.box_width, f.box_height, f.confidence,
                   a.person_id, p.display_name, a.state
            FROM detected_faces f
            LEFT JOIN face_person_assignments a ON a.face_id=f.id
            LEFT JOIN people p ON p.id=a.person_id
            WHERE f.is_archived=0 AND f.image_id=$image
            ORDER BY f.ordinal
            """);
        command.Parameters.AddWithValue("$image", imageId);
        var faces = new List<ImageFaceRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) faces.Add(new ImageFaceRecord(
            reader.GetInt64(0), reader.GetInt32(1),
            new NormalizedFaceBox(reader.GetFloat(2), reader.GetFloat(3), reader.GetFloat(4), reader.GetFloat(5)),
            reader.GetFloat(6), reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9)));
        return faces;
    }

    public IReadOnlyList<FaceVectorBackfillSource> GetFaceSources(string modelVersion)
    {
        using var command = database.Command("""
            SELECT f.id,f.image_id,i.path,f.ordinal,f.box_x,f.box_y,f.box_width,f.box_height,f.confidence
            FROM detected_faces f JOIN images i ON i.id=f.image_id
            WHERE f.is_archived=0 AND f.model_version=$model AND i.status='active'
            ORDER BY f.image_id,f.ordinal
            """);
        command.Parameters.AddWithValue("$model", modelVersion);
        var result = new List<FaceVectorBackfillSource>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(new FaceVectorBackfillSource(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
            reader.GetInt32(3), new NormalizedFaceBox(reader.GetFloat(4), reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7)), reader.GetFloat(8)));
        return result;
    }

    public IReadOnlyList<string> GetFaceModelVersions()
    {
        using var command = database.Command("SELECT DISTINCT model_version FROM detected_faces WHERE is_archived=0 ORDER BY model_version");
        using var reader = command.ExecuteReader();
        var versions = new List<string>();
        while (reader.Read()) versions.Add(reader.GetString(0));
        return versions;
    }

    /// <summary>Returns model versions and row counts in one indexed query.</summary>
    public IReadOnlyList<(string Version, int Count)> GetFaceModelVersionCounts()
    {
        using var command = database.Command("""
            SELECT model_version, COUNT(*)
            FROM detected_faces WHERE is_archived=0
            GROUP BY model_version
            ORDER BY model_version
            """);
        using var reader = command.ExecuteReader();
        var result = new List<(string Version, int Count)>();
        while (reader.Read()) result.Add((reader.GetString(0), reader.GetInt32(1)));
        return result;
    }

    public int GetFaceEmbeddingCount(string modelVersion)
    {
        using var command = database.Command("SELECT COUNT(*) FROM detected_faces WHERE is_archived=0 AND model_version=$model AND embedding IS NOT NULL");
        command.Parameters.AddWithValue("$model", modelVersion);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public int GetMissingFaceEmbeddingCount(string sourceModelVersion, string targetModelVersion)
    {
        using var command = database.Command("""
            SELECT COUNT(*)
            FROM detected_faces target
            JOIN images i ON i.id=target.image_id AND i.status='active'
            WHERE target.model_version=$target AND target.embedding IS NULL
            """);
        command.Parameters.AddWithValue("$source", sourceModelVersion);
        command.Parameters.AddWithValue("$target", targetModelVersion);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>Reads vectors for an immutable evaluation snapshot from one model version.
    /// The snapshot member's source face is joined by image and ordinal, so model-specific
    /// vectors can never be mixed or silently reused across versions.</summary>
    public IReadOnlyList<FaceSnapshotModelSample> GetSnapshotModelSamples(string snapshotId, string modelVersion)
    {
        using var command = database.Command("""
            SELECT m.face_id,m.person_id,m.partition,m.leakage_group,target.embedding
            FROM face_dataset_members m
            JOIN detected_faces source ON source.id=m.face_id
            JOIN detected_faces target ON target.image_id=source.image_id
                AND target.ordinal=source.ordinal AND target.model_version=$model
            WHERE m.snapshot_id=$snapshot AND target.embedding IS NOT NULL
            ORDER BY m.sample_key
            """);
        command.Parameters.AddWithValue("$snapshot", snapshotId);
        command.Parameters.AddWithValue("$model", modelVersion);
        using var reader = command.ExecuteReader();
        var result = new List<FaceSnapshotModelSample>();
        while (reader.Read())
        {
            var bytes = (byte[])reader[4];
            var embedding = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, embedding, 0, bytes.Length);
            result.Add(new FaceSnapshotModelSample(reader.GetInt64(0), reader.GetInt64(1),
                reader.GetString(2), reader.GetString(3), embedding));
        }
        return result;
    }

    public int SaveBackfilledEmbeddings(string sourceModelVersion, string targetModelVersion,
        IReadOnlyList<(FaceVectorBackfillSource Source, float[] Embedding)> values)
    {
        if (values.Count == 0) return 0;
        using var transaction = database.BeginTransaction();
        var saved = 0;
        foreach (var value in values)
        {
            using var insert = database.Command("""
                INSERT INTO detected_faces(image_id,model_version,ordinal,box_x,box_y,box_width,box_height,confidence,created_utc)
                VALUES($image,$model,$ordinal,$x,$y,$w,$h,$confidence,$created)
                ON CONFLICT(image_id,model_version,ordinal) DO UPDATE SET embedding=NULL,box_x=excluded.box_x,box_y=excluded.box_y,
                    box_width=excluded.box_width,box_height=excluded.box_height,confidence=excluded.confidence
                """);
            insert.Transaction = transaction;
            insert.Parameters.AddWithValue("$image", value.Source.ImageId);
            insert.Parameters.AddWithValue("$model", targetModelVersion);
            insert.Parameters.AddWithValue("$ordinal", value.Source.Ordinal);
            insert.Parameters.AddWithValue("$x", value.Source.Box.X); insert.Parameters.AddWithValue("$y", value.Source.Box.Y);
            insert.Parameters.AddWithValue("$w", value.Source.Box.Width); insert.Parameters.AddWithValue("$h", value.Source.Box.Height);
            insert.Parameters.AddWithValue("$confidence", value.Source.Confidence); insert.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
            insert.ExecuteNonQuery();
            using var update = database.Command("UPDATE detected_faces SET embedding=$embedding WHERE image_id=$image AND model_version=$model AND ordinal=$ordinal");
            update.Transaction = transaction; update.Parameters.Add("$embedding", Microsoft.Data.Sqlite.SqliteType.Blob).Value = ToBytes(value.Embedding);
            update.Parameters.AddWithValue("$image", value.Source.ImageId); update.Parameters.AddWithValue("$model", targetModelVersion); update.Parameters.AddWithValue("$ordinal", value.Source.Ordinal); update.ExecuteNonQuery();
            using var copy = database.Command("""
                INSERT OR IGNORE INTO face_person_assignments(face_id,person_id,state,confidence,assigned_by,updated_utc)
                SELECT target.id,a.person_id,a.state,a.confidence,a.assigned_by,a.updated_utc
                FROM detected_faces source JOIN face_person_assignments a ON a.face_id=source.id
                JOIN detected_faces target ON target.image_id=source.image_id AND target.ordinal=source.ordinal AND target.model_version=$target
                WHERE source.id=$source AND source.model_version=$sourceModel
                """);
            copy.Transaction = transaction; copy.Parameters.AddWithValue("$target", targetModelVersion); copy.Parameters.AddWithValue("$source", value.Source.FaceId); copy.Parameters.AddWithValue("$sourceModel", sourceModelVersion); copy.ExecuteNonQuery();
            saved++;
        }
        transaction.Commit();
        return saved;
    }

    private void DeleteFaces(long imageId, string modelVersion, SqliteTransaction transaction)
    {
        using var command = database.Command("DELETE FROM detected_faces WHERE is_archived=0 AND image_id = $image_id AND model_version = $model_version");
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$image_id", imageId);
        command.Parameters.AddWithValue("$model_version", modelVersion);
        command.ExecuteNonQuery();
    }

    private void UpsertAnalysis(ImageRecord image, IImageFaceAnalyzer analyzer, string status,
        int faceCount, string? errorCode, SqliteTransaction transaction)
    {
        using var command = database.Command("""
            INSERT INTO vision_analyses
                (image_id, analyzer, model_version, source_file_size, source_modified_utc,
                 status, face_count, error_code, analyzed_utc)
            VALUES
                ($image_id, $analyzer, $model_version, $file_size, $modified_utc,
                 $status, $face_count, $error_code, $analyzed_utc)
            ON CONFLICT(image_id, analyzer) DO UPDATE SET
                model_version = excluded.model_version,
                source_file_size = excluded.source_file_size,
                source_modified_utc = excluded.source_modified_utc,
                status = excluded.status,
                face_count = excluded.face_count,
                error_code = excluded.error_code,
                analyzed_utc = excluded.analyzed_utc
            """);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$image_id", image.Id);
        command.Parameters.AddWithValue("$analyzer", analyzer.AnalyzerName);
        command.Parameters.AddWithValue("$model_version", analyzer.ModelVersion);
        command.Parameters.AddWithValue("$file_size", image.FileSize);
        command.Parameters.AddWithValue("$modified_utc", Format(image.ModifiedUtc));
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$face_count", faceCount);
        command.Parameters.AddWithValue("$error_code", (object?)errorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$analyzed_utc", Format(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    private static void Validate(FaceDetection face)
    {
        var box = face.Box;
        if (box.X < 0 || box.Y < 0 || box.Width <= 0 || box.Height <= 0 ||
            box.X + box.Width > 1.0001f || box.Y + box.Height > 1.0001f)
            throw new ArgumentOutOfRangeException(nameof(face), "Face boxes must use normalized image coordinates.");
    }

    private static byte[] ToBytes(IReadOnlyList<float> values)
    {
        var bytes = new byte[values.Count * sizeof(float)];
        for (var index = 0; index < values.Count; index++)
            BitConverter.TryWriteBytes(bytes.AsSpan(index * sizeof(float), sizeof(float)), values[index]);
        return bytes;
    }

    private static float[] FromBytes(byte[] bytes)
    {
        if (bytes.Length % sizeof(float) != 0) return [];
        var values = new float[bytes.Length / sizeof(float)];
        for (var index = 0; index < values.Length; index++)
            values[index] = BitConverter.ToSingle(bytes, index * sizeof(float));
        return values;
    }

    private static string Format(DateTime value) => value.ToUniversalTime().ToString("o");
    private static DateTime Parse(string value) => DateTime.Parse(
        value, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
}
