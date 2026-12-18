using Microsoft.Data.Sqlite;
using Picer.Core.Gateway;
using Picer.Core.Models;
using Picer.Core.Search;
using Picer.Core.People;

namespace Picer.Core.Data;

public sealed partial class PicerDatabase : IDisposable
{
    public const int CurrentSchemaVersion = 95;
    private readonly SqliteConnection _conn;
    private readonly string _connectionString;
    private readonly FileStream? _lifetimeLease;
    private readonly bool _isInMemory;
    private SqliteCommand? _imageInsertCommand;
    private SqliteCommand? _mirroredImageCommand;
    private SqliteCommand? _mirroredFaceCommand;
    private SqliteCommand? _mirroredFaceAssignmentCommand;
    private SqliteCommand? _imageUpdateCommand;
    internal string DatabasePath => _conn.DataSource;

    public PicerDatabase(string dbPath) : this(dbPath, staging: false) { }

    private PicerDatabase(string dbPath, bool staging, bool independent = false, bool readOnly = false)
    {
        _isInMemory = string.Equals(dbPath, ":memory:", StringComparison.Ordinal);
        var isNewDatabase = _isInMemory || !File.Exists(dbPath) || new FileInfo(dbPath).Length == 0;
        var dir = _isInMemory ? null : Path.GetDirectoryName(dbPath);
        if (!readOnly && !string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var startup = staging || _isInMemory ? null : DatabaseMigrationSafety.Enter(dbPath);
        if (!staging && !_isInMemory)
        {
            if (!independent) DatabaseMigrationSafety.Prepare(dbPath, CurrentSchemaVersion, stage =>
            {
                using var migrated = new PicerDatabase(stage, staging: true);
                using var integrity = migrated.Command("PRAGMA quick_check");
                if (!string.Equals(integrity.ExecuteScalar()?.ToString(), "ok", StringComparison.Ordinal))
                    throw new InvalidDataException("database_migration_integrity_failed");
                using var foreignKeys = migrated.Command("PRAGMA foreign_key_check");
                using (var errors = foreignKeys.ExecuteReader())
                    if (errors.Read()) throw new InvalidDataException("database_migration_foreign_keys_failed");
                using var checkpoint = migrated.Command("PRAGMA wal_checkpoint(TRUNCATE)");
                using (var result = checkpoint.ExecuteReader())
                    if (result.Read() && result.GetInt32(0) != 0) throw new IOException("database_migration_checkpoint_busy");
                using var journal = migrated.Command("PRAGMA journal_mode=DELETE");
                journal.ExecuteNonQuery();
            });
            _lifetimeLease = DatabaseMigrationSafety.OpenLifetimeLease(dbPath);
        }
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            DefaultTimeout = 30,
            Pooling = false
        }.ToString();

        _conn = new SqliteConnection(_connectionString);
        try
        {
        _conn.Open();
        RegisterFunctions(_conn);

        using (var currentVersion = _conn.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            var openedVersion = Convert.ToInt32(currentVersion.ExecuteScalar());
            if (openedVersion > CurrentSchemaVersion) throw new InvalidDataException("database_schema_newer_than_application");
            if (independent && openedVersion != CurrentSchemaVersion) throw new InvalidDataException("database_schema_changed_reopen_application");
            if (openedVersion == CurrentSchemaVersion)
            {
                // Staging is published as one checkpointed main file; restore WAL
                // before exposing the upgraded live connection to callers.
                if (!staging && !independent)
                {
                    using var liveJournal = _conn.CreateCommand();
                    liveJournal.CommandText = "PRAGMA journal_mode=WAL";
                    liveJournal.ExecuteNonQuery();
                }
                return;
            }
        }

        using (var journal = _conn.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode=WAL";
            journal.ExecuteNonQuery();
        }
        // Cold initialization used to fsync every schema statement separately.
        // Only a brand-new, empty database may batch these initial migrations;
        // existing indexes keep their established migration/backup behavior.
        using var initialSchemaTransaction = isNewDatabase ? _conn.BeginTransaction() : null;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """

            CREATE TABLE IF NOT EXISTS sources (
                id        INTEGER PRIMARY KEY AUTOINCREMENT,
                path      TEXT NOT NULL UNIQUE,
                added_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS images (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id   INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                path        TEXT NOT NULL UNIQUE,
                file_size   INTEGER NOT NULL,
                modified_utc TEXT NOT NULL,
                sha256      TEXT,
                width       INTEGER NOT NULL DEFAULT 0,
                height      INTEGER NOT NULL DEFAULT 0,
                taken_utc   TEXT,
                camera      TEXT,
                gps         TEXT,
                thumb_path  TEXT,
                status      TEXT NOT NULL DEFAULT 'active',
                indexed_utc TEXT NOT NULL,
                ahash       INTEGER NOT NULL DEFAULT 0,
                dhash       INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_images_sha    ON images(sha256);
            CREATE INDEX IF NOT EXISTS idx_images_source ON images(source_id);
            CREATE INDEX IF NOT EXISTS idx_images_status ON images(status);
            CREATE INDEX IF NOT EXISTS idx_images_status_taken_id ON images(status, taken_utc DESC, id DESC);
            DROP INDEX IF EXISTS idx_images_status_path_id;
            DROP INDEX IF EXISTS idx_images_source_status_taken_id;
            DROP INDEX IF EXISTS idx_images_status_size_id;
            DROP INDEX IF EXISTS idx_images_status_dimensions;

            CREATE TABLE IF NOT EXISTS tags (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                name        TEXT NOT NULL UNIQUE,
                created_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS image_tags (
                image_id  INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                tag_id    INTEGER NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
                PRIMARY KEY (image_id, tag_id)
            );

            CREATE TABLE IF NOT EXISTS albums (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                name        TEXT NOT NULL,
                creator_id  INTEGER,
                created_utc TEXT NOT NULL,
                description TEXT
            );

            CREATE TABLE IF NOT EXISTS album_images (
                album_id  INTEGER NOT NULL REFERENCES albums(id) ON DELETE CASCADE,
                image_id  INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                added_utc TEXT NOT NULL,
                PRIMARY KEY (album_id, image_id)
            );

            CREATE TABLE IF NOT EXISTS rejected_suggestions (
                image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                tag_name TEXT NOT NULL,
                rejected_utc TEXT NOT NULL,
                PRIMARY KEY (image_id, tag_name)
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS images_fts USING fts5(
                filename, camera, gps, width, height, file_size
            );

            CREATE TABLE IF NOT EXISTS media_text_documents(
                media_id INTEGER PRIMARY KEY,
                media_type TEXT NOT NULL,
                content TEXT NOT NULL DEFAULT '',
                fingerprint TEXT NOT NULL,
                source_version TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE VIRTUAL TABLE IF NOT EXISTS media_text_fts USING fts5(content);

            DROP TRIGGER IF EXISTS images_ai;
            DROP TRIGGER IF EXISTS images_ad;
            DROP TRIGGER IF EXISTS images_au;

            CREATE TRIGGER images_ai AFTER INSERT ON images BEGIN
                INSERT INTO images_fts(rowid, filename, camera, gps, width, height, file_size)
                VALUES (new.id, new.path, new.camera, new.gps, new.width, new.height, new.file_size);
            END;

            CREATE TRIGGER images_ad AFTER DELETE ON images BEGIN
                DELETE FROM images_fts WHERE rowid = old.id;
                DELETE FROM media_text_fts WHERE rowid = old.id;
                DELETE FROM media_text_documents WHERE media_id = old.id;
            END;

            CREATE TRIGGER images_au AFTER UPDATE ON images BEGIN
                DELETE FROM images_fts WHERE rowid = old.id;
                INSERT INTO images_fts(rowid, filename, camera, gps, width, height, file_size)
                VALUES (new.id, new.path, new.camera, new.gps, new.width, new.height, new.file_size);
            END;
            """;
        cmd.ExecuteNonQuery();

        using var version = _conn.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        var schemaVersion = Convert.ToInt32(version.ExecuteScalar());
        if (schemaVersion < 2)
        {
            using var migrate = _conn.CreateCommand();
            migrate.CommandText = """
                DROP TABLE IF EXISTS images_fts;
                CREATE VIRTUAL TABLE images_fts USING fts5(filename, camera, gps, width, height, file_size);
                INSERT INTO images_fts(rowid, filename, camera, gps, width, height, file_size)
                SELECT id, path, camera, gps, width, height, file_size FROM images;
                PRAGMA user_version = 2;
                """;
            migrate.ExecuteNonQuery();
        }
        if (schemaVersion < 3)
        {
            using var finishMigration = _conn.CreateCommand();
            finishMigration.CommandText = "PRAGMA user_version = 3";
            finishMigration.ExecuteNonQuery();
        }

        using var visionMigration = _conn.CreateCommand();
        visionMigration.CommandText = """
            CREATE TABLE IF NOT EXISTS vision_analyses (
                image_id            INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                analyzer            TEXT NOT NULL,
                model_version       TEXT NOT NULL,
                source_file_size    INTEGER NOT NULL,
                source_modified_utc TEXT NOT NULL,
                status              TEXT NOT NULL,
                face_count          INTEGER NOT NULL DEFAULT 0,
                error_code          TEXT,
                analyzed_utc        TEXT NOT NULL,
                PRIMARY KEY (image_id, analyzer)
            );

            CREATE TABLE IF NOT EXISTS detected_faces (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                image_id       INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                model_version  TEXT NOT NULL,
                ordinal        INTEGER NOT NULL,
                box_x          REAL NOT NULL,
                box_y          REAL NOT NULL,
                box_width      REAL NOT NULL,
                box_height     REAL NOT NULL,
                confidence     REAL NOT NULL,
                landmarks_json TEXT,
                embedding      BLOB,
                created_utc    TEXT NOT NULL,
                UNIQUE (image_id, model_version, ordinal)
            );

            CREATE INDEX IF NOT EXISTS idx_detected_faces_image ON detected_faces(image_id);
            CREATE INDEX IF NOT EXISTS idx_vision_analyses_status ON vision_analyses(status, analyzer);

            CREATE TABLE IF NOT EXISTS people (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                display_name TEXT NOT NULL,
                created_utc  TEXT NOT NULL,
                updated_utc  TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS person_aliases (
                person_id  INTEGER NOT NULL REFERENCES people(id) ON DELETE CASCADE,
                alias      TEXT NOT NULL COLLATE NOCASE UNIQUE,
                created_utc TEXT NOT NULL,
                PRIMARY KEY (person_id, alias)
            );

            CREATE TABLE IF NOT EXISTS face_person_assignments (
                face_id      INTEGER PRIMARY KEY REFERENCES detected_faces(id) ON DELETE CASCADE,
                person_id    INTEGER NOT NULL REFERENCES people(id) ON DELETE CASCADE,
                state        TEXT NOT NULL CHECK (state IN ('suggested', 'confirmed')),
                confidence   REAL,
                assigned_by  TEXT NOT NULL CHECK (assigned_by IN ('cluster', 'user')),
                updated_utc  TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS face_person_rejections (
                face_id      INTEGER NOT NULL REFERENCES detected_faces(id) ON DELETE CASCADE,
                person_id    INTEGER NOT NULL REFERENCES people(id) ON DELETE CASCADE,
                created_utc  TEXT NOT NULL,
                PRIMARY KEY (face_id, person_id)
            );

            CREATE TABLE IF NOT EXISTS face_corrections (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                face_id        INTEGER NOT NULL REFERENCES detected_faces(id) ON DELETE CASCADE,
                old_person_id  INTEGER REFERENCES people(id) ON DELETE SET NULL,
                new_person_id  INTEGER REFERENCES people(id) ON DELETE SET NULL,
                action         TEXT NOT NULL,
                created_utc    TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_face_assignments_person ON face_person_assignments(person_id, state);
            PRAGMA user_version = 4;
            """;
        visionMigration.ExecuteNonQuery();

        using var clusterMigration = _conn.CreateCommand();
        clusterMigration.CommandText = """
            CREATE TABLE IF NOT EXISTS face_candidate_clusters (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                model_version TEXT NOT NULL,
                created_utc   TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS face_candidate_members (
                cluster_id INTEGER NOT NULL REFERENCES face_candidate_clusters(id) ON DELETE CASCADE,
                face_id    INTEGER NOT NULL REFERENCES detected_faces(id) ON DELETE CASCADE,
                similarity REAL NOT NULL,
                PRIMARY KEY (cluster_id, face_id),
                UNIQUE (face_id)
            );

            CREATE INDEX IF NOT EXISTS idx_face_candidate_members_cluster ON face_candidate_members(cluster_id);
            PRAGMA user_version = 5;
            """;
        clusterMigration.ExecuteNonQuery();

        using var visualMigration = _conn.CreateCommand();
        visualMigration.CommandText = """
            CREATE TABLE IF NOT EXISTS image_visual_concepts (
                image_id      INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                concept_id    TEXT NOT NULL,
                model_version TEXT NOT NULL,
                confidence    REAL NOT NULL,
                state         TEXT NOT NULL CHECK (state IN ('suggested','accepted')),
                created_utc   TEXT NOT NULL,
                PRIMARY KEY (image_id, concept_id, model_version)
            );

            CREATE TABLE IF NOT EXISTS visual_concept_rejections (
                image_id    INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                concept_id  TEXT NOT NULL,
                rejected_utc TEXT NOT NULL,
                PRIMARY KEY (image_id, concept_id)
            );

            CREATE INDEX IF NOT EXISTS idx_visual_concepts_lookup
                ON image_visual_concepts(concept_id, state, image_id);
            PRAGMA user_version = 6;
            """;
        visualMigration.ExecuteNonQuery();

        using var cloudVisionMigration = _conn.CreateCommand();
        cloudVisionMigration.CommandText = """
            CREATE TABLE IF NOT EXISTS cloud_vision_analyses (
                image_id             INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                provider             TEXT NOT NULL,
                model_version        TEXT NOT NULL,
                prompt_version       TEXT NOT NULL,
                source_file_size     INTEGER NOT NULL,
                source_modified_utc  TEXT NOT NULL,
                location_fingerprint TEXT NOT NULL,
                status               TEXT NOT NULL CHECK (status IN ('queued','processing','completed','failed')),
                reason               TEXT,
                summary              TEXT,
                result_json          TEXT,
                error_code           TEXT,
                updated_utc           TEXT NOT NULL,
                PRIMARY KEY (image_id, provider)
            );

            CREATE INDEX IF NOT EXISTS idx_cloud_vision_queue
                ON cloud_vision_analyses(status, updated_utc);
            PRAGMA user_version = 7;
            """;
        cloudVisionMigration.ExecuteNonQuery();

        if (schemaVersion < 8)
        {
            AddColumnIfMissing("cloud_vision_analyses", "input_tokens", "INTEGER NOT NULL DEFAULT 0");
            AddColumnIfMissing("cloud_vision_analyses", "output_tokens", "INTEGER NOT NULL DEFAULT 0");
            AddColumnIfMissing("cloud_vision_analyses", "estimated_cost_yuan", "REAL NOT NULL DEFAULT 0");
            using var cloudUsageMigration = _conn.CreateCommand();
            cloudUsageMigration.CommandText = """
            PRAGMA user_version = 8;
            """;
            cloudUsageMigration.ExecuteNonQuery();
        }

        if (schemaVersion < 9)
        {
            using var videoMigration = _conn.CreateCommand();
            videoMigration.CommandText = """
            CREATE TABLE IF NOT EXISTS videos (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                path TEXT NOT NULL UNIQUE,
                file_size INTEGER NOT NULL,
                modified_utc TEXT NOT NULL,
                duration_seconds REAL,
                width INTEGER NOT NULL DEFAULT 0,
                height INTEGER NOT NULL DEFAULT 0,
                taken_utc TEXT,
                gps TEXT,
                status TEXT NOT NULL DEFAULT 'active',
                indexed_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS video_keyframes (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                video_id INTEGER NOT NULL REFERENCES videos(id) ON DELETE CASCADE,
                timestamp_seconds REAL NOT NULL,
                path TEXT NOT NULL,
                dhash INTEGER NOT NULL DEFAULT 0,
                created_utc TEXT NOT NULL,
                UNIQUE(video_id,timestamp_seconds)
            );
            CREATE TABLE IF NOT EXISTS video_transcripts (
                video_id INTEGER PRIMARY KEY REFERENCES videos(id) ON DELETE CASCADE,
                model_version TEXT NOT NULL,
                transcript_json TEXT NOT NULL,
                created_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_videos_source_status ON videos(source_id,status);
            CREATE INDEX IF NOT EXISTS idx_video_keyframes_video ON video_keyframes(video_id,timestamp_seconds);
            PRAGMA user_version = 9;
            """;
            videoMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 10)
        {
            using var videoFaceMigration = _conn.CreateCommand();
            videoFaceMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS video_detected_faces (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    video_id INTEGER NOT NULL REFERENCES videos(id) ON DELETE CASCADE,
                    keyframe_id INTEGER NOT NULL REFERENCES video_keyframes(id) ON DELETE CASCADE,
                    timestamp_seconds REAL NOT NULL,
                    ordinal INTEGER NOT NULL,
                    box_x REAL NOT NULL, box_y REAL NOT NULL, box_width REAL NOT NULL, box_height REAL NOT NULL,
                    confidence REAL NOT NULL, embedding BLOB,
                    suggested_person_id INTEGER REFERENCES people(id) ON DELETE SET NULL,
                    match_confidence REAL,
                    created_utc TEXT NOT NULL,
                    UNIQUE(keyframe_id,ordinal)
                );
                CREATE INDEX IF NOT EXISTS idx_video_faces_timeline ON video_detected_faces(video_id,timestamp_seconds);
                PRAGMA user_version = 10;
                """;
            videoFaceMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 11)
        {
            if (!ColumnExists("images", "file_created_utc"))
            {
                using var addCreatedTime = _conn.CreateCommand();
                addCreatedTime.CommandText = "ALTER TABLE images ADD COLUMN file_created_utc TEXT";
                addCreatedTime.ExecuteNonQuery();
            }
            using var createdTimeMigration = _conn.CreateCommand();
            createdTimeMigration.CommandText = """
                UPDATE images SET file_created_utc=modified_utc WHERE file_created_utc IS NULL;
                CREATE INDEX IF NOT EXISTS idx_images_effective_time ON images(status,COALESCE(taken_utc,file_created_utc,modified_utc),id);
                PRAGMA user_version = 11;
                """;
            createdTimeMigration.ExecuteNonQuery();
        }
        if(schemaVersion<12)
        {
            using var videoSummaryMigration=_conn.CreateCommand();
            videoSummaryMigration.CommandText="""
                CREATE TABLE IF NOT EXISTS video_summaries(
                    video_id INTEGER PRIMARY KEY REFERENCES videos(id) ON DELETE CASCADE,
                    provider TEXT NOT NULL, model_version TEXT NOT NULL, prompt_version TEXT NOT NULL,
                    source_file_size INTEGER NOT NULL, source_modified_utc TEXT NOT NULL,
                    summary TEXT NOT NULL, result_json TEXT NOT NULL,
                    input_tokens INTEGER NOT NULL DEFAULT 0, output_tokens INTEGER NOT NULL DEFAULT 0,
                    estimated_cost_yuan REAL NOT NULL DEFAULT 0, created_utc TEXT NOT NULL
                );
                PRAGMA user_version=12;
                """;videoSummaryMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 13)
        {
            using var validationMigration = _conn.CreateCommand();
            validationMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_detection_ground_truth(
                    image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                    expected_face_count INTEGER NOT NULL CHECK(expected_face_count >= 0),
                    categories TEXT NOT NULL DEFAULT '',
                    notes TEXT,
                    updated_utc TEXT NOT NULL
                );
                PRAGMA user_version = 13;
                """;
            validationMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 14)
        {
            using var thresholdMigration = _conn.CreateCommand();
            thresholdMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_model_settings(
                    model_version TEXT PRIMARY KEY,
                    match_threshold REAL NOT NULL CHECK(match_threshold >= 0 AND match_threshold <= 1),
                    calibrated_same_pairs INTEGER NOT NULL DEFAULT 0,
                    calibrated_different_pairs INTEGER NOT NULL DEFAULT 0,
                    updated_utc TEXT NOT NULL
                );
                PRAGMA user_version = 14;
                """;
            thresholdMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 15)
        {
            using var clipMigration = _conn.CreateCommand();
            clipMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS clip_image_embeddings(
                    image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                    model_version TEXT NOT NULL,
                    source_file_size INTEGER NOT NULL,
                    source_modified_utc TEXT NOT NULL,
                    embedding BLOB NOT NULL,
                    indexed_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS clip_query_evaluations(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    query TEXT NOT NULL,
                    model_version TEXT NOT NULL,
                    expected_relevant_count INTEGER,
                    created_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS clip_query_results(
                    evaluation_id INTEGER NOT NULL REFERENCES clip_query_evaluations(id) ON DELETE CASCADE,
                    image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                    rank INTEGER NOT NULL,
                    score REAL NOT NULL,
                    relevant INTEGER,
                    PRIMARY KEY(evaluation_id,image_id)
                );
                CREATE INDEX IF NOT EXISTS idx_clip_evaluation_results ON clip_query_results(evaluation_id,rank);
                PRAGMA user_version = 15;
                """;
            clipMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 16)
        {
            using var florenceMigration = _conn.CreateCommand();
            florenceMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS florence_image_results(
                    image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                    task TEXT NOT NULL,
                    model_version TEXT NOT NULL,
                    provider TEXT NOT NULL,
                    source_file_size INTEGER NOT NULL,
                    source_modified_utc TEXT NOT NULL,
                    result_text TEXT NOT NULL,
                    state TEXT NOT NULL CHECK(state IN ('suggested','accepted','rejected')),
                    created_utc TEXT NOT NULL,
                    reviewed_utc TEXT,
                    PRIMARY KEY(image_id,task)
                );
                CREATE INDEX IF NOT EXISTS idx_florence_results_state ON florence_image_results(state,image_id);
                PRAGMA user_version = 16;
                """;
            florenceMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 17)
        {
            using var sceneDescriptionMigration = _conn.CreateCommand();
            sceneDescriptionMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS scene_group_descriptions(
                    fingerprint TEXT PRIMARY KEY,
                    directory_path TEXT NOT NULL,
                    start_utc TEXT NOT NULL,
                    end_utc TEXT NOT NULL,
                    image_ids_json TEXT NOT NULL,
                    representative_image_ids_json TEXT NOT NULL,
                    provider TEXT NOT NULL,
                    model_version TEXT NOT NULL,
                    prompt_version TEXT NOT NULL,
                    scene_name TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    search_terms_json TEXT NOT NULL,
                    state TEXT NOT NULL CHECK(state IN ('accepted','rejected')),
                    created_utc TEXT NOT NULL,
                    reviewed_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_scene_group_directory_time
                    ON scene_group_descriptions(directory_path,start_utc,state);
                PRAGMA user_version = 17;
                """;
            sceneDescriptionMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 18)
        {
            if (!ColumnExists("people", "description"))
            {
                using var addDescription = _conn.CreateCommand();
                addDescription.CommandText = "ALTER TABLE people ADD COLUMN description TEXT NOT NULL DEFAULT ''";
                addDescription.ExecuteNonQuery();
            }
            using var finishPeopleDescription = _conn.CreateCommand();
            finishPeopleDescription.CommandText = "PRAGMA user_version = 18";
            finishPeopleDescription.ExecuteNonQuery();
        }
        if (schemaVersion < 19)
        {
            using var faceReviewMigration = _conn.CreateCommand();
            faceReviewMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_review_states(
                    face_id INTEGER PRIMARY KEY REFERENCES detected_faces(id) ON DELETE CASCADE,
                    state TEXT NOT NULL CHECK(state IN ('ignored')),
                    updated_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_face_review_states_state ON face_review_states(state,face_id);
                PRAGMA user_version = 19;
                """;
            faceReviewMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 20)
        {
            using var locationHierarchyMigration = _conn.CreateCommand();
            locationHierarchyMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS image_locations(
                    image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                    latitude REAL NOT NULL,
                    longitude REAL NOT NULL,
                    country TEXT,
                    province TEXT,
                    city TEXT,
                    county TEXT,
                    district TEXT,
                    town TEXT,
                    village TEXT,
                    display_name TEXT NOT NULL,
                    search_text TEXT NOT NULL,
                    resolved_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_image_locations_country ON image_locations(country);
                CREATE INDEX IF NOT EXISTS idx_image_locations_province ON image_locations(province);
                CREATE INDEX IF NOT EXISTS idx_image_locations_city ON image_locations(city);
                CREATE INDEX IF NOT EXISTS idx_image_locations_county ON image_locations(county);
                CREATE INDEX IF NOT EXISTS idx_image_locations_district ON image_locations(district);
                CREATE INDEX IF NOT EXISTS idx_image_locations_town ON image_locations(town);
                CREATE INDEX IF NOT EXISTS idx_image_locations_village ON image_locations(village);
                PRAGMA user_version = 20;
                """;
            locationHierarchyMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 21)
        {
            AddColumnIfMissing("video_detected_faces", "assigned_person_id", "INTEGER REFERENCES people(id) ON DELETE SET NULL");
            AddColumnIfMissing("video_detected_faces", "assignment_state", "TEXT CHECK(assignment_state IN ('confirmed','ignored'))");
            AddColumnIfMissing("video_detected_faces", "updated_utc", "TEXT");
            using var videoFaceReviewMigration = _conn.CreateCommand();
            videoFaceReviewMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS video_face_person_rejections(
                    video_face_id INTEGER NOT NULL REFERENCES video_detected_faces(id) ON DELETE CASCADE,
                    person_id INTEGER NOT NULL REFERENCES people(id) ON DELETE CASCADE,
                    created_utc TEXT NOT NULL,
                    PRIMARY KEY(video_face_id,person_id)
                );
                CREATE INDEX IF NOT EXISTS idx_video_faces_assigned_person
                    ON video_detected_faces(assigned_person_id,assignment_state);
                PRAGMA user_version = 21;
                """;
            videoFaceReviewMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 22)
        {
            AddColumnIfMissing("videos", "person_analysis_status", "TEXT CHECK(person_analysis_status IN ('completed','failed'))");
            AddColumnIfMissing("videos", "person_analyzed_utc", "TEXT");
            using var finishVideoPersonStatus = _conn.CreateCommand();
            finishVideoPersonStatus.CommandText = "PRAGMA user_version = 22";
            finishVideoPersonStatus.ExecuteNonQuery();
        }
        if (schemaVersion < 23)
        {
            using var burstMigration = _conn.CreateCommand();
            burstMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS burst_groups(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                    representative_image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                    started_utc TEXT NOT NULL,
                    ended_utc TEXT NOT NULL,
                    algorithm_version TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS burst_group_members(
                    group_id INTEGER NOT NULL REFERENCES burst_groups(id) ON DELETE CASCADE,
                    image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                    sequence_index INTEGER NOT NULL,
                    similarity REAL NOT NULL,
                    PRIMARY KEY(group_id,image_id),
                    UNIQUE(image_id)
                );
                CREATE INDEX IF NOT EXISTS idx_burst_groups_source ON burst_groups(source_id);
                CREATE INDEX IF NOT EXISTS idx_burst_members_image ON burst_group_members(image_id);
                CREATE TABLE IF NOT EXISTS burst_source_state(
                    source_id INTEGER PRIMARY KEY REFERENCES sources(id) ON DELETE CASCADE,
                    algorithm_version TEXT NOT NULL,
                    last_indexed_utc TEXT,
                    updated_utc TEXT NOT NULL
                );
                PRAGMA user_version = 23;
                """;
            burstMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 24)
        {
            var duplicateSets = new List<long[]>();
            using (var duplicates = _conn.CreateCommand())
            {
                duplicates.CommandText = """
                    SELECT group_concat(id) FROM people
                    GROUP BY trim(display_name) COLLATE NOCASE HAVING COUNT(*)>1
                    """;
                using var reader = duplicates.ExecuteReader();
                while (reader.Read()) duplicateSets.Add(reader.GetString(0).Split(',').Select(long.Parse).ToArray());
            }
            var people = new PeopleService(this);
            foreach (var ids in duplicateSets)
            {
                var target = ids.OrderByDescending(id =>
                {
                    using var count = Command("SELECT COUNT(*) FROM face_person_assignments WHERE person_id=$person AND state='confirmed'");
                    count.Parameters.AddWithValue("$person", id);
                    return Convert.ToInt32(count.ExecuteScalar());
                }).ThenBy(id => id).First();
                foreach (var source in ids.Where(id => id != target)) people.Merge(source, target);
            }
            using var uniqueNames = _conn.CreateCommand();
            uniqueNames.CommandText = """
                CREATE UNIQUE INDEX IF NOT EXISTS idx_people_display_name_unique
                    ON people(trim(display_name) COLLATE NOCASE);
                PRAGMA user_version = 24;
                """;
            uniqueNames.ExecuteNonQuery();
        }
        if (schemaVersion < 25)
        {
            using var trainingMigration = _conn.CreateCommand();
            trainingMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_training_artifacts(
                    artifact_id TEXT PRIMARY KEY,
                    dataset_id TEXT NOT NULL,
                    endpoint TEXT NOT NULL,
                    model_version TEXT NOT NULL,
                    artifact_json TEXT NOT NULL,
                    false_accept_rate REAL NOT NULL,
                    false_reject_rate REAL NOT NULL,
                    state TEXT NOT NULL CHECK(state IN ('candidate','active','superseded','rejected')),
                    created_utc TEXT NOT NULL,
                    applied_utc TEXT
                );
                CREATE TABLE IF NOT EXISTS face_person_policies(
                    person_id INTEGER PRIMARY KEY REFERENCES people(id) ON DELETE CASCADE,
                    artifact_id TEXT NOT NULL REFERENCES face_training_artifacts(artifact_id) ON DELETE CASCADE,
                    model_version TEXT NOT NULL,
                    prototype BLOB NOT NULL,
                    match_threshold REAL NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_face_training_artifacts_state
                    ON face_training_artifacts(state,created_utc DESC);
                PRAGMA user_version = 25;
                """;
            trainingMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 26)
        {
            using var textMigration = _conn.CreateCommand();
            textMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS media_text_documents(
                    media_id INTEGER PRIMARY KEY,
                    media_type TEXT NOT NULL,
                    content TEXT NOT NULL DEFAULT '',
                    fingerprint TEXT NOT NULL,
                    source_version TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE VIRTUAL TABLE IF NOT EXISTS media_text_fts USING fts5(content);
                PRAGMA user_version = 26;
                """;
            textMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 27)
        {
            using var evaluationMigration = _conn.CreateCommand();
            evaluationMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_dataset_snapshots(
                    snapshot_id TEXT PRIMARY KEY,
                    created_utc TEXT NOT NULL,
                    random_seed INTEGER NOT NULL,
                    data_version TEXT NOT NULL,
                    sface_version TEXT NOT NULL,
                    adapter_version TEXT NOT NULL,
                    sample_count INTEGER NOT NULL,
                    train_count INTEGER NOT NULL,
                    validation_count INTEGER NOT NULL,
                    test_count INTEGER NOT NULL,
                    immutable INTEGER NOT NULL DEFAULT 1 CHECK(immutable=1)
                );
                CREATE TABLE IF NOT EXISTS face_dataset_members(
                    snapshot_id TEXT NOT NULL REFERENCES face_dataset_snapshots(snapshot_id) ON DELETE RESTRICT,
                    sample_key TEXT NOT NULL,
                    face_id INTEGER,
                    video_face_id INTEGER,
                    person_id INTEGER NOT NULL,
                    label TEXT NOT NULL CHECK(label IN ('positive','negative')),
                    partition TEXT NOT NULL CHECK(partition IN ('train','validation','test')),
                    leakage_group TEXT NOT NULL,
                    source_hash TEXT,
                    embedding_hash TEXT NOT NULL,
                    quality_score REAL NOT NULL,
                    embedding BLOB NOT NULL,
                    PRIMARY KEY(snapshot_id,sample_key)
                );
                CREATE INDEX IF NOT EXISTS idx_face_dataset_members_partition ON face_dataset_members(snapshot_id,partition);
                CREATE TRIGGER IF NOT EXISTS face_dataset_snapshots_no_update
                    BEFORE UPDATE ON face_dataset_snapshots BEGIN SELECT RAISE(ABORT,'face dataset snapshots are immutable'); END;
                CREATE TRIGGER IF NOT EXISTS face_dataset_snapshots_no_delete
                    BEFORE DELETE ON face_dataset_snapshots BEGIN SELECT RAISE(ABORT,'face dataset snapshots are immutable'); END;
                CREATE TRIGGER IF NOT EXISTS face_dataset_members_no_update
                    BEFORE UPDATE ON face_dataset_members BEGIN SELECT RAISE(ABORT,'face dataset members are immutable'); END;
                CREATE TRIGGER IF NOT EXISTS face_dataset_members_no_delete
                    BEFORE DELETE ON face_dataset_members BEGIN SELECT RAISE(ABORT,'face dataset members are immutable'); END;
                PRAGMA user_version = 27;
                """;
            evaluationMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 28)
        {
            using var faceEvaluationMigration = _conn.CreateCommand();
            faceEvaluationMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_evaluation_runs(
                    run_id TEXT PRIMARY KEY,
                    snapshot_id TEXT NOT NULL REFERENCES face_dataset_snapshots(snapshot_id) ON DELETE RESTRICT,
                    strategy_version TEXT NOT NULL,
                    baseline_version TEXT,
                    partition TEXT NOT NULL,
                    status TEXT NOT NULL,
                    passed INTEGER NOT NULL DEFAULT 0,
                    created_utc TEXT NOT NULL,
                    completed_utc TEXT,
                    error TEXT
                );
                CREATE TABLE IF NOT EXISTS face_evaluation_metrics(
                    run_id TEXT NOT NULL REFERENCES face_evaluation_runs(run_id) ON DELETE CASCADE,
                    scope TEXT NOT NULL,
                    scope_key TEXT NOT NULL,
                    metrics_json TEXT NOT NULL,
                    PRIMARY KEY(run_id,scope,scope_key)
                );
                CREATE INDEX IF NOT EXISTS idx_face_evaluation_runs_snapshot ON face_evaluation_runs(snapshot_id,created_utc DESC);
                PRAGMA user_version = 28;
                """;
            faceEvaluationMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 29)
        {
            using var algorithmMigration = _conn.CreateCommand();
            algorithmMigration.CommandText = """
                ALTER TABLE face_dataset_snapshots ADD COLUMN algorithm_id TEXT NOT NULL DEFAULT 'face-embedding';
                ALTER TABLE face_dataset_snapshots ADD COLUMN embedding_model_version TEXT NOT NULL DEFAULT '';
                UPDATE face_dataset_snapshots SET embedding_model_version=sface_version WHERE embedding_model_version='';
                PRAGMA user_version = 29;
                """;
            algorithmMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 30)
        {
            using var contentMigration = _conn.CreateCommand();
            contentMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS image_contents (
                    sha256 TEXT PRIMARY KEY,
                    file_size INTEGER NOT NULL,
                    ahash INTEGER,
                    dhash INTEGER,
                    content_hash_state TEXT NOT NULL DEFAULT 'complete',
                    derivative_version INTEGER NOT NULL DEFAULT 1
                );
                ALTER TABLE images ADD COLUMN content_sha256 TEXT;
                INSERT OR IGNORE INTO image_contents (sha256, file_size, ahash, dhash, content_hash_state, derivative_version)
                    SELECT sha256, file_size, ahash, dhash, 'complete', 1 FROM images WHERE sha256 IS NOT NULL;
                UPDATE images SET content_sha256 = sha256 WHERE sha256 IS NOT NULL;
                CREATE INDEX IF NOT EXISTS idx_images_content_sha256 ON images(content_sha256);
                PRAGMA user_version = 30;
                """;
            contentMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 31)
        {
            using var curationMigration = _conn.CreateCommand();
            curationMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_training_snapshots (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    created_utc TEXT NOT NULL,
                    rule_version TEXT NOT NULL,
                    random_seed INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    train_ratio REAL NOT NULL DEFAULT 0.7,
                    validation_ratio REAL NOT NULL DEFAULT 0.2,
                    counts_json TEXT NOT NULL DEFAULT '{}',
                    warnings_json TEXT NOT NULL DEFAULT '[]',
                    manifest_hash TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE IF NOT EXISTS face_snapshot_members (
                    snapshot_id INTEGER NOT NULL REFERENCES face_training_snapshots(id) ON DELETE CASCADE,
                    face_id INTEGER NOT NULL,
                    image_id INTEGER NOT NULL,
                    leakage_group INTEGER NOT NULL,
                    person_id INTEGER NOT NULL,
                    split TEXT NOT NULL,
                    PRIMARY KEY (snapshot_id, face_id, person_id)
                );
                CREATE TABLE IF NOT EXISTS face_snapshot_rejections (
                    snapshot_id INTEGER NOT NULL REFERENCES face_training_snapshots(id) ON DELETE CASCADE,
                    face_id INTEGER NOT NULL,
                    person_id INTEGER NOT NULL,
                    split TEXT NOT NULL,
                    PRIMARY KEY (snapshot_id, face_id, person_id)
                );
                CREATE INDEX IF NOT EXISTS idx_face_snapshot_members_split ON face_snapshot_members(snapshot_id, split);
                PRAGMA user_version = 31;
                """;
            curationMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 32)
        {
            using var auditMigration = _conn.CreateCommand();
            auditMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_action_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    created_utc TEXT NOT NULL,
                    action TEXT NOT NULL,
                    face_id INTEGER NOT NULL,
                    person_id INTEGER,
                    source_person_id INTEGER,
                    co_clustered_face_ids TEXT NOT NULL DEFAULT '[]',
                    co_clustered_person_ids TEXT NOT NULL DEFAULT '[]',
                    cluster_confidence REAL,
                    model_version TEXT NOT NULL,
                    error_type TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_face_action_log_action ON face_action_log(action, created_utc);
                CREATE INDEX IF NOT EXISTS idx_face_action_log_face ON face_action_log(face_id);
                PRAGMA user_version = 32;
                """;
            auditMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 33)
        {
            using var protoMigration = _conn.CreateCommand();
            protoMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_person_prototypes (
                    person_id INTEGER NOT NULL REFERENCES people(id) ON DELETE CASCADE,
                    centroid BLOB NOT NULL,
                    threshold REAL NOT NULL,
                    sample_count INTEGER NOT NULL,
                    model_version TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY (person_id, model_version)
                );
                PRAGMA user_version = 33;
                """;
            protoMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 34)
        {
            using var jobMigration = _conn.CreateCommand();
            jobMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_training_jobs (
                    job_id TEXT PRIMARY KEY,
                    endpoint TEXT NOT NULL,
                    status TEXT NOT NULL,
                    stage TEXT NOT NULL,
                    progress INTEGER NOT NULL DEFAULT 0,
                    artifact_id TEXT,
                    error TEXT,
                    updated_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_face_training_jobs_status ON face_training_jobs(status, updated_utc DESC);
                PRAGMA user_version = 34;
                """;
            jobMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 35)
        {
            using var evidenceMigration = _conn.CreateCommand();
            evidenceMigration.CommandText = """
                CREATE TABLE IF NOT EXISTS face_user_action_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    face_id INTEGER NOT NULL,
                    person_id INTEGER,
                    action TEXT NOT NULL,
                    occurred_utc TEXT NOT NULL,
                    source TEXT NOT NULL DEFAULT 'user',
                    correlation_id TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_face_user_action_events_face ON face_user_action_events(face_id, occurred_utc);
                PRAGMA user_version = 35;
                """;
            evidenceMigration.ExecuteNonQuery();
        }
        // v36 changes PRAGMA foreign_keys and must execute outside this transaction.
        initialSchemaTransaction?.Commit();
        if (schemaVersion < 36)
        {
            // Older installations (and minimal migration fixtures) may not have
            // video tables at all.  Do not unconditionally ALTER TABLE in that
            // case; create the current schema and leave the database usable.
            var hasLegacyRejections = TableExists("video_face_person_rejections");
            var hasLegacyFaces = TableExists("video_detected_faces");
            using var videoModelMigration = _conn.CreateCommand();
            var migrationSql = """
                PRAGMA foreign_keys=OFF;
                """;
            if (hasLegacyRejections)
                migrationSql += "ALTER TABLE video_face_person_rejections RENAME TO video_face_person_rejections_legacy;\n";
            if (hasLegacyFaces)
                migrationSql += "ALTER TABLE video_detected_faces RENAME TO video_detected_faces_legacy;\n";
            migrationSql += """
                CREATE TABLE video_detected_faces (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    video_id INTEGER NOT NULL REFERENCES videos(id) ON DELETE CASCADE,
                    keyframe_id INTEGER NOT NULL REFERENCES video_keyframes(id) ON DELETE CASCADE,
                    timestamp_seconds REAL NOT NULL,
                    ordinal INTEGER NOT NULL,
                    model_version TEXT NOT NULL DEFAULT 'legacy-video',
                    box_x REAL NOT NULL, box_y REAL NOT NULL, box_width REAL NOT NULL, box_height REAL NOT NULL,
                    confidence REAL NOT NULL, embedding BLOB,
                    suggested_person_id INTEGER REFERENCES people(id) ON DELETE SET NULL,
                    match_confidence REAL,
                    created_utc TEXT NOT NULL,
                    assigned_person_id INTEGER REFERENCES people(id) ON DELETE SET NULL,
                    assignment_state TEXT CHECK(assignment_state IN ('confirmed','ignored')),
                    updated_utc TEXT,
                    UNIQUE(keyframe_id,model_version,ordinal)
                );
                """;
            if (hasLegacyFaces)
                migrationSql += """
                INSERT INTO video_detected_faces
                    (id,video_id,keyframe_id,timestamp_seconds,ordinal,box_x,box_y,box_width,box_height,confidence,embedding,
                     suggested_person_id,match_confidence,created_utc,assigned_person_id,assignment_state,updated_utc)
                SELECT id,video_id,keyframe_id,timestamp_seconds,ordinal,box_x,box_y,box_width,box_height,confidence,embedding,
                       suggested_person_id,match_confidence,created_utc,assigned_person_id,assignment_state,updated_utc
                FROM video_detected_faces_legacy;
                """;
            migrationSql += """
                CREATE TABLE video_face_person_rejections (
                    video_face_id INTEGER NOT NULL REFERENCES video_detected_faces(id) ON DELETE CASCADE,
                    person_id INTEGER NOT NULL REFERENCES people(id) ON DELETE CASCADE,
                    created_utc TEXT NOT NULL,
                    PRIMARY KEY(video_face_id,person_id)
                );
                """;
            if (hasLegacyRejections)
                migrationSql += "INSERT INTO video_face_person_rejections SELECT * FROM video_face_person_rejections_legacy;\nDROP TABLE video_face_person_rejections_legacy;\n";
            if (hasLegacyFaces)
                migrationSql += "DROP TABLE video_detected_faces_legacy;\n";
            migrationSql += """
                CREATE INDEX idx_video_faces_timeline ON video_detected_faces(video_id,timestamp_seconds);
                CREATE INDEX idx_video_faces_assigned_person ON video_detected_faces(assigned_person_id,assignment_state);
                PRAGMA foreign_keys=ON;
                PRAGMA user_version = 36;
                """;
            videoModelMigration.CommandText = migrationSql;
            videoModelMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 37)
        {
            // The effective-time index used to start with `status`.  That is
            // optimal for the normal active-only view, but broad searches
            // (IncludeMissing=true) could not use it and sorted the whole
            // library. Keep the existing index and add an all-status variant.
            // Keep the ALTER separate from the expression index creation. A
            // number of legacy fixtures set user_version directly (without
            // replaying the v11 migration), so the column may still be
            // absent even though schemaVersion is already greater than 11.
            // SQLite can prepare a multi-statement command as a unit and
            // resolve the index expression before the preceding ALTER takes
            // effect, producing "no such column" during migration.
            AddColumnIfMissing("images", "file_created_utc", "TEXT");
            using var searchPerformanceMigration = _conn.CreateCommand();
            searchPerformanceMigration.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_images_effective_time_all
                    ON images(COALESCE(taken_utc,file_created_utc,modified_utc),id);
                PRAGMA user_version = 37;
                """;
            searchPerformanceMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 38)
        {
            AddColumnIfMissing("video_detected_faces", "model_version", "TEXT NOT NULL DEFAULT ''");
            using var videoFaceModelMigration = _conn.CreateCommand();
            videoFaceModelMigration.CommandText = "CREATE INDEX IF NOT EXISTS idx_video_faces_model ON video_detected_faces(video_id,model_version); PRAGMA user_version = 38;";
            videoFaceModelMigration.ExecuteNonQuery();
        }
        if (schemaVersion < 39)
        {
            using var migration = _conn.CreateCommand();
            migration.CommandText = """
                CREATE TABLE IF NOT EXISTS metadata_edits(
                    kind TEXT NOT NULL, entity_id INTEGER NOT NULL, field TEXT NOT NULL,
                    value TEXT NOT NULL, updated_utc TEXT NOT NULL, operation_id TEXT NOT NULL,
                    PRIMARY KEY(kind,entity_id,field));
                PRAGMA user_version = 39;
                """;
            migration.ExecuteNonQuery();
        }
        if (schemaVersion < 40)
        {
            using var migration = _conn.CreateCommand();
            migration.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS media_text_rank_fts USING fts5(content);
                CREATE TABLE IF NOT EXISTS video_tags(
                    video_id INTEGER NOT NULL REFERENCES videos(id) ON DELETE CASCADE,
                    tag_id INTEGER NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
                    PRIMARY KEY(video_id,tag_id));
                CREATE TABLE IF NOT EXISTS video_visual_concepts(
                    video_id INTEGER NOT NULL REFERENCES videos(id) ON DELETE CASCADE,
                    concept_id TEXT NOT NULL, model_version TEXT NOT NULL,
                    state TEXT NOT NULL CHECK(state IN ('accepted','suggested','rejected')),
                    PRIMARY KEY(video_id,concept_id,model_version));
                DELETE FROM media_text_rank_fts;
                INSERT INTO media_text_rank_fts(rowid,content)
                    SELECT media_id,search_tokens(content) FROM media_text_documents;
                CREATE TRIGGER IF NOT EXISTS media_text_rank_ai AFTER INSERT ON media_text_documents BEGIN
                    INSERT INTO media_text_rank_fts(rowid,content) VALUES(new.media_id,search_tokens(new.content));
                    DELETE FROM media_text_fts WHERE rowid=new.media_id;
                    INSERT INTO media_text_fts(rowid,content) VALUES(new.media_id,new.content);
                END;
                CREATE TRIGGER IF NOT EXISTS media_text_rank_au AFTER UPDATE ON media_text_documents BEGIN
                    DELETE FROM media_text_rank_fts WHERE rowid=old.media_id;
                    INSERT INTO media_text_rank_fts(rowid,content) VALUES(new.media_id,search_tokens(new.content));
                    DELETE FROM media_text_fts WHERE rowid=old.media_id;
                    INSERT INTO media_text_fts(rowid,content) VALUES(new.media_id,new.content);
                END;
                CREATE TRIGGER IF NOT EXISTS media_text_rank_ad AFTER DELETE ON media_text_documents BEGIN
                    DELETE FROM media_text_rank_fts WHERE rowid=old.media_id;
                    DELETE FROM media_text_fts WHERE rowid=old.media_id;
                END;
                PRAGMA user_version = 40;
                """;
            migration.ExecuteNonQuery();
        }
        if (schemaVersion < 41)
        {
            AddColumnIfMissing("images", "content_sha256", "TEXT");
            ContentDerivativeMigration.Apply(_conn);
        }
        if (schemaVersion < 42)
        {
            using var videoIdentityMigration = _conn.BeginTransaction();
            AddColumnIfMissing("videos", "sha256", "TEXT");
            using var migration = Command("CREATE INDEX IF NOT EXISTS idx_videos_sha256 ON videos(sha256); PRAGMA user_version=42;");
            migration.ExecuteNonQuery();
            videoIdentityMigration.Commit();
        }
        if (schemaVersion < 43) AnalysisBillingMigration.Apply(_conn);
        if (schemaVersion < 44)
        {
            VideoContentMigration.Apply(_conn, connection =>
            {
                MirrorChangeMigration.Apply(connection);
                using var version44 = connection.CreateCommand();
                version44.CommandText = "PRAGMA user_version=44";
                version44.ExecuteNonQuery();
            });
        }
        if (schemaVersion < 45) VideoMetadataIdentityMigration.Apply(_conn);
        if (schemaVersion < 46) SpaceSyncIdentityMigration.Apply(_conn);
        if (schemaVersion < 47)
        {
            using var classificationMigration = _conn.BeginTransaction();
            using var migration = Command("""
                CREATE TABLE IF NOT EXISTS image_classification_assertions (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                    content_sha256 TEXT,
                    concept_id TEXT NOT NULL,
                    source_kind TEXT NOT NULL CHECK(source_kind IN ('metadata_rule','vision_model','user','legacy')),
                    source_version TEXT NOT NULL,
                    assertion_state TEXT NOT NULL CHECK(assertion_state IN ('suggested','automatic','user_confirmed','legacy_effective')),
                    review_state TEXT NOT NULL CHECK(review_state IN ('pending','accepted','rejected','retracted')),
                    confidence REAL,
                    evidence_ref TEXT,
                    evidence_fingerprint TEXT,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    reviewed_utc TEXT,
                    UNIQUE(image_id, concept_id, source_kind, source_version)
                );
                CREATE INDEX IF NOT EXISTS idx_classification_assertions_image
                    ON image_classification_assertions(image_id, assertion_state, review_state);
                CREATE INDEX IF NOT EXISTS idx_classification_assertions_content
                    ON image_classification_assertions(content_sha256, concept_id, assertion_state);
                CREATE TABLE IF NOT EXISTS image_classification_rejections (
                    image_id INTEGER REFERENCES images(id) ON DELETE CASCADE,
                    content_sha256 TEXT,
                    concept_id TEXT NOT NULL,
                    source_scope TEXT NOT NULL,
                    rejected_utc TEXT NOT NULL,
                    CHECK((image_id IS NOT NULL AND content_sha256 IS NULL) OR
                          (image_id IS NULL AND content_sha256 IS NOT NULL))
                );
                CREATE UNIQUE INDEX IF NOT EXISTS idx_classification_rejections_image
                    ON image_classification_rejections(image_id, concept_id, source_scope)
                    WHERE image_id IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS idx_classification_rejections_content
                    ON image_classification_rejections(content_sha256, concept_id, source_scope)
                    WHERE content_sha256 IS NOT NULL;
                CREATE INDEX IF NOT EXISTS idx_classification_rejections_concept
                    ON image_classification_rejections(concept_id, source_scope);
                CREATE TABLE IF NOT EXISTS classification_runs (
                    run_id TEXT PRIMARY KEY,
                    status TEXT NOT NULL CHECK(status IN ('running','paused','cancelled','interrupted','completed','partial_failed')),
                    scope_root TEXT,
                    cursor_image_id INTEGER NOT NULL DEFAULT 0,
                    discovered_count INTEGER NOT NULL DEFAULT 0,
                    processed_count INTEGER NOT NULL DEFAULT 0,
                    failed_count INTEGER NOT NULL DEFAULT 0,
                    last_error_code TEXT,
                    started_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    finished_utc TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_classification_runs_status
                    ON classification_runs(status, updated_utc DESC);
                INSERT OR IGNORE INTO image_classification_assertions(
                    image_id,content_sha256,concept_id,source_kind,source_version,assertion_state,review_state,
                    confidence,evidence_fingerprint,created_utc,updated_utc)
                SELECT vc.image_id,
                    CASE WHEN length(i.sha256)=64 AND i.sha256 NOT GLOB '*[^0-9A-Fa-f]*' THEN lower(i.sha256) END,
                    vc.concept_id,
                    CASE WHEN vc.state='accepted' THEN 'legacy' ELSE 'vision_model' END,
                    vc.model_version,
                    CASE WHEN vc.state='accepted' THEN 'legacy_effective' ELSE 'suggested' END,
                    CASE WHEN vc.state='accepted' THEN 'accepted' ELSE 'pending' END,
                    vc.confidence, vc.model_version, vc.created_utc, vc.created_utc
                FROM image_visual_concepts vc JOIN images i ON i.id=vc.image_id;
                INSERT OR IGNORE INTO image_classification_rejections(image_id,content_sha256,concept_id,source_scope,rejected_utc)
                SELECT image_id,NULL,concept_id,'vision_model',rejected_utc FROM visual_concept_rejections;
                PRAGMA user_version=47;
                """);
            migration.Transaction = classificationMigration;
            migration.ExecuteNonQuery();
            classificationMigration.Commit();
        }
        if (schemaVersion < 48)
        {
            using var semanticClusterMigration = _conn.BeginTransaction();
            using var migration = Command("""
                CREATE TABLE IF NOT EXISTS semantic_content_clusters (
                    cluster_key TEXT PRIMARY KEY,
                    model_version TEXT NOT NULL,
                    display_name TEXT NOT NULL,
                    confidence REAL NOT NULL,
                    member_count INTEGER NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS semantic_content_cluster_members (
                    cluster_key TEXT NOT NULL REFERENCES semantic_content_clusters(cluster_key) ON DELETE CASCADE,
                    image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                    similarity REAL NOT NULL,
                    PRIMARY KEY(cluster_key,image_id)
                );
                CREATE INDEX IF NOT EXISTS idx_semantic_cluster_members_image
                    ON semantic_content_cluster_members(image_id);
                PRAGMA user_version=48;
                """);
            migration.Transaction = semanticClusterMigration;
            migration.ExecuteNonQuery();
            semanticClusterMigration.Commit();
        }
        if (schemaVersion < 49)
        {
            AddColumnIfMissing("semantic_content_cluster_members", "semantic_signature", "TEXT NOT NULL DEFAULT ''");
            using var version49 = Command("PRAGMA user_version=49");
            version49.ExecuteNonQuery();
        }
        if (schemaVersion < 50)
        {
            using var migration = Command("""
                CREATE TABLE IF NOT EXISTS semantic_cluster_settings (
                    id INTEGER PRIMARY KEY CHECK(id=1),
                    automatic INTEGER NOT NULL DEFAULT 1,
                    manual_threshold REAL NOT NULL DEFAULT 0.82,
                    recommended_threshold REAL NOT NULL DEFAULT 0.82,
                    recommendation_fingerprint TEXT NOT NULL DEFAULT '',
                    updated_utc TEXT NOT NULL
                );
                INSERT OR IGNORE INTO semantic_cluster_settings(id,automatic,manual_threshold,recommended_threshold,recommendation_fingerprint,updated_utc)
                VALUES(1,1,0.82,0.82,'',datetime('now'));
                PRAGMA user_version=50;
                """);
            migration.ExecuteNonQuery();
        }
        if (schemaVersion < 51)
        {
            using var migration = _conn.BeginTransaction();
            using var command = Command("SELECT name FROM sqlite_master WHERE type='table' AND name IN ('image_classification_assertions','image_classification_rejections','image_visual_concepts','visual_concept_rejections','semantic_content_clusters','semantic_content_cluster_members','semantic_cluster_settings')");
            var tables = new List<string>();
            using (var row = command.ExecuteReader()) while (row.Read()) tables.Add(row.GetString(0));
            foreach (var table in tables)
            foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var quoted = table.Replace("\"", "\"\"", StringComparison.Ordinal);
                using var trigger = Command($"CREATE TRIGGER IF NOT EXISTS \"mirror_metadata_{quoted}_{operation}\" AFTER {operation} ON \"{quoted}\" BEGIN UPDATE mirror_revision SET metadata_revision=metadata_revision+1 WHERE id=1; END;");
                trigger.Transaction = migration;
                trigger.ExecuteNonQuery();
            }
            using var version51 = Command("PRAGMA user_version=51");
            version51.Transaction = migration;
            version51.ExecuteNonQuery();
            migration.Commit();
        }
        if (schemaVersion < 52)
        {
            using var migration = _conn.BeginTransaction();
            using (var setup = Command("""
                CREATE TABLE IF NOT EXISTS sync_suppression(id INTEGER PRIMARY KEY CHECK(id=1));
                CREATE TABLE IF NOT EXISTS sync_metadata_changes(
                    change_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    publisher_id TEXT NOT NULL,
                    global_image_id TEXT NOT NULL,
                    changed_utc TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_sync_metadata_changes_publisher
                    ON sync_metadata_changes(publisher_id,change_id);
                """))
            { setup.Transaction = migration; setup.ExecuteNonQuery(); }
            if (ColumnExists("sync_publishers", "downloaded_sequence") is false)
            {
                using var add = Command("ALTER TABLE sync_publishers ADD COLUMN downloaded_sequence INTEGER NOT NULL DEFAULT 0");
                add.Transaction = migration; add.ExecuteNonQuery();
            }

            foreach (var table in new[] { "image_classification_assertions", "image_classification_rejections", "image_visual_concepts", "visual_concept_rejections", "semantic_content_clusters", "semantic_content_cluster_members", "semantic_cluster_settings" })
            {
            if (!TableExists(table)) continue;
            foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var quoted = table.Replace("\"", "\"\"", StringComparison.Ordinal);
                using var drop = Command($"DROP TRIGGER IF EXISTS \"mirror_metadata_{quoted}_{operation}\"");
                drop.Transaction = migration; drop.ExecuteNonQuery();
                using var mirror = Command($"CREATE TRIGGER \"mirror_metadata_{quoted}_{operation}\" AFTER {operation} ON \"{quoted}\" WHEN NOT EXISTS(SELECT 1 FROM sync_suppression WHERE id=1) BEGIN UPDATE mirror_revision SET metadata_revision=metadata_revision+1 WHERE id=1; END;");
                mirror.Transaction = migration; mirror.ExecuteNonQuery();
            }
            }

            foreach (var (table, imageExpression) in new[]
            {
                ("image_classification_assertions", "{ROW}.image_id"),
                ("image_classification_rejections", "{ROW}.image_id"),
                ("semantic_content_cluster_members", "{ROW}.image_id")
            })
            {
            if (!TableExists(table)) continue;
            foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var row = operation == "DELETE" ? "OLD" : "NEW";
                var quoted = table.Replace("\"", "\"\"", StringComparison.Ordinal);
                using var trigger = Command($"""
                    CREATE TRIGGER IF NOT EXISTS "space_sync_{quoted}_{operation.ToLowerInvariant()}" AFTER {operation} ON "{quoted}"
                    WHEN NOT EXISTS(SELECT 1 FROM sync_suppression WHERE id=1)
                    BEGIN
                        INSERT INTO sync_metadata_changes(publisher_id,global_image_id,changed_utc)
                        SELECT publisher_id,global_id,strftime('%Y-%m-%dT%H:%M:%fZ','now')
                        FROM sync_entity_identities
                        WHERE kind='image' AND target_id={imageExpression.Replace("{ROW}", row, StringComparison.Ordinal)};
                    END;
                    """);
                trigger.Transaction = migration; trigger.ExecuteNonQuery();
            }
            }
            foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                if (!TableExists("semantic_content_clusters")) break;
                var row = operation == "DELETE" ? "OLD" : "NEW";
                using var trigger = Command($"""
                    CREATE TRIGGER IF NOT EXISTS "space_sync_semantic_content_clusters_{operation.ToLowerInvariant()}"
                    AFTER {operation} ON semantic_content_clusters
                    WHEN NOT EXISTS(SELECT 1 FROM sync_suppression WHERE id=1)
                    BEGIN
                        INSERT INTO sync_metadata_changes(publisher_id,global_image_id,changed_utc)
                        SELECT e.publisher_id,e.global_id,strftime('%Y-%m-%dT%H:%M:%fZ','now')
                        FROM semantic_content_cluster_members m
                        JOIN sync_entity_identities e ON e.kind='image' AND e.target_id=m.image_id
                        WHERE m.cluster_key={row}.cluster_key;
                    END;
                    """);
                trigger.Transaction = migration; trigger.ExecuteNonQuery();
            }
            using (var version52 = Command("PRAGMA user_version=52"))
            { version52.Transaction = migration; version52.ExecuteNonQuery(); }
            migration.Commit();
        }
        if (schemaVersion < 53)
        {
            using var migration = _conn.BeginTransaction();
            if (ColumnExists("sync_metadata_changes", "media_kind") is false)
            {
                using var add = Command("ALTER TABLE sync_metadata_changes ADD COLUMN media_kind TEXT NOT NULL DEFAULT 'image'");
                add.Transaction = migration; add.ExecuteNonQuery();
            }
            foreach (var (table, kind, identityKind, keyExpression) in new[]
            {
                ("cloud_vision_analyses", "image", "image", "{ROW}.image_id"),
                ("video_summaries", "video", "video", "v.id"),
                ("video_transcripts", "video", "video", "v.id")
            })
            {
            if (!TableExists(table)) continue;
            foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var row = operation == "DELETE" ? "OLD" : "NEW";
                var quoted = table.Replace("\"", "\"\"", StringComparison.Ordinal);
                using var drop = Command($"DROP TRIGGER IF EXISTS \"space_sync_{quoted}_{operation.ToLowerInvariant()}\"");
                drop.Transaction = migration; drop.ExecuteNonQuery();
                var target = keyExpression == "v.id" ? $"{row}." + (kind == "video" ? "video_id" : "image_id") : keyExpression.Replace("{ROW}", row, StringComparison.Ordinal);
                var joins = kind == "video" ? $"JOIN videos v ON v.content_id={row}.video_id " : string.Empty;
                var identityTarget = kind == "video" ? "v.id" : target;
                using var trigger = Command($"""
                    CREATE TRIGGER "space_sync_{quoted}_{operation.ToLowerInvariant()}" AFTER {operation} ON "{quoted}"
                    WHEN NOT EXISTS(SELECT 1 FROM sync_suppression WHERE id=1)
                    BEGIN
                        INSERT INTO sync_metadata_changes(publisher_id,global_image_id,changed_utc,media_kind)
                        SELECT e.publisher_id,e.global_id,strftime('%Y-%m-%dT%H:%M:%fZ','now'),'{kind}'
                        FROM sync_entity_identities e {joins}
                        WHERE e.kind='{identityKind}' AND e.target_id={identityTarget};
                    END;
                    """);
                trigger.Transaction = migration; trigger.ExecuteNonQuery();
            }
            }
            using (var version53 = Command("PRAGMA user_version=53"))
            { version53.Transaction = migration; version53.ExecuteNonQuery(); }
            migration.Commit();
        }
        if (schemaVersion < 54)
        {
            using var migration = _conn.BeginTransaction();
            using (var setup = Command("""
                CREATE TABLE IF NOT EXISTS sync_imported_metadata_edits(
                    publisher_id TEXT NOT NULL,
                    operation_id TEXT NOT NULL,
                    PRIMARY KEY(publisher_id,operation_id));
                PRAGMA user_version=54;
                """))
            { setup.Transaction = migration; setup.ExecuteNonQuery(); }
            migration.Commit();
        }
        if (schemaVersion < 55)
        {
            using var migration = _conn.BeginTransaction();
            foreach (var (table, joins, predicate) in new[]
            {
                ("detected_faces", "", "e.target_id={ROW}.image_id"),
                ("image_tags", "", "e.target_id={ROW}.image_id"),
                ("album_images", "", "e.target_id={ROW}.image_id"),
                ("image_locations", "", "e.target_id={ROW}.image_id"),
                ("face_person_assignments", "JOIN detected_faces f ON f.image_id=e.target_id", "f.id={ROW}.face_id"),
                ("face_review_states", "JOIN detected_faces f ON f.image_id=e.target_id", "f.id={ROW}.face_id"),
                ("face_corrections", "JOIN detected_faces f ON f.image_id=e.target_id", "f.id={ROW}.face_id")
            })
            {
            if (!TableExists(table)) continue;
            foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var row = operation == "DELETE" ? "OLD" : "NEW";
                var quoted = table.Replace("\"", "\"\"", StringComparison.Ordinal);
                using var trigger = Command($"""
                    CREATE TRIGGER IF NOT EXISTS "space_sync_{quoted}_{operation.ToLowerInvariant()}" AFTER {operation} ON "{quoted}"
                    WHEN NOT EXISTS(SELECT 1 FROM sync_suppression WHERE id=1)
                    BEGIN
                        INSERT INTO sync_metadata_changes(publisher_id,global_image_id,changed_utc,media_kind)
                        SELECT e.publisher_id,e.global_id,strftime('%Y-%m-%dT%H:%M:%fZ','now'),'image'
                        FROM sync_entity_identities e {joins}
                        WHERE e.kind='image' AND {predicate.Replace("{ROW}", row, StringComparison.Ordinal)};
                    END;
                    """);
                trigger.Transaction = migration; trigger.ExecuteNonQuery();
            }
            }
            using (var version55 = Command("PRAGMA user_version=55"))
            { version55.Transaction = migration; version55.ExecuteNonQuery(); }
            migration.Commit();
        }
        if (schemaVersion < 56)
        {
            using var migration = _conn.BeginTransaction();
            foreach (var table in new[] { "video_keyframes", "video_detected_faces" })
            {
            if (!TableExists(table)) continue;
            foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var row = operation == "DELETE" ? "OLD" : "NEW";
                var quoted = table.Replace("\"", "\"\"", StringComparison.Ordinal);
                using var trigger = Command($"""
                    CREATE TRIGGER IF NOT EXISTS "space_sync_{quoted}_{operation.ToLowerInvariant()}" AFTER {operation} ON "{quoted}"
                    WHEN NOT EXISTS(SELECT 1 FROM sync_suppression WHERE id=1)
                    BEGIN
                        INSERT INTO sync_metadata_changes(publisher_id,global_image_id,changed_utc,media_kind)
                        SELECT e.publisher_id,e.global_id,strftime('%Y-%m-%dT%H:%M:%fZ','now'),'video'
                        FROM videos v JOIN sync_entity_identities e ON e.kind='video' AND e.target_id=v.id
                        WHERE v.content_id={row}.video_id;
                    END;
                    """);
                trigger.Transaction = migration; trigger.ExecuteNonQuery();
            }
            }
            using (var version56 = Command("PRAGMA user_version=56"))
            { version56.Transaction = migration; version56.ExecuteNonQuery(); }
            migration.Commit();
        }
        if (schemaVersion < 57)
            SpaceMetadataSuppressionMigration.Apply(_conn);
        if (schemaVersion < 58)
            SpaceMetadataJournalMigration.Apply(_conn);
        if (schemaVersion < 59)
            SpaceIdentityAdoptionMigration.Apply(_conn);
        if (schemaVersion < 60)
            ClassificationOwnershipMigration.Apply(_conn);
        if (schemaVersion < 61)
            SpaceInspectionMigration.Apply(_conn);
        if (schemaVersion < 62)
            MetadataCausalMigration.Apply(_conn);
        if (schemaVersion < 63)
            VideoMetadataOwnershipMigration.Apply(_conn);
        if (schemaVersion < 64)
            MetadataConflictReviewMigration.Apply(_conn);
        if (schemaVersion < 65)
            SpacePreferenceMigration.Apply(_conn);
        if (schemaVersion < 66)
            MetadataPagingMigration.Apply(_conn);
        if (schemaVersion < 67)
            VideoContentIdentityMappingMigration.Apply(_conn);
        if (schemaVersion < 68)
            ClusterModelPreferenceMigration.Apply(_conn);
        if (schemaVersion < 69)
            FaceManualStateMigration.Apply(_conn);
        if (schemaVersion < 70)
            FaceRejectionMigration.Apply(_conn);
        if (schemaVersion < 71)
            VideoFaceOwnershipMigration.Apply(_conn);
        if (schemaVersion < 72)
            VideoFaceManualMigration.Apply(_conn);
        if (schemaVersion < 73)
            PhotoFaceCacheOwnershipMigration.Apply(_conn);
        if (schemaVersion < 74)
            PhotoClassificationIdentityMigration.Apply(_conn);
        if (schemaVersion < 75)
            PhotoClassificationMetadataMigration.Apply(_conn);
        if (schemaVersion < 76)
            PhotoClassificationContentInvalidationMigration.Apply(_conn);
        if (schemaVersion < 77)
            CatalogRetirementMigration.Apply(_conn);
        if (schemaVersion < 78)
            CatalogRetirementBaselineMigration.Apply(_conn);
        if (schemaVersion < 79)
            CatalogRetirementReceiptMigration.Apply(_conn);
        if (schemaVersion < 80)
            CatalogRetirementOrderingMigration.Apply(_conn);
        if (schemaVersion < 81)
            CatalogRetirementFenceMigration.Apply(_conn);
        if (schemaVersion < 82)
            CatalogGenerationMigration.Apply(_conn);
        if (schemaVersion < 83)
            CatalogCompletionInboxMigration.Apply(_conn);
        if (schemaVersion < 84)
            CatalogPurgedReceiptMigration.Apply(_conn);
        if (schemaVersion < 85)
            CatalogRetirementCompactionMigration.Apply(_conn);
        if (schemaVersion < 86)
            CatalogCompletionReviewMigration.Apply(_conn);
        if (schemaVersion < 87)
            DerivedMetadataDeletionMigration.Apply(_conn);
        if (schemaVersion < 88)
            FaceCandidateSynchronizationMigration.Apply(_conn);
        if (schemaVersion < 89)
            SceneDescriptionSyncMigration.Apply(_conn);
        if (schemaVersion < 90)
            FaceCandidateAdoptionMigration.Apply(_conn);
        if (schemaVersion < 91)
            TrainingSyncBaselineMigration.Apply(_conn);
        if (schemaVersion < 92)
            DescriptionSyncMigration.Apply(_conn);
        if (schemaVersion < 93)
            ClassificationV2Migration.Apply(_conn);
        if (schemaVersion < 94)
        {
            DescriptionDeltaMigration.Apply(_conn);
            ArchiveDescriptionSnapshot(new GatewayMetadata([], [], [], [], [], [], [], GetAllMirroredVideoSummaries(),
                CloudVisionAnalyses: GetAllMirroredCloudVisionAnalyses()));
        }
        if (schemaVersion < 95)
            MigrateFaceClassificationOutbox();
        }
        catch
        {
            _conn.Dispose();
            _lifetimeLease?.Dispose();
            throw;
        }
    }


    public SqliteCommand Command(string sql)
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    private bool ColumnExists(string table, string column)
    {
        using var command = _conn.CreateCommand();
        command.CommandText = $"PRAGMA table_info([{table.Replace("]", "]]", StringComparison.Ordinal)}])";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private bool TableExists(string table)
    {
        using var command = _conn.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1";
        command.Parameters.AddWithValue("$name", table);
        return command.ExecuteScalar() is not null;
    }

    private void AddColumnIfMissing(string table, string column, string definition)
    {
        if (ColumnExists(table, column)) return;
        using var command = _conn.CreateCommand();
        command.CommandText = $"ALTER TABLE [{table.Replace("]", "]]", StringComparison.Ordinal)}] ADD COLUMN [{column.Replace("]", "]]", StringComparison.Ordinal)}] {definition}";
        command.ExecuteNonQuery();
    }

    private static string Fmt(DateTime dt) => dt.ToUniversalTime().ToString("o");

    private static DateTime Parse(string s) =>
        DateTime.Parse(s, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();

    public SourceFolder AddSource(string path, bool reconcileAliases = false)
    {
        path = Picer.Core.Indexing.MediaSourcePath.ForStorage(path);
        using (var existing = Command("SELECT id,path,added_utc FROM sources WHERE path=$path"))
        {
            existing.Parameters.AddWithValue("$path", path);
            using var reader = existing.ExecuteReader();
            if (reader.Read() && !reconcileAliases) return new SourceFolder { Id = reader.GetInt64(0), Path = reader.GetString(1), AddedUtc = Parse(reader.GetString(2)) };
        }
        var equivalent = GetSources().Where(source => string.Equals(
            Picer.Core.Indexing.MediaSourcePath.Normalize(source.Path),
            Picer.Core.Indexing.MediaSourcePath.Normalize(path), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (equivalent.Length > 0)
        {
            // Keep existing IDs, media and source-specific state. Remove only entirely unused aliases.
            var chosen = equivalent.OrderByDescending(source => source.ImageCount).ThenBy(source => source.Id).First();
            foreach (var alias in equivalent.Where(source => source.Id != chosen.Id))
            {
                using (var moveState = Command("""
                    INSERT OR IGNORE INTO burst_source_state(source_id,algorithm_version,last_indexed_utc,updated_utc)
                    SELECT $target,algorithm_version,last_indexed_utc,updated_utc FROM burst_source_state WHERE source_id=$id
                    AND NOT EXISTS(SELECT 1 FROM images WHERE source_id=$id)
                    AND NOT EXISTS(SELECT 1 FROM videos WHERE source_id=$id)
                    AND NOT EXISTS(SELECT 1 FROM burst_groups WHERE source_id=$id);
                    DELETE FROM burst_source_state WHERE source_id=$id
                    AND NOT EXISTS(SELECT 1 FROM images WHERE source_id=$id)
                    AND NOT EXISTS(SELECT 1 FROM videos WHERE source_id=$id)
                    AND NOT EXISTS(SELECT 1 FROM burst_groups WHERE source_id=$id);
                    """))
                {
                    moveState.Parameters.AddWithValue("$target", chosen.Id);
                    moveState.Parameters.AddWithValue("$id", alias.Id);
                    moveState.ExecuteNonQuery();
                }
                using var cleanup = Command("""
                    DELETE FROM sources WHERE id=$id
                    AND NOT EXISTS(SELECT 1 FROM images WHERE source_id=$id)
                    AND NOT EXISTS(SELECT 1 FROM videos WHERE source_id=$id)
                    AND NOT EXISTS(SELECT 1 FROM burst_groups WHERE source_id=$id)
                    AND NOT EXISTS(SELECT 1 FROM burst_source_state WHERE source_id=$id)
                    """);
                cleanup.Parameters.AddWithValue("$id", alias.Id);
                cleanup.ExecuteNonQuery();
            }
            using var rename = Command("UPDATE sources SET path=$path WHERE id=$id AND NOT EXISTS(SELECT 1 FROM sources WHERE path=$path AND id<>$id)");
            rename.Parameters.AddWithValue("$id", chosen.Id);
            rename.Parameters.AddWithValue("$path", path);
            rename.ExecuteNonQuery();
            return GetSources().Single(source => source.Id == chosen.Id);
        }
        using var select = Command("SELECT id, path, added_utc FROM sources WHERE path = $p");
        select.Parameters.AddWithValue("$p", path);
        using (var r = select.ExecuteReader())
        {
            if (r.Read())
                return new SourceFolder
                {
                    Id = r.GetInt64(0),
                    Path = r.GetString(1),
                    AddedUtc = Parse(r.GetString(2))
                };
        }

        using var insert = Command("INSERT INTO sources (path, added_utc) VALUES ($p, $a); SELECT last_insert_rowid();");
        insert.Parameters.AddWithValue("$p", path);
        insert.Parameters.AddWithValue("$a", Fmt(DateTime.UtcNow));
        var id = (long)insert.ExecuteScalar()!;
        return new SourceFolder { Id = id, Path = path, AddedUtc = DateTime.UtcNow };
    }

    public bool RemoveSource(long id)
    {
        using var cmd = Command("DELETE FROM sources WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public List<SourceFolder> GetSources()
    {
        using var cmd = Command("""
            SELECT s.id, s.path, s.added_utc, COUNT(i.id)
            FROM sources s
            LEFT JOIN images i ON i.source_id = s.id AND i.status = 'active'
            GROUP BY s.id
            ORDER BY s.path
            """);
        var list = new List<SourceFolder>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new SourceFolder
            {
                Id = r.GetInt64(0),
                Path = r.GetString(1),
                AddedUtc = Parse(r.GetString(2)),
                ImageCount = (int)r.GetInt64(3)
            });
        }
        return list;
    }

    public List<ImageLocationHierarchyRow> GetImageLocationHierarchyRows()
    {
        using var connection = OpenReadConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.id, CASE WHEN i.gps IS NOT NULL AND i.gps<>'' THEN 1 ELSE 0 END,
                   l.country,l.province,l.city,l.county,l.district,l.town,l.village
            FROM images i
            LEFT JOIN image_locations l ON l.image_id=i.id
            WHERE i.status='active'
            ORDER BY COALESCE(l.country,''),COALESCE(l.province,''),COALESCE(l.city,''),i.id
            """;
        var rows = new List<ImageLocationHierarchyRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new(
                reader.GetInt64(0), reader.GetInt64(1) == 1,
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        return rows;
    }

    public List<LocationHierarchyChoice> GetLocationHierarchyChoices()
    {
        var choices = new Dictionary<string, LocationHierarchyChoice>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in GetImageLocationHierarchyRows().Where(row => !string.IsNullOrWhiteSpace(row.Country)))
        {
            string?[] values = [row.Country, row.Province, row.City, row.County, row.District, row.Town, row.Village];
            var current = new string?[7];
            for (var index = 0; index < values.Length; index++)
            {
                if (string.IsNullOrWhiteSpace(values[index])) continue;
                current[index] = values[index]!.Trim();
                var display = string.Join(" / ", current.Where(value => !string.IsNullOrWhiteSpace(value)));
                choices.TryAdd(display, new(display, current[0], current[1], current[2], current[3], current[4], current[5], current[6]));
            }
        }
        return choices.Values.OrderBy(choice => choice.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public void SetImageLocation(long imageId, LocationHierarchyChoice location)
    {
        SetImageLocations([imageId], location);
    }

    public void SetImageLocations(IEnumerable<long> imageIds, LocationHierarchyChoice location)
    {
        var ids = imageIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        var display = string.Join("，", new[] { location.Village, location.Town, location.District, location.County,
            location.City, location.Province, location.Country }.Where(value => !string.IsNullOrWhiteSpace(value)));
        foreach (var imageId in ids)
        {
            using var coordinates = connection.CreateCommand();
            coordinates.Transaction = transaction;
            coordinates.CommandText = "SELECT COALESCE(gps,'') FROM images WHERE id=$image";
            coordinates.Parameters.AddWithValue("$image", imageId);
            var gpsValue = coordinates.ExecuteScalar();
            if (gpsValue is null) throw new InvalidOperationException($"照片索引不存在：{imageId}");
            var gps = (string)gpsValue;
            var latitude = 0d;
            var longitude = 0d;
            GeoPlaceResolver.TryParseCoordinates(gps, out latitude, out longitude);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO image_locations(image_id,latitude,longitude,country,province,city,county,district,town,village,display_name,search_text,resolved_utc)
                VALUES($image,$latitude,$longitude,$country,$province,$city,$county,$district,$town,$village,$display,$display,$now)
                ON CONFLICT(image_id) DO UPDATE SET country=excluded.country,province=excluded.province,city=excluded.city,
                    county=excluded.county,district=excluded.district,town=excluded.town,village=excluded.village,
                    display_name=excluded.display_name,search_text=excluded.search_text,resolved_utc=excluded.resolved_utc
                """;
            command.Parameters.AddWithValue("$image", imageId);
            command.Parameters.AddWithValue("$latitude", latitude);
            command.Parameters.AddWithValue("$longitude", longitude);
            command.Parameters.AddWithValue("$country", (object?)location.Country ?? DBNull.Value);
            command.Parameters.AddWithValue("$province", (object?)location.Province ?? DBNull.Value);
            command.Parameters.AddWithValue("$city", (object?)location.City ?? DBNull.Value);
            command.Parameters.AddWithValue("$county", (object?)location.County ?? DBNull.Value);
            command.Parameters.AddWithValue("$district", (object?)location.District ?? DBNull.Value);
            command.Parameters.AddWithValue("$town", (object?)location.Town ?? DBNull.Value);
            command.Parameters.AddWithValue("$village", (object?)location.Village ?? DBNull.Value);
            command.Parameters.AddWithValue("$display", display);
            command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public SourceFolder? GetSource(long id)
    {
        using var cmd = Command("SELECT id, path, added_utc FROM sources WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return null;
        return new SourceFolder
        {
            Id = r.GetInt64(0),
            Path = r.GetString(1),
            AddedUtc = Parse(r.GetString(2))
        };
    }

    public ImageRecord? GetImage(long id)
    {
        using var cmd = Command("SELECT * FROM images WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecord(r) : null;
    }

    public ImageRecord? GetImageByPath(string path, bool anyStatus = false)
    {
        var sql = anyStatus
            ? "SELECT * FROM images WHERE path = $p"
            : "SELECT * FROM images WHERE path = $p AND status = 'active'";
        using var cmd = Command(sql);
        cmd.Parameters.AddWithValue("$p", path);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecord(r) : null;
    }

    private ImageRecord? GetImageByPathInTransaction(string path, bool anyStatus, SqliteTransaction tx)
    {
        var sql = anyStatus
            ? "SELECT * FROM images WHERE path = $p"
            : "SELECT * FROM images WHERE path = $p AND status = 'active'";
        using var cmd = Command(sql);
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$p", path);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecord(r) : null;
    }

    public List<ImageRecord> GetImages(long? sourceId = null, bool includeMissing = true)
    {
        var sql = "SELECT * FROM images WHERE 1=1";
        using var cmd = Command(sql);
        if (sourceId is not null)
        {
            cmd.CommandText += " AND source_id = $s";
            cmd.Parameters.AddWithValue("$s", sourceId.Value);
        }
        if (!includeMissing)
            cmd.CommandText += " AND status = 'active'";
        cmd.CommandText += " ORDER BY taken_utc IS NULL, taken_utc DESC, path";

        var list = new List<ImageRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(ReadRecord(r));
        return list;
    }

    public int GetImageCount(long? sourceId = null, bool includeMissing = false)
    {
        using var cmd = Command("SELECT COUNT(*) FROM images WHERE ($source IS NULL OR source_id = $source) AND ($missing = 1 OR status = 'active')");
        cmd.Parameters.AddWithValue("source", sourceId is null ? DBNull.Value : sourceId.Value);
        cmd.Parameters.AddWithValue("missing", includeMissing ? 1 : 0);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public List<ImageRecord> GetMissingImages()
    {
        using var cmd = Command("SELECT * FROM images WHERE status = 'missing' ORDER BY path");
        var list = new List<ImageRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(ReadRecord(r));
        return list;
    }

    public List<ImageRecord> GetImagesByIds(IEnumerable<long> imageIds)
    {
        var ids = imageIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        using var command = Command("SELECT * FROM images WHERE id IN (SELECT value FROM json_each($ids)) ORDER BY id");
        command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids));
        using var reader = command.ExecuteReader();
        var result = new List<ImageRecord>();
        while (reader.Read()) result.Add(ReadRecord(reader));
        return result;
    }

    public List<ImageRecord> GetImagesInPathPrefix(long sourceId, string? directory, bool includeMissing = false, bool recursive = true)
    {
        var prefix = string.IsNullOrWhiteSpace(directory) ? null : directory.Replace('\\', '/').TrimEnd('/') + "/";
        using var command = Command("""
            SELECT * FROM images WHERE source_id=$source AND ($missing=1 OR status='active')
            AND ($prefix IS NULL OR (substr(replace(path,char(92),'/'),1,length($prefix))=$prefix COLLATE NOCASE
                AND ($recursive=1 OR instr(substr(replace(path,char(92),'/'),length($prefix)+1),'/')=0)))
            ORDER BY COALESCE(taken_utc,file_created_utc,modified_utc),id
            """);
        command.Parameters.AddWithValue("$source", sourceId);
        command.Parameters.AddWithValue("$prefix", (object?)prefix ?? DBNull.Value);
        command.Parameters.AddWithValue("$missing", includeMissing ? 1 : 0);
        command.Parameters.AddWithValue("$recursive", recursive ? 1 : 0);
        using var reader = command.ExecuteReader();
        var result = new List<ImageRecord>();
        while (reader.Read()) result.Add(ReadRecord(reader));
        return result;
    }

    public List<ImageRecord> GetImagesByPaths(IEnumerable<string> paths)
    {
        var pathList = paths.ToList();
        if (pathList.Count == 0)
            return new List<ImageRecord>();

        var list = new List<ImageRecord>();
        var batchSize = 500;
        for (int i = 0; i < pathList.Count; i += batchSize)
        {
            var batch = pathList.Skip(i).Take(batchSize).ToList();
            var placeholders = batch.Select((_, idx) => $"$p{idx}").ToArray();
            var sql = $"SELECT * FROM images WHERE path IN ({string.Join(",", placeholders)}) AND status = 'active'";
            using var cmd = Command(sql);
            for (int j = 0; j < batch.Count; j++)
                cmd.Parameters.AddWithValue(placeholders[j], batch[j]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(ReadRecord(r));
        }
        return list;
    }

    public List<ImageRecord> GetActiveImagesUnderDirectory(string directoryPath)
    {
        var normalized = Path.GetFullPath(directoryPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = normalized + Path.DirectorySeparatorChar;

        using var cmd = Command("""
            SELECT *
            FROM images
            WHERE status = 'active'
              AND substr(path, 1, length($prefix)) = $prefix COLLATE NOCASE
            ORDER BY COALESCE(taken_utc,file_created_utc,modified_utc) ASC, id ASC
            """);
        cmd.Parameters.AddWithValue("prefix", prefix);

        var list = new List<ImageRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadRecord(reader));
        return list;
    }

    public List<ImageRecord> GetActiveImagesInDirectory(string directoryPath, bool includeDescendants)
    {
        var records=GetActiveImagesUnderDirectory(directoryPath);
        if(includeDescendants)return records;
        var normalized=Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        return records.Where(record=>string.Equals(Path.GetDirectoryName(Path.GetFullPath(record.Path))?.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar),normalized,StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public ImageRecord UpsertImage(ImageRecord rec)
    {
        var existing = GetImageByPath(rec.Path, anyStatus: true);
        if (existing is null)
        {
            using var cmd = Command("""
                INSERT INTO images (source_id, path, file_size, modified_utc, sha256, width, height,
                                    taken_utc, camera, gps, thumb_path, status, indexed_utc, ahash, dhash, file_created_utc, content_sha256)
                VALUES ($sid, $p, $fs, $m, $sha, $w, $h, $t, $cam, $gps, $th, $st, $ix, $ah, $dh, $created, $csha);
                SELECT last_insert_rowid();
                """);
            BindRecord(cmd, rec);
            try
            {
                rec.Id = (long)cmd.ExecuteScalar()!;
            }
            catch (SqliteException) when (rec.SourceId > 0)
            {
                // Source not in DB — auto-register based on file parent directory
                rec.SourceId = AddSource(Path.GetDirectoryName(rec.Path)!).Id;
                cmd.Parameters["$sid"].Value = rec.SourceId;
                rec.Id = (long)cmd.ExecuteScalar()!;
            }
            return rec;
        }

        rec.Id = existing.Id;
        UpdateImage(rec);
        return rec;
    }

    /// <summary>Imports a read-only gateway record while preserving its server id.</summary>
    public void UpsertMirroredImage(ImageRecord rec)
    {
        using (var begin = Command("SAVEPOINT mirror_image_upsert")) begin.ExecuteNonQuery();
        try
        {
            UpsertMirroredImageCore(rec);
            using var release = Command("RELEASE mirror_image_upsert"); release.ExecuteNonQuery();
        }
        catch
        {
            using var rollback = Command("ROLLBACK TO mirror_image_upsert; RELEASE mirror_image_upsert"); rollback.ExecuteNonQuery();
            throw;
        }
    }

    private void UpsertMirroredImageCore(ImageRecord rec)
    {
        // Use UPDATE + conditional INSERT inside the savepoint: SQLite's UPSERT
        // DO UPDATE forces ABORT on nested derivative triggers, overriding their
        // INSERT OR IGNORE and rejecting updates to already-known content hashes.
        // A mirror may have been populated by an older source-path mapping.
        // Reconciliation is keyed by the authoritative image id, but SQLite
        // also enforces a unique path. Remove only the stale mirror row that
        // owns the incoming path; FK cascades clean its derived metadata.
        var pathOwner = GetImageByPath(rec.Path, anyStatus: true);
        if (pathOwner is not null && pathOwner.Id != rec.Id)
        {
            using var removeStale = Command("DELETE FROM images WHERE id=$id");
            removeStale.Parameters.AddWithValue("$id", pathOwner.Id);
            removeStale.ExecuteNonQuery();
        }
        var cmd = _mirroredImageCommand ??= Command("""
            UPDATE images SET source_id=$sid,path=$p,file_size=$fs,modified_utc=$m,sha256=$sha,width=$w,height=$h,
                taken_utc=$t,camera=$cam,gps=$gps,thumb_path=$th,status=$st,indexed_utc=$ix,ahash=$ah,dhash=$dh,
                file_created_utc=$created,content_sha256=$csha
            WHERE id=$id AND (source_id,path,file_size,modified_utc,sha256,width,height,taken_utc,camera,gps,thumb_path,
                status,indexed_utc,ahash,dhash,file_created_utc,content_sha256)
                IS NOT ($sid,$p,$fs,$m,$sha,$w,$h,$t,$cam,$gps,$th,$st,$ix,$ah,$dh,$created,$csha);
            INSERT INTO images (id, source_id, path, file_size, modified_utc, sha256, width, height,
                                taken_utc, camera, gps, thumb_path, status, indexed_utc, ahash, dhash, file_created_utc, content_sha256)
            SELECT $id, $sid, $p, $fs, $m, $sha, $w, $h, $t, $cam, $gps, $th, $st, $ix, $ah, $dh, $created, $csha
            WHERE NOT EXISTS(SELECT 1 FROM images WHERE id=$id);
            """);
        // CreateCommand captures the connection's current transaction. A cached
        // command must not retain the transaction from a previous mirror batch.
        using var transactionContext=_conn.CreateCommand();
        cmd.Transaction=transactionContext.Transaction;
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$id", rec.Id);
        BindRecord(cmd, rec);
        cmd.ExecuteNonQuery();
    }

    public void UpsertMirroredImageBatch(IReadOnlyList<ImageRecord> images)
    {
        using var transaction = BeginTransaction();
        foreach (var image in images) UpsertMirroredImage(image);
        transaction.Commit();
    }

    public void UpsertMirroredTag(Tag tag, SqliteTransaction? transaction = null)
    {
        using var cmd = Command("INSERT INTO tags(id,name,created_utc) VALUES($id,$name,$created) ON CONFLICT(id) DO UPDATE SET name=excluded.name,created_utc=excluded.created_utc WHERE tags.name IS NOT excluded.name OR tags.created_utc IS NOT excluded.created_utc");
        if (transaction is not null) cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$id", tag.Id); cmd.Parameters.AddWithValue("$name", tag.Name);
        cmd.Parameters.AddWithValue("$created", tag.CreatedUtc.ToUniversalTime().ToString("o")); cmd.ExecuteNonQuery();
    }

    public void UpsertMirroredAlbum(Album album, SqliteTransaction? transaction = null)
    {
        using var cmd = Command("INSERT INTO albums(id,name,creator_id,created_utc,description) VALUES($id,$name,$creator,$created,$description) ON CONFLICT(id) DO UPDATE SET name=excluded.name,creator_id=excluded.creator_id,created_utc=excluded.created_utc,description=excluded.description WHERE albums.name IS NOT excluded.name OR albums.creator_id IS NOT excluded.creator_id OR albums.created_utc IS NOT excluded.created_utc OR albums.description IS NOT excluded.description");
        if (transaction is not null) cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$id", album.Id); cmd.Parameters.AddWithValue("$name", album.Name);
        cmd.Parameters.AddWithValue("$creator", (object?)album.CreatorId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", album.CreatedUtc.ToUniversalTime().ToString("o"));
        cmd.Parameters.AddWithValue("$description", (object?)album.Description ?? DBNull.Value); cmd.ExecuteNonQuery();
    }

    public void UpsertMirroredPerson(PersonSummary person)
    {
        using var cmd = Command("INSERT INTO people(id,display_name,created_utc,updated_utc) VALUES($id,$name,$created,$updated) ON CONFLICT(id) DO UPDATE SET display_name=CASE WHEN EXISTS(SELECT 1 FROM metadata_edits WHERE kind='person' AND entity_id=$id AND field='name') THEN people.display_name ELSE excluded.display_name END,updated_utc=excluded.updated_utc WHERE people.display_name IS NOT excluded.display_name AND NOT EXISTS(SELECT 1 FROM metadata_edits WHERE kind='person' AND entity_id=$id AND field='name')");
        var now = DateTime.UtcNow.ToString("o");
        cmd.Parameters.AddWithValue("$id", person.Id); cmd.Parameters.AddWithValue("$name", person.DisplayName);
        cmd.Parameters.AddWithValue("$created", now); cmd.Parameters.AddWithValue("$updated", now); cmd.ExecuteNonQuery();
    }

    public void UpsertMirroredFace(GatewayDetectedFace face, SqliteTransaction? externalTransaction = null)
    {
        var cmd = _mirroredFaceCommand ??= Command("""
            INSERT INTO detected_faces(id,image_id,model_version,ordinal,box_x,box_y,box_width,box_height,confidence,landmarks_json,embedding,created_utc,is_archived)
            VALUES($id,$image,$model,$ordinal,$x,$y,$w,$h,$confidence,$landmarks,$embedding,$created,$archived)
            ON CONFLICT(id) DO UPDATE SET image_id=excluded.image_id,model_version=excluded.model_version,ordinal=excluded.ordinal,
              box_x=excluded.box_x,box_y=excluded.box_y,box_width=excluded.box_width,box_height=excluded.box_height,
              confidence=excluded.confidence,landmarks_json=excluded.landmarks_json,
              embedding=CASE WHEN detected_faces.model_version<>excluded.model_version OR detected_faces.image_id<>excluded.image_id THEN excluded.embedding ELSE COALESCE(excluded.embedding,detected_faces.embedding) END,created_utc=excluded.created_utc,is_archived=excluded.is_archived
              WHERE detected_faces.image_id IS NOT excluded.image_id OR detected_faces.model_version IS NOT excluded.model_version OR detected_faces.ordinal IS NOT excluded.ordinal OR detected_faces.box_x IS NOT excluded.box_x OR detected_faces.box_y IS NOT excluded.box_y OR detected_faces.box_width IS NOT excluded.box_width OR detected_faces.box_height IS NOT excluded.box_height OR detected_faces.confidence IS NOT excluded.confidence OR detected_faces.landmarks_json IS NOT excluded.landmarks_json OR detected_faces.created_utc IS NOT excluded.created_utc OR detected_faces.is_archived IS NOT excluded.is_archived
                OR detected_faces.embedding IS NOT CASE WHEN detected_faces.model_version<>excluded.model_version OR detected_faces.image_id<>excluded.image_id THEN excluded.embedding ELSE COALESCE(excluded.embedding,detected_faces.embedding) END
            """);
        using var transactionContext = _conn.CreateCommand();
        cmd.Transaction = externalTransaction ?? transactionContext.Transaction;
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$id", face.Id); cmd.Parameters.AddWithValue("$image", face.ImageId);
        cmd.Parameters.AddWithValue("$model", face.ModelVersion); cmd.Parameters.AddWithValue("$ordinal", face.Ordinal);
        cmd.Parameters.AddWithValue("$x", face.BoxX); cmd.Parameters.AddWithValue("$y", face.BoxY);
        cmd.Parameters.AddWithValue("$w", face.BoxWidth); cmd.Parameters.AddWithValue("$h", face.BoxHeight);
        cmd.Parameters.AddWithValue("$confidence", face.Confidence);
        cmd.Parameters.AddWithValue("$landmarks", (object?)face.LandmarksJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$embedding", (object?)face.Embedding ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$archived", face.IsArchived);
        cmd.Parameters.AddWithValue("$created", face.CreatedUtc); cmd.ExecuteNonQuery();
    }

    public void UpsertMirroredFaceAssignment(GatewayFaceAssignment assignment, SqliteTransaction? externalTransaction = null)
    {
        if(HasFaceManualState(assignment.FaceId,externalTransaction)) return;
        var cmd = _mirroredFaceAssignmentCommand ??= Command("""
            INSERT INTO face_person_assignments(face_id,person_id,state,confidence,assigned_by,updated_utc)
            VALUES($face,$person,$state,$confidence,$by,$updated)
            ON CONFLICT(face_id) DO UPDATE SET person_id=excluded.person_id,state=excluded.state,
              confidence=excluded.confidence,assigned_by=excluded.assigned_by,updated_utc=excluded.updated_utc
            WHERE excluded.updated_utc>=face_person_assignments.updated_utc
            """);
        using var transactionContext = _conn.CreateCommand();
        cmd.Transaction = externalTransaction ?? transactionContext.Transaction;
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$face", assignment.FaceId); cmd.Parameters.AddWithValue("$person", assignment.PersonId);
        cmd.Parameters.AddWithValue("$state", assignment.State); cmd.Parameters.AddWithValue("$confidence", (object?)assignment.Confidence ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$by", assignment.AssignedBy); cmd.Parameters.AddWithValue("$updated", assignment.UpdatedUtc);
        cmd.ExecuteNonQuery();
    }

    public void UpsertMirroredFaces(IReadOnlyList<GatewayDetectedFace> faces, IReadOnlyList<GatewayFaceAssignment> assignments, SqliteTransaction? externalTransaction = null)
    {
        using var ownedTransaction = externalTransaction is null ? BeginTransaction() : null;
        var transaction = externalTransaction ?? ownedTransaction!;
        using var faceCommand = Command("""
            INSERT INTO detected_faces(id,image_id,model_version,ordinal,box_x,box_y,box_width,box_height,confidence,landmarks_json,embedding,created_utc,is_archived)
            VALUES($id,$image,$model,$ordinal,$x,$y,$w,$h,$confidence,$landmarks,$embedding,$created,$archived)
            ON CONFLICT(id) DO UPDATE SET image_id=excluded.image_id,model_version=excluded.model_version,ordinal=excluded.ordinal,
              box_x=excluded.box_x,box_y=excluded.box_y,box_width=excluded.box_width,box_height=excluded.box_height,
              confidence=excluded.confidence,landmarks_json=excluded.landmarks_json,
              embedding=CASE WHEN detected_faces.model_version<>excluded.model_version OR detected_faces.image_id<>excluded.image_id THEN excluded.embedding ELSE COALESCE(excluded.embedding,detected_faces.embedding) END,created_utc=excluded.created_utc,is_archived=excluded.is_archived
              WHERE detected_faces.image_id IS NOT excluded.image_id OR detected_faces.model_version IS NOT excluded.model_version OR detected_faces.ordinal IS NOT excluded.ordinal OR detected_faces.box_x IS NOT excluded.box_x OR detected_faces.box_y IS NOT excluded.box_y OR detected_faces.box_width IS NOT excluded.box_width OR detected_faces.box_height IS NOT excluded.box_height OR detected_faces.confidence IS NOT excluded.confidence OR detected_faces.landmarks_json IS NOT excluded.landmarks_json OR detected_faces.created_utc IS NOT excluded.created_utc OR detected_faces.is_archived IS NOT excluded.is_archived
                OR detected_faces.embedding IS NOT CASE WHEN detected_faces.model_version<>excluded.model_version OR detected_faces.image_id<>excluded.image_id THEN excluded.embedding ELSE COALESCE(excluded.embedding,detected_faces.embedding) END
            """);
        faceCommand.Transaction = transaction;
        foreach (var face in faces)
        {
            faceCommand.Parameters.Clear();
            faceCommand.Parameters.AddWithValue("$id", face.Id); faceCommand.Parameters.AddWithValue("$image", face.ImageId);
            faceCommand.Parameters.AddWithValue("$model", face.ModelVersion); faceCommand.Parameters.AddWithValue("$ordinal", face.Ordinal);
            faceCommand.Parameters.AddWithValue("$x", face.BoxX); faceCommand.Parameters.AddWithValue("$y", face.BoxY);
            faceCommand.Parameters.AddWithValue("$w", face.BoxWidth); faceCommand.Parameters.AddWithValue("$h", face.BoxHeight);
            faceCommand.Parameters.AddWithValue("$confidence", face.Confidence);
            faceCommand.Parameters.AddWithValue("$landmarks", (object?)face.LandmarksJson ?? DBNull.Value);
            faceCommand.Parameters.AddWithValue("$embedding", (object?)face.Embedding ?? DBNull.Value);
            faceCommand.Parameters.AddWithValue("$archived", face.IsArchived);
            faceCommand.Parameters.AddWithValue("$created", face.CreatedUtc); faceCommand.ExecuteNonQuery();
        }
        using var assignmentCommand = Command("""
            INSERT INTO face_person_assignments(face_id,person_id,state,confidence,assigned_by,updated_utc)
            VALUES($face,$person,$state,$confidence,$by,$updated)
            ON CONFLICT(face_id) DO UPDATE SET person_id=excluded.person_id,state=excluded.state,
              confidence=excluded.confidence,assigned_by=excluded.assigned_by,updated_utc=excluded.updated_utc
              WHERE face_person_assignments.person_id IS NOT excluded.person_id OR face_person_assignments.state IS NOT excluded.state OR face_person_assignments.confidence IS NOT excluded.confidence OR face_person_assignments.assigned_by IS NOT excluded.assigned_by OR face_person_assignments.updated_utc IS NOT excluded.updated_utc
            """);
        assignmentCommand.Transaction = transaction;
        foreach (var assignment in assignments)
        {
            assignmentCommand.Parameters.Clear();
            assignmentCommand.Parameters.AddWithValue("$face", assignment.FaceId); assignmentCommand.Parameters.AddWithValue("$person", assignment.PersonId);
            assignmentCommand.Parameters.AddWithValue("$state", assignment.State); assignmentCommand.Parameters.AddWithValue("$confidence", (object?)assignment.Confidence ?? DBNull.Value);
            assignmentCommand.Parameters.AddWithValue("$by", assignment.AssignedBy); assignmentCommand.Parameters.AddWithValue("$updated", assignment.UpdatedUtc);
            assignmentCommand.ExecuteNonQuery();
        }
        var changedFaceIds = faces.Select(item => item.Id).Concat(assignments.Select(item => item.FaceId)).ToHashSet();
        ApplyFaceReviewDecisions(GetFaceReviewDecisions(transaction).Where(item => changedFaceIds.Contains(item.FaceId)).ToArray(), transaction);
        ownedTransaction?.Commit();
    }

    public IReadOnlyList<GatewayDetectedFace> GetAllMirroredFaces()
        => EnumerateMirroredFaces().ToArray();

    public IEnumerable<GatewayDetectedFace> EnumerateMirroredFaces()
    {
        using var command = Command("SELECT id,image_id,model_version,ordinal,box_x,box_y,box_width,box_height,confidence,landmarks_json,embedding,created_utc,is_archived FROM detected_faces ORDER BY id");
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return new GatewayDetectedFace(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7), reader.GetDouble(8),
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : (byte[])reader[10], reader.GetString(11), reader.GetBoolean(12));
    }

    public IReadOnlyList<GatewayFaceAssignment> GetAllMirroredFaceAssignments()
    {
        using var command = Command("SELECT face_id,person_id,state,confidence,assigned_by,updated_utc FROM face_person_assignments");
        using var reader = command.ExecuteReader();
        var result = new List<GatewayFaceAssignment>();
        while (reader.Read())
            result.Add(new GatewayFaceAssignment(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.GetString(4), reader.GetString(5)));
        return result;
    }

    public IReadOnlyList<GatewayFaceReviewState> GetAllMirroredFaceReviewStates()
    {
        using var command = Command("SELECT face_id,state,updated_utc FROM face_review_states");
        using var reader = command.ExecuteReader();
        var result = new List<GatewayFaceReviewState>();
        while (reader.Read()) result.Add(new GatewayFaceReviewState(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }

    public IReadOnlyList<GatewayFaceCandidateCluster> GetAllMirroredFaceCandidateClusters()
    {
        using var command = Command("SELECT id,model_version,created_utc FROM face_candidate_clusters");
        using var reader = command.ExecuteReader();
        var result = new List<GatewayFaceCandidateCluster>();
        while (reader.Read()) result.Add(new GatewayFaceCandidateCluster(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }

    public IReadOnlyList<GatewayFaceCandidateMember> GetAllMirroredFaceCandidateMembers()
    {
        using var command = Command("SELECT cluster_id,face_id,similarity FROM face_candidate_members");
        using var reader = command.ExecuteReader();
        var result = new List<GatewayFaceCandidateMember>();
        while (reader.Read()) result.Add(new GatewayFaceCandidateMember(reader.GetInt64(0), reader.GetInt64(1), reader.GetDouble(2)));
        return result;
    }

    /// <summary>Replaces the derived face review/candidate state in a mirror.
    /// These tables are a projection of the source model space and must not be
    /// left partially stale, otherwise a remote UI reports thousands of false
    /// pending faces after switching models.</summary>
    public void ReplaceMirroredFaceWorkflow(GatewayMetadata metadata, SqliteTransaction? externalTransaction = null)
    {
        using var ownedTransaction = externalTransaction is null ? BeginTransaction() : null;
        var transaction = externalTransaction ?? ownedTransaction!;
        var incomingMembers = metadata.FaceCandidateMembersOrEmpty.ToHashSet();
        var incomingClusters = metadata.FaceCandidateClustersOrEmpty.ToHashSet();
        var incomingReviews = metadata.FaceReviewStatesOrEmpty.ToHashSet();
        var oldMembers = GetAllMirroredFaceCandidateMembers().ToHashSet();
        var oldClusters = GetAllMirroredFaceCandidateClusters().ToHashSet();
        var oldReviews = GetAllMirroredFaceReviewStates().ToHashSet();
        foreach (var item in oldMembers.Except(incomingMembers))
        {
            using var delete = Command("DELETE FROM face_candidate_members WHERE cluster_id=$cluster AND face_id=$face");
            delete.Parameters.AddWithValue("$cluster", item.ClusterId); delete.Parameters.AddWithValue("$face", item.FaceId); delete.ExecuteNonQuery();
        }
        var clusterIds = incomingClusters.Select(item => item.Id).ToHashSet();
        foreach (var item in oldClusters.Where(item => !clusterIds.Contains(item.Id)))
        {
            using var delete = Command("DELETE FROM face_candidate_clusters WHERE id=$id");
            delete.Parameters.AddWithValue("$id", item.Id); delete.ExecuteNonQuery();
        }
        foreach (var item in oldReviews.Except(incomingReviews))
        {
            using var delete = Command("DELETE FROM face_review_states WHERE face_id=$id");
            delete.Parameters.AddWithValue("$id", item.FaceId); delete.ExecuteNonQuery();
        }
        using (var clusters = Command("INSERT INTO face_candidate_clusters(id,model_version,created_utc) VALUES($id,$model,$created) ON CONFLICT(id) DO UPDATE SET model_version=excluded.model_version,created_utc=excluded.created_utc"))
        {
            clusters.Transaction = transaction;
            foreach (var item in incomingClusters.Except(oldClusters))
            {
                clusters.Parameters.Clear(); clusters.Parameters.AddWithValue("$id", item.Id); clusters.Parameters.AddWithValue("$model", item.ModelVersion); clusters.Parameters.AddWithValue("$created", item.CreatedUtc); clusters.ExecuteNonQuery();
            }
        }
        using (var members = Command("INSERT INTO face_candidate_members(cluster_id,face_id,similarity) VALUES($cluster,$face,$similarity)"))
        {
            members.Transaction = transaction;
            foreach (var item in incomingMembers.Except(oldMembers))
            {
                members.Parameters.Clear(); members.Parameters.AddWithValue("$cluster", item.ClusterId); members.Parameters.AddWithValue("$face", item.FaceId); members.Parameters.AddWithValue("$similarity", item.Similarity); members.ExecuteNonQuery();
            }
        }
        using (var reviews = Command("INSERT INTO face_review_states(face_id,state,updated_utc) VALUES($face,$state,$updated)"))
        {
            reviews.Transaction = transaction;
            foreach (var item in incomingReviews.Except(oldReviews))
            {
                reviews.Parameters.Clear(); reviews.Parameters.AddWithValue("$face", item.FaceId); reviews.Parameters.AddWithValue("$state", item.State); reviews.Parameters.AddWithValue("$updated", item.UpdatedUtc); reviews.ExecuteNonQuery();
            }
        }
        MergeFaceReviewDecisions(metadata.FaceReviewDecisions ?? [], transaction);
        ApplyFaceReviewDecisions(GetFaceReviewDecisions(transaction), transaction);
        ownedTransaction?.Commit();
    }

    /// <summary>Mirrors the source index's face calibration state, including the
    /// selected artifact and model-specific prototypes. The mirror must use the
    /// same active artifact for recommendations as the indexing client.</summary>
    public void UpsertMirroredFaceTrainingMetadata(GatewayMetadata metadata)
    {
        using var transaction = BeginTransaction();
        PrepareTrainingMirrorStages();

        using (var artifacts = Command("""
            INSERT INTO stage_face_training_artifacts(artifact_id,dataset_id,endpoint,model_version,artifact_json,
                false_accept_rate,false_reject_rate,state,created_utc,applied_utc)
            VALUES($id,$dataset,$endpoint,$model,$json,$far,$frr,$state,$created,$applied)
            """))
        {
            artifacts.Transaction = transaction;
            foreach (var artifact in metadata.FaceTrainingArtifactsOrEmpty)
            {
                artifacts.Parameters.Clear();
                artifacts.Parameters.AddWithValue("$id", artifact.ArtifactId);
                artifacts.Parameters.AddWithValue("$dataset", artifact.DatasetId);
                artifacts.Parameters.AddWithValue("$endpoint", artifact.Endpoint);
                artifacts.Parameters.AddWithValue("$model", artifact.ModelVersion);
                artifacts.Parameters.AddWithValue("$json", artifact.ArtifactJson);
                artifacts.Parameters.AddWithValue("$far", artifact.FalseAcceptRate);
                artifacts.Parameters.AddWithValue("$frr", artifact.FalseRejectRate);
                artifacts.Parameters.AddWithValue("$state", artifact.State);
                artifacts.Parameters.AddWithValue("$created", artifact.CreatedUtc);
                artifacts.Parameters.AddWithValue("$applied", (object?)artifact.AppliedUtc ?? DBNull.Value);
                artifacts.ExecuteNonQuery();
            }
        }
        using (var prototypes = Command("""
            INSERT INTO stage_face_person_prototypes(person_id,centroid,threshold,sample_count,model_version,updated_utc)
            VALUES($person,$centroid,$threshold,$count,$model,$updated)
            """))
        {
            prototypes.Transaction = transaction;
            foreach (var prototype in metadata.FacePersonPrototypesOrEmpty)
            {
                prototypes.Parameters.Clear();
                prototypes.Parameters.AddWithValue("$person", prototype.PersonId);
                prototypes.Parameters.AddWithValue("$centroid", prototype.Centroid);
                prototypes.Parameters.AddWithValue("$threshold", prototype.Threshold);
                prototypes.Parameters.AddWithValue("$count", prototype.SampleCount);
                prototypes.Parameters.AddWithValue("$model", prototype.ModelVersion);
                prototypes.Parameters.AddWithValue("$updated", prototype.UpdatedUtc);
                prototypes.ExecuteNonQuery();
            }
        }
        using (var policies = Command("""
            INSERT INTO stage_face_person_policies(person_id,artifact_id,model_version,prototype,match_threshold,updated_utc)
            VALUES($person,$artifact,$model,$prototype,$threshold,$updated)
            """))
        {
            policies.Transaction = transaction;
            foreach (var policy in metadata.FacePersonPoliciesOrEmpty)
            {
                policies.Parameters.Clear();
                policies.Parameters.AddWithValue("$person", policy.PersonId);
                policies.Parameters.AddWithValue("$artifact", policy.ArtifactId);
                policies.Parameters.AddWithValue("$model", policy.ModelVersion);
                policies.Parameters.AddWithValue("$prototype", policy.Prototype);
                policies.Parameters.AddWithValue("$threshold", policy.MatchThreshold);
                policies.Parameters.AddWithValue("$updated", policy.UpdatedUtc);
                policies.ExecuteNonQuery();
            }
        }
        using (var settings = Command("""
            INSERT INTO stage_face_model_settings(model_version,match_threshold,calibrated_same_pairs,calibrated_different_pairs,updated_utc)
            VALUES($model,$threshold,$same,$different,$updated)
            """))
        {
            settings.Transaction = transaction;
            foreach (var setting in metadata.FaceModelSettingsOrEmpty)
            {
                settings.Parameters.Clear();
                settings.Parameters.AddWithValue("$model", setting.ModelVersion);
                settings.Parameters.AddWithValue("$threshold", setting.MatchThreshold);
                settings.Parameters.AddWithValue("$same", setting.CalibratedSamePairs);
                settings.Parameters.AddWithValue("$different", setting.CalibratedDifferentPairs);
                settings.Parameters.AddWithValue("$updated", setting.UpdatedUtc);
                settings.ExecuteNonQuery();
            }
        }
        PublishTrainingMirrorStages();
        transaction.Commit();
    }

    public IReadOnlyList<GatewayVideoKeyframe> GetAllMirroredVideoKeyframes()
    {
        using var command = Command("SELECT id,(SELECT MIN(id) FROM videos WHERE content_id=video_keyframes.video_id),timestamp_seconds,path,dhash FROM video_keyframes");
        using var reader = command.ExecuteReader(); var result = new List<GatewayVideoKeyframe>();
        while (reader.Read()) result.Add(new GatewayVideoKeyframe(reader.GetInt64(0), reader.GetInt64(1), reader.GetDouble(2), reader.GetString(3), reader.GetInt64(4)));
        return result;
    }

    public IReadOnlyList<GatewayVideoTranscript> GetAllMirroredVideoTranscripts()
    {
        using var command = Command("SELECT (SELECT MIN(id) FROM videos WHERE content_id=video_transcripts.video_id),model_version,transcript_json,created_utc FROM video_transcripts");
        using var reader = command.ExecuteReader(); var result = new List<GatewayVideoTranscript>();
        while (reader.Read()) result.Add(new GatewayVideoTranscript(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)) { UpdatedUtc = reader.GetString(3) });
        return result;
    }

    public IReadOnlyList<GatewayVideoSummary> GetAllMirroredVideoSummaries() => GetAllMirroredVideoSummaries(null);

    public IReadOnlyList<GatewayVideoSummary> GetAllMirroredVideoSummaries(long? contentId)
    {
        using var command = Command("SELECT (SELECT MIN(id) FROM videos WHERE content_id=video_summaries.video_id),provider,model_version,prompt_version,summary,result_json,source_file_size,source_modified_utc,created_utc FROM video_summaries" + (contentId is null ? "" : " WHERE video_id=$content"));
        if (contentId is not null) command.Parameters.AddWithValue("$content", contentId);
        using var reader = command.ExecuteReader(); var result = new List<GatewayVideoSummary>();
        while (reader.Read()) result.Add(new GatewayVideoSummary(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetString(7)) { UpdatedUtc = reader.GetString(8) });
        return result;
    }

    public IReadOnlyList<GatewayVideoFace> GetAllMirroredVideoFaces()
    {
        using var command = Command("SELECT id,(SELECT MIN(reference_id) FROM video_effective_faces WHERE id=video_detected_faces.id),keyframe_id,timestamp_seconds,ordinal,box_x,box_y,box_width,box_height,confidence,embedding,suggested_person_id,match_confidence,assigned_person_id,assignment_state,updated_utc,created_utc,model_version FROM video_detected_faces WHERE EXISTS(SELECT 1 FROM video_effective_faces owned WHERE owned.id=video_detected_faces.id)");
        using var reader = command.ExecuteReader(); var result = new List<GatewayVideoFace>();
        while (reader.Read()) result.Add(new GatewayVideoFace(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetDouble(3), reader.GetInt32(4), reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7), reader.GetDouble(8), reader.GetDouble(9), reader.IsDBNull(10) ? null : (byte[])reader[10], reader.IsDBNull(11) ? null : reader.GetInt64(11), reader.IsDBNull(12) ? null : reader.GetDouble(12), reader.IsDBNull(13) ? null : reader.GetInt64(13), reader.IsDBNull(14) ? null : reader.GetString(14), reader.IsDBNull(15) ? null : reader.GetString(15), reader.GetString(16)) { ModelVersion = reader.GetString(17) });
        return result;
    }

    public IReadOnlyList<GatewayCloudVisionAnalysis> GetAllMirroredCloudVisionAnalyses() => GetAllMirroredCloudVisionAnalyses(null, null);

    public IReadOnlyList<GatewayCloudVisionAnalysis> GetAllMirroredCloudVisionAnalyses(long? imageId, string? provider)
    {
        using var command = Command("SELECT image_id,provider,model_version,prompt_version,status,summary,result_json,updated_utc,source_file_size,source_modified_utc FROM cloud_vision_analyses WHERE status='completed'" +
            (imageId is null ? "" : " AND image_id=$image") + (provider is null ? "" : " AND provider=$provider"));
        if (imageId is not null) command.Parameters.AddWithValue("$image", imageId);
        if (provider is not null) command.Parameters.AddWithValue("$provider", provider);
        using var reader = command.ExecuteReader(); var result = new List<GatewayCloudVisionAnalysis>();
        while (reader.Read()) result.Add(new GatewayCloudVisionAnalysis(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7), reader.GetInt64(8), reader.GetString(9)));
        return result;
    }

    public IReadOnlyList<GatewaySceneGroupDescription> GetAllMirroredSceneGroupDescriptions(string? fingerprint=null)
    {
        using var command = Command("SELECT fingerprint,directory_path,start_utc,end_utc,image_ids_json,representative_image_ids_json,provider,model_version,prompt_version,scene_name,summary,search_terms_json,state,created_utc,reviewed_utc FROM scene_group_descriptions"+(fingerprint is null?"":" WHERE fingerprint=$key"));
        if(fingerprint is not null)command.Parameters.AddWithValue("$key",fingerprint);
        using var reader = command.ExecuteReader(); var result = new List<GatewaySceneGroupDescription>();
        while (reader.Read()) result.Add(new GatewaySceneGroupDescription(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetString(11), reader.GetString(12), reader.GetString(13), reader.GetString(14)));
        return result;
    }

    private void ReconcileVideoRows(string table, string key, IEnumerable<long> ids)
    {
        using var prepare = Command("CREATE TEMP TABLE IF NOT EXISTS mirror_video_keep(id INTEGER PRIMARY KEY); DELETE FROM mirror_video_keep;");
        prepare.ExecuteNonQuery();
        using var keep = Command("INSERT OR IGNORE INTO mirror_video_keep(id) VALUES($id)");
        foreach (var id in ids) { keep.Parameters.Clear(); keep.Parameters.AddWithValue("$id", id); keep.ExecuteNonQuery(); }
        using var remove = Command($"DELETE FROM {table} WHERE {key} NOT IN (SELECT id FROM mirror_video_keep)");
        remove.ExecuteNonQuery();
    }

    public void UpsertMirroredVideoMetadata(GatewayMetadata metadata, bool authoritative = false, SqliteTransaction? externalTransaction = null, bool descriptionOnly = false)
    {
        using var ownedTransaction = externalTransaction is null ? BeginTransaction() : null;
        var transaction = externalTransaction ?? ownedTransaction!;
        metadata = ProtectDescriptionSnapshot(metadata, descriptionOnly);
        if (authoritative)
        {
            ReconcileVideoRows("video_detected_faces", "id", metadata.VideoFacesOrEmpty.Select(face => face.Id));
            ReconcileVideoRows("video_keyframes", "id", metadata.VideoKeyframes.Select(frame => frame.Id));
            ReconcileVideoRows("video_transcripts", "video_id", metadata.VideoTranscripts.Select(item => new VideoContentRepository(this).GetContentId(item.VideoId)));
            ReconcileVideoRows("video_summaries", "video_id", metadata.VideoSummaries.Select(item => new VideoContentRepository(this).GetContentId(item.VideoId)));
        }

        foreach (var frame in metadata.VideoKeyframes)
        {
            using var command = Command("INSERT INTO video_keyframes(id,video_id,timestamp_seconds,path,dhash,created_utc) VALUES($id,$video,$time,$path,$hash,$now) ON CONFLICT(id) DO UPDATE SET video_id=excluded.video_id,timestamp_seconds=excluded.timestamp_seconds,path=CASE WHEN excluded.path='' THEN video_keyframes.path ELSE excluded.path END,dhash=excluded.dhash WHERE (video_keyframes.video_id IS NOT (excluded.video_id) OR video_keyframes.timestamp_seconds IS NOT (excluded.timestamp_seconds) OR video_keyframes.path IS NOT (CASE WHEN excluded.path='' THEN video_keyframes.path ELSE excluded.path END) OR video_keyframes.dhash IS NOT (excluded.dhash))");
            command.Transaction = transaction; command.Parameters.AddWithValue("$id", frame.Id); command.Parameters.AddWithValue("$video", new VideoContentRepository(this).GetContentId(frame.VideoId)); command.Parameters.AddWithValue("$time", frame.TimestampSeconds); command.Parameters.AddWithValue("$path", frame.Path); command.Parameters.AddWithValue("$hash", frame.DifferenceHash); command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o")); command.ExecuteNonQuery();
        }
        foreach (var face in metadata.VideoFacesOrEmpty)
        {
            RequireVideoFaceOwner(face.Id,GetVideoOwnerKey(face.VideoId,transaction),transaction);
            using var command = Command("INSERT INTO video_detected_faces(id,video_id,keyframe_id,timestamp_seconds,ordinal,owner_key,model_version,box_x,box_y,box_width,box_height,confidence,embedding,suggested_person_id,match_confidence,assigned_person_id,assignment_state,updated_utc,created_utc) VALUES($id,$video,$key,$time,$ordinal,$owner,COALESCE(NULLIF($model,''),'legacy-video'),$x,$y,$w,$h,$confidence,$embedding,$suggested,$match,$assigned,$state,$updated,$created) ON CONFLICT(id) DO UPDATE SET video_id=excluded.video_id,keyframe_id=excluded.keyframe_id,timestamp_seconds=excluded.timestamp_seconds,ordinal=excluded.ordinal,box_x=excluded.box_x,box_y=excluded.box_y,box_width=excluded.box_width,box_height=excluded.box_height,confidence=excluded.confidence,embedding=CASE WHEN ($model<>'' AND video_detected_faces.model_version<>excluded.model_version) OR video_detected_faces.video_id<>excluded.video_id OR video_detected_faces.keyframe_id<>excluded.keyframe_id THEN excluded.embedding ELSE COALESCE(excluded.embedding,video_detected_faces.embedding) END,model_version=CASE WHEN $model='' THEN video_detected_faces.model_version ELSE excluded.model_version END,assigned_person_id=CASE WHEN excluded.assignment_state IS NOT NULL AND excluded.updated_utc IS NOT NULL AND (video_detected_faces.updated_utc IS NULL OR excluded.updated_utc>=video_detected_faces.updated_utc) THEN excluded.assigned_person_id ELSE video_detected_faces.assigned_person_id END,assignment_state=CASE WHEN excluded.assignment_state IS NOT NULL AND excluded.updated_utc IS NOT NULL AND (video_detected_faces.updated_utc IS NULL OR excluded.updated_utc>=video_detected_faces.updated_utc) THEN excluded.assignment_state ELSE video_detected_faces.assignment_state END,updated_utc=CASE WHEN excluded.assignment_state IS NOT NULL AND excluded.updated_utc IS NOT NULL AND (video_detected_faces.updated_utc IS NULL OR excluded.updated_utc>=video_detected_faces.updated_utc) THEN excluded.updated_utc ELSE video_detected_faces.updated_utc END,suggested_person_id=excluded.suggested_person_id,match_confidence=excluded.match_confidence WHERE (video_detected_faces.video_id IS NOT (excluded.video_id) OR video_detected_faces.keyframe_id IS NOT (excluded.keyframe_id) OR video_detected_faces.timestamp_seconds IS NOT (excluded.timestamp_seconds) OR video_detected_faces.ordinal IS NOT (excluded.ordinal) OR video_detected_faces.box_x IS NOT (excluded.box_x) OR video_detected_faces.box_y IS NOT (excluded.box_y) OR video_detected_faces.box_width IS NOT (excluded.box_width) OR video_detected_faces.box_height IS NOT (excluded.box_height) OR video_detected_faces.confidence IS NOT (excluded.confidence) OR video_detected_faces.embedding IS NOT (CASE WHEN ($model<>'' AND video_detected_faces.model_version<>excluded.model_version) OR video_detected_faces.video_id<>excluded.video_id OR video_detected_faces.keyframe_id<>excluded.keyframe_id THEN excluded.embedding ELSE COALESCE(excluded.embedding,video_detected_faces.embedding) END) OR video_detected_faces.model_version IS NOT (CASE WHEN $model='' THEN video_detected_faces.model_version ELSE excluded.model_version END) OR video_detected_faces.assigned_person_id IS NOT (CASE WHEN excluded.assignment_state IS NOT NULL AND excluded.updated_utc IS NOT NULL AND (video_detected_faces.updated_utc IS NULL OR excluded.updated_utc>=video_detected_faces.updated_utc) THEN excluded.assigned_person_id ELSE video_detected_faces.assigned_person_id END) OR video_detected_faces.assignment_state IS NOT (CASE WHEN excluded.assignment_state IS NOT NULL AND excluded.updated_utc IS NOT NULL AND (video_detected_faces.updated_utc IS NULL OR excluded.updated_utc>=video_detected_faces.updated_utc) THEN excluded.assignment_state ELSE video_detected_faces.assignment_state END) OR video_detected_faces.updated_utc IS NOT (CASE WHEN excluded.assignment_state IS NOT NULL AND excluded.updated_utc IS NOT NULL AND (video_detected_faces.updated_utc IS NULL OR excluded.updated_utc>=video_detected_faces.updated_utc) THEN excluded.updated_utc ELSE video_detected_faces.updated_utc END) OR video_detected_faces.suggested_person_id IS NOT (excluded.suggested_person_id) OR video_detected_faces.match_confidence IS NOT (excluded.match_confidence))");
            command.Transaction = transaction; command.Parameters.AddWithValue("$id", face.Id); command.Parameters.AddWithValue("$owner", GetVideoOwnerKey(face.VideoId,transaction)); command.Parameters.AddWithValue("$video", new VideoContentRepository(this).GetContentId(face.VideoId)); command.Parameters.AddWithValue("$key", face.KeyframeId); command.Parameters.AddWithValue("$time", face.TimestampSeconds); command.Parameters.AddWithValue("$ordinal", face.Ordinal); command.Parameters.AddWithValue("$model", face.ModelVersion ?? ""); command.Parameters.AddWithValue("$x", face.BoxX); command.Parameters.AddWithValue("$y", face.BoxY); command.Parameters.AddWithValue("$w", face.BoxWidth); command.Parameters.AddWithValue("$h", face.BoxHeight); command.Parameters.AddWithValue("$confidence", face.Confidence); command.Parameters.AddWithValue("$embedding", (object?)face.Embedding ?? DBNull.Value); command.Parameters.AddWithValue("$suggested", (object?)face.SuggestedPersonId ?? DBNull.Value); command.Parameters.AddWithValue("$match", (object?)face.MatchConfidence ?? DBNull.Value); command.Parameters.AddWithValue("$assigned", (object?)face.AssignedPersonId ?? DBNull.Value); command.Parameters.AddWithValue("$state", (object?)face.AssignmentState ?? DBNull.Value); command.Parameters.AddWithValue("$updated", (object?)face.UpdatedUtc ?? DBNull.Value); command.Parameters.AddWithValue("$created", face.CreatedUtc); command.ExecuteNonQuery();
        }
        foreach(var face in metadata.VideoFacesOrEmpty) ReplayVideoFaceManualFields(face.Id,transaction);
        foreach (var analysis in metadata.CloudVisionAnalysesOrEmpty)
        {
            using var command = Command("INSERT INTO cloud_vision_analyses(image_id,provider,model_version,prompt_version,source_file_size,source_modified_utc,location_fingerprint,status,summary,result_json,updated_utc) VALUES($image,$provider,$model,$prompt,COALESCE($size,0),COALESCE($modified,''),'remote','completed',$summary,$json,$updated) ON CONFLICT(image_id,provider) DO UPDATE SET model_version=excluded.model_version,prompt_version=excluded.prompt_version,status=excluded.status,summary=excluded.summary,result_json=excluded.result_json,updated_utc=excluded.updated_utc,source_file_size=COALESCE($size,cloud_vision_analyses.source_file_size),source_modified_utc=COALESCE($modified,cloud_vision_analyses.source_modified_utc) WHERE (excluded.updated_utc>=cloud_vision_analyses.updated_utc) AND (cloud_vision_analyses.model_version IS NOT (excluded.model_version) OR cloud_vision_analyses.prompt_version IS NOT (excluded.prompt_version) OR cloud_vision_analyses.status IS NOT (excluded.status) OR cloud_vision_analyses.summary IS NOT (excluded.summary) OR cloud_vision_analyses.result_json IS NOT (excluded.result_json) OR cloud_vision_analyses.updated_utc IS NOT (excluded.updated_utc) OR cloud_vision_analyses.source_file_size IS NOT (COALESCE($size,cloud_vision_analyses.source_file_size)) OR cloud_vision_analyses.source_modified_utc IS NOT (COALESCE($modified,cloud_vision_analyses.source_modified_utc)))");
            command.Transaction = transaction; command.Parameters.AddWithValue("$image", analysis.ImageId); command.Parameters.AddWithValue("$provider", analysis.Provider); command.Parameters.AddWithValue("$model", analysis.ModelVersion); command.Parameters.AddWithValue("$prompt", analysis.PromptVersion); command.Parameters.AddWithValue("$summary", (object?)analysis.Summary ?? DBNull.Value); command.Parameters.AddWithValue("$json", (object?)analysis.ResultJson ?? DBNull.Value); command.Parameters.AddWithValue("$updated", analysis.UpdatedUtc); command.Parameters.AddWithValue("$size", (object?)analysis.SourceFileSize ?? DBNull.Value); command.Parameters.AddWithValue("$modified", (object?)analysis.SourceModifiedUtc ?? DBNull.Value); command.ExecuteNonQuery();
        }
        foreach (var scene in metadata.SceneGroupDescriptionsOrEmpty)
        {
            using var command = Command("INSERT INTO scene_group_descriptions(fingerprint,directory_path,start_utc,end_utc,image_ids_json,representative_image_ids_json,provider,model_version,prompt_version,scene_name,summary,search_terms_json,state,created_utc,reviewed_utc) VALUES($fingerprint,$directory,$start,$end,$images,$representatives,$provider,$model,$prompt,$scene,$summary,$terms,$state,$created,$reviewed) ON CONFLICT(fingerprint) DO UPDATE SET scene_name=excluded.scene_name,summary=excluded.summary,search_terms_json=excluded.search_terms_json,state=excluded.state,reviewed_utc=excluded.reviewed_utc WHERE (scene_group_descriptions.scene_name IS NOT (excluded.scene_name) OR scene_group_descriptions.summary IS NOT (excluded.summary) OR scene_group_descriptions.search_terms_json IS NOT (excluded.search_terms_json) OR scene_group_descriptions.state IS NOT (excluded.state) OR scene_group_descriptions.reviewed_utc IS NOT (excluded.reviewed_utc))");
            command.Transaction = transaction; command.Parameters.AddWithValue("$fingerprint", scene.Fingerprint); command.Parameters.AddWithValue("$directory", scene.DirectoryPath); command.Parameters.AddWithValue("$start", scene.StartUtc); command.Parameters.AddWithValue("$end", scene.EndUtc); command.Parameters.AddWithValue("$images", scene.ImageIdsJson); command.Parameters.AddWithValue("$representatives", scene.RepresentativeImageIdsJson); command.Parameters.AddWithValue("$provider", scene.Provider); command.Parameters.AddWithValue("$model", scene.ModelVersion); command.Parameters.AddWithValue("$prompt", scene.PromptVersion); command.Parameters.AddWithValue("$scene", scene.SceneName); command.Parameters.AddWithValue("$summary", scene.Summary); command.Parameters.AddWithValue("$terms", scene.SearchTermsJson); command.Parameters.AddWithValue("$state", scene.State); command.Parameters.AddWithValue("$created", scene.CreatedUtc); command.Parameters.AddWithValue("$reviewed", scene.ReviewedUtc); command.ExecuteNonQuery();
        }
        foreach (var transcript in metadata.VideoTranscripts)
        {
            using var command = Command("INSERT INTO video_transcripts(video_id,model_version,transcript_json,created_utc) VALUES($video,$model,$json,$now) ON CONFLICT(video_id) DO UPDATE SET model_version=excluded.model_version,transcript_json=excluded.transcript_json,created_utc=excluded.created_utc WHERE (excluded.created_utc>=video_transcripts.created_utc) AND (video_transcripts.model_version IS NOT (excluded.model_version) OR video_transcripts.transcript_json IS NOT (excluded.transcript_json) OR video_transcripts.created_utc IS NOT (excluded.created_utc))");
            command.Transaction = transaction; command.Parameters.AddWithValue("$video", new VideoContentRepository(this).GetContentId(transcript.VideoId)); command.Parameters.AddWithValue("$model", transcript.ModelVersion); command.Parameters.AddWithValue("$json", transcript.TranscriptJson); command.Parameters.AddWithValue("$now", transcript.UpdatedUtc ?? DateTime.UtcNow.ToString("o")); command.ExecuteNonQuery();
        }
        foreach (var summary in metadata.VideoSummaries)
        {
            using var command = Command("INSERT INTO video_summaries(video_id,provider,model_version,prompt_version,source_file_size,source_modified_utc,summary,result_json,input_tokens,output_tokens,estimated_cost_yuan,created_utc) SELECT $video,$provider,$model,$prompt,COALESCE($size,0),COALESCE($modified,''),$summary,$json,0,0,0,$now ON CONFLICT(video_id) DO UPDATE SET provider=excluded.provider,model_version=excluded.model_version,prompt_version=excluded.prompt_version,summary=excluded.summary,result_json=excluded.result_json,created_utc=excluded.created_utc,source_file_size=COALESCE($size,video_summaries.source_file_size),source_modified_utc=COALESCE($modified,video_summaries.source_modified_utc) WHERE (excluded.created_utc>=video_summaries.created_utc) AND (video_summaries.provider IS NOT (excluded.provider) OR video_summaries.model_version IS NOT (excluded.model_version) OR video_summaries.prompt_version IS NOT (excluded.prompt_version) OR video_summaries.summary IS NOT (excluded.summary) OR video_summaries.result_json IS NOT (excluded.result_json) OR video_summaries.created_utc IS NOT (excluded.created_utc) OR video_summaries.source_file_size IS NOT (COALESCE($size,video_summaries.source_file_size)) OR video_summaries.source_modified_utc IS NOT (COALESCE($modified,video_summaries.source_modified_utc)))");
            command.Parameters.AddWithValue("$size", (object?)summary.SourceFileSize ?? DBNull.Value);
            command.Parameters.AddWithValue("$modified", (object?)summary.SourceModifiedUtc ?? DBNull.Value);
            command.Transaction = transaction; command.Parameters.AddWithValue("$video", new VideoContentRepository(this).GetContentId(summary.VideoId)); command.Parameters.AddWithValue("$provider", summary.Provider); command.Parameters.AddWithValue("$model", summary.ModelVersion); command.Parameters.AddWithValue("$prompt", summary.PromptVersion); command.Parameters.AddWithValue("$summary", summary.Summary); command.Parameters.AddWithValue("$json", summary.ResultJson); command.Parameters.AddWithValue("$now", summary.UpdatedUtc ?? DateTime.UtcNow.ToString("o")); command.ExecuteNonQuery();
        }
        foreach (var imageId in metadata.CloudVisionAnalysesOrEmpty.Select(x => x.ImageId).Distinct())
            RefreshDescriptionSearchText(imageId, transaction);
        ownedTransaction?.Commit();
    }

    public void UpsertMirroredImageTag(long imageId, long tagId)
    {
        using var cmd = Command("INSERT OR IGNORE INTO image_tags(image_id,tag_id) VALUES($image,$tag)");
        cmd.Parameters.AddWithValue("$image", imageId);
        cmd.Parameters.AddWithValue("$tag", tagId);
        cmd.ExecuteNonQuery();
    }

    public void UpsertMirroredLocation(ImageLocationHierarchyRow row, SqliteTransaction? externalTransaction = null)
    {
        using var gpsCommand = Command("SELECT COALESCE(gps,'') FROM images WHERE id=$image");
        if (externalTransaction is not null) gpsCommand.Transaction = externalTransaction;
        gpsCommand.Parameters.AddWithValue("$image", row.ImageId);
        var gps = gpsCommand.ExecuteScalar()?.ToString() ?? string.Empty;
        GeoPlaceResolver.TryParseCoordinates(gps, out var latitude, out var longitude);
        var display = string.Join(" / ", new[] { row.Village, row.Town, row.District, row.County,
            row.City, row.Province, row.Country }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrWhiteSpace(display)) display = row.HasGps ? "待解析位置" : "未知位置";
        using var cmd = Command("""
            INSERT INTO image_locations(image_id,latitude,longitude,country,province,city,county,district,town,village,display_name,search_text,resolved_utc)
            VALUES($image,$latitude,$longitude,$country,$province,$city,$county,$district,$town,$village,$display,$display,$now)
            ON CONFLICT(image_id) DO UPDATE SET latitude=excluded.latitude,longitude=excluded.longitude,
              country=excluded.country,province=excluded.province,city=excluded.city,county=excluded.county,
              district=excluded.district,town=excluded.town,village=excluded.village,display_name=excluded.display_name,
              search_text=excluded.search_text,resolved_utc=excluded.resolved_utc
            """);
        if (externalTransaction is not null) cmd.Transaction = externalTransaction;
        cmd.Parameters.AddWithValue("$image", row.ImageId);
        cmd.Parameters.AddWithValue("$latitude", latitude);
        cmd.Parameters.AddWithValue("$longitude", longitude);
        cmd.Parameters.AddWithValue("$country", (object?)row.Country ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$province", (object?)row.Province ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$city", (object?)row.City ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$county", (object?)row.County ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$district", (object?)row.District ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$town", (object?)row.Town ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$village", (object?)row.Village ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$display", display);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public void UpsertMirroredLocations(IEnumerable<ImageLocationHierarchyRow> rows)
    {
        var materialized = rows.ToArray();
        if (materialized.Length == 0) return;
        using var transaction = BeginTransaction();
        using var gpsCommand = Command("SELECT COALESCE(gps,'') FROM images WHERE id=$image");
        using var command = Command("""
            INSERT INTO image_locations(image_id,latitude,longitude,country,province,city,county,district,town,village,display_name,search_text,resolved_utc)
            VALUES($image,$latitude,$longitude,$country,$province,$city,$county,$district,$town,$village,$display,$display,$now)
            ON CONFLICT(image_id) DO UPDATE SET latitude=excluded.latitude,longitude=excluded.longitude,
              country=excluded.country,province=excluded.province,city=excluded.city,county=excluded.county,
              district=excluded.district,town=excluded.town,village=excluded.village,display_name=excluded.display_name,
              search_text=excluded.search_text,resolved_utc=excluded.resolved_utc
              WHERE image_locations.latitude IS NOT excluded.latitude OR image_locations.longitude IS NOT excluded.longitude OR image_locations.country IS NOT excluded.country OR image_locations.province IS NOT excluded.province OR image_locations.city IS NOT excluded.city OR image_locations.county IS NOT excluded.county OR image_locations.district IS NOT excluded.district OR image_locations.town IS NOT excluded.town OR image_locations.village IS NOT excluded.village OR image_locations.display_name IS NOT excluded.display_name OR image_locations.search_text IS NOT excluded.search_text
            """);
        gpsCommand.Transaction = transaction;
        command.Transaction = transaction;
        foreach (var row in materialized)
        {
            gpsCommand.Parameters.Clear();
            gpsCommand.Parameters.AddWithValue("$image", row.ImageId);
            var gps = gpsCommand.ExecuteScalar()?.ToString() ?? string.Empty;
            GeoPlaceResolver.TryParseCoordinates(gps, out var latitude, out var longitude);
            var display = string.Join(" / ", new[] { row.Village, row.Town, row.District, row.County,
                row.City, row.Province, row.Country }.Where(value => !string.IsNullOrWhiteSpace(value)));
            if (string.IsNullOrWhiteSpace(display)) display = row.HasGps ? "待解析位置" : "未知位置";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$image", row.ImageId);
            command.Parameters.AddWithValue("$latitude", (object?)latitude ?? DBNull.Value);
            command.Parameters.AddWithValue("$longitude", (object?)longitude ?? DBNull.Value);
            command.Parameters.AddWithValue("$country", (object?)row.Country ?? DBNull.Value);
            command.Parameters.AddWithValue("$province", (object?)row.Province ?? DBNull.Value);
            command.Parameters.AddWithValue("$city", (object?)row.City ?? DBNull.Value);
            command.Parameters.AddWithValue("$county", (object?)row.County ?? DBNull.Value);
            command.Parameters.AddWithValue("$district", (object?)row.District ?? DBNull.Value);
            command.Parameters.AddWithValue("$town", (object?)row.Town ?? DBNull.Value);
            command.Parameters.AddWithValue("$village", (object?)row.Village ?? DBNull.Value);
            command.Parameters.AddWithValue("$display", display);
            command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void UpdateImage(ImageRecord rec)
    {
        using var cmd = Command("""
            UPDATE images SET source_id = $sid, path = $p, file_size = $fs, modified_utc = $m,
                sha256 = $sha, width = $w, height = $h, taken_utc = $t, camera = $cam,
                gps = $gps, thumb_path = $th, status = $st, indexed_utc = $ix,
                ahash = $ah, dhash = $dh, file_created_utc = $created, content_sha256 = $csha
            WHERE id = $id
            """);
        BindRecord(cmd, rec);
        cmd.Parameters.AddWithValue("$id", rec.Id);
        cmd.ExecuteNonQuery();
    }

    public void DeleteImage(long id)
    {
        using var cmd = Command("DELETE FROM images WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void MarkMissing(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
            return;
        using var tx = _conn.BeginTransaction();
        foreach (var id in ids)
        {
            using var cmd = Command("UPDATE images SET status = 'missing' WHERE id = $id");
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void BindRecord(SqliteCommand cmd, ImageRecord rec)
    {
        cmd.Parameters.AddWithValue("$sid", rec.SourceId);
        cmd.Parameters.AddWithValue("$p", rec.Path);
        cmd.Parameters.AddWithValue("$fs", rec.FileSize);
        cmd.Parameters.AddWithValue("$m", Fmt(rec.ModifiedUtc));
        cmd.Parameters.AddWithValue("$created", rec.CreatedUtc is null ? DBNull.Value : Fmt(rec.CreatedUtc.Value));
        cmd.Parameters.AddWithValue("$sha", (object?)rec.Sha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$w", rec.Width);
        cmd.Parameters.AddWithValue("$h", rec.Height);
        cmd.Parameters.AddWithValue("$t", rec.TakenUtc is null ? DBNull.Value : Fmt(rec.TakenUtc.Value));
        cmd.Parameters.AddWithValue("$cam", (object?)rec.Camera ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$gps", (object?)rec.Gps ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$th", (object?)rec.ThumbPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$st", rec.Status == ImageStatus.Active ? "active" : "missing");
        cmd.Parameters.AddWithValue("$ix", Fmt(rec.IndexedUtc));
        cmd.Parameters.AddWithValue("$ah", rec.AverageHash);
        cmd.Parameters.AddWithValue("$dh", rec.DifferenceHash);
        cmd.Parameters.AddWithValue("$csha", (object?)rec.Sha256 ?? DBNull.Value);
    }

    private static ImageRecord ReadRecord(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        SourceId = r.GetInt64(r.GetOrdinal("source_id")),
        Path = r.GetString(r.GetOrdinal("path")),
        FileSize = r.GetInt64(r.GetOrdinal("file_size")),
        ModifiedUtc = Parse(r.GetString(r.GetOrdinal("modified_utc"))),
        CreatedUtc = r.IsDBNull(r.GetOrdinal("file_created_utc")) ? null : Parse(r.GetString(r.GetOrdinal("file_created_utc"))),
        Sha256 = r.IsDBNull(r.GetOrdinal("sha256")) ? null : r.GetString(r.GetOrdinal("sha256")),
        Width = r.GetInt32(r.GetOrdinal("width")),
        Height = r.GetInt32(r.GetOrdinal("height")),
        TakenUtc = r.IsDBNull(r.GetOrdinal("taken_utc")) ? null : Parse(r.GetString(r.GetOrdinal("taken_utc"))),
        Camera = r.IsDBNull(r.GetOrdinal("camera")) ? null : r.GetString(r.GetOrdinal("camera")),
        Gps = r.IsDBNull(r.GetOrdinal("gps")) ? null : r.GetString(r.GetOrdinal("gps")),
        ThumbPath = r.IsDBNull(r.GetOrdinal("thumb_path")) ? null : r.GetString(r.GetOrdinal("thumb_path")),
        Status = r.GetString(r.GetOrdinal("status")) == "active" ? ImageStatus.Active : ImageStatus.Missing,
        IndexedUtc = Parse(r.GetString(r.GetOrdinal("indexed_utc"))),
        AverageHash = r.GetInt64(r.GetOrdinal("ahash")),
        DifferenceHash = r.GetInt64(r.GetOrdinal("dhash")),
        ContentSha256 = r.IsDBNull(r.GetOrdinal("content_sha256")) ? null : r.GetString(r.GetOrdinal("content_sha256"))
    };

    public SqliteTransaction BeginTransaction() => _conn.BeginTransaction();
    public SqliteTransaction BeginReadTransaction() => _conn.BeginTransaction(deferred: true);

    /// <summary>Creates an independent connection for cancellable background reads.</summary>
    public SqliteConnection OpenReadConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        RegisterFunctions(connection);
        return connection;
    }

    private static void RegisterFunctions(SqliteConnection connection)
    {
        connection.CreateFunction<string?, string?, bool>("picer_same_instant", SourceTimestamp.SameInstant, isDeterministic: true);
        connection.CreateFunction<string?, string>("search_tokens", value => ChineseSearchTokens.Encode(value ?? ""), isDeterministic: true);
        connection.CreateFunction<string?, byte[]?>("unhex_blob", value => value is null ? null : Convert.FromHexString(value), isDeterministic: true);
        connection.CreateFunction<string?, double, double, double, double, int>(
            "gps_in_bounds",
            (gps, minLat, maxLat, minLon, maxLon) => GeoPlaceResolver.IsWithin(gps, minLat, maxLat, minLon, maxLon) ? 1 : 0);
        connection.CreateFunction<string?, string, int>("gps_in_area",
            (gps, areaKey) => GeoPlaceResolver.IsWithinArea(gps, areaKey) ? 1 : 0);
    }

    public void UpsertImageInTransaction(ImageRecord rec, SqliteTransaction tx)
    {
        var existing = GetImageByPathInTransaction(rec.Path, anyStatus: true, tx);
        if (existing is null)
        {
            // Reuse SQLite's compiled statement (including its trigger programs).
            // Recompiling it for every row dominates large imports and repairs.
            var cmd = _imageInsertCommand ??= Command("""
                INSERT INTO images (source_id, path, file_size, modified_utc, sha256, width, height,
                                    taken_utc, camera, gps, thumb_path, status, indexed_utc, ahash, dhash, file_created_utc, content_sha256)
                VALUES ($sid, $p, $fs, $m, $sha, $w, $h, $t, $cam, $gps, $th, $st, $ix, $ah, $dh, $created, $csha);
                SELECT last_insert_rowid();
                """);
            cmd.Transaction = tx;
            cmd.Parameters.Clear();
            BindRecord(cmd, rec);
            try
            {
                rec.Id = (long)cmd.ExecuteScalar()!;
            }
            catch (SqliteException) when (rec.SourceId > 0)
            {
                rec.SourceId = AddSource(Path.GetDirectoryName(rec.Path)!).Id;
                cmd.Parameters["$sid"].Value = rec.SourceId;
                rec.Id = (long)cmd.ExecuteScalar()!;
            }
            return;
        }

        rec.Id = existing.Id;
        UpdateImageInTransaction(rec, tx);
    }

    /// <summary>Upserts a set of image records in one SQLite transaction.</summary>
    /// <remarks>This is used by bulk imports and keeps large maintenance/test
    /// batches from paying a journal fsync for every individual image.</remarks>
    public void UpsertImagesBatch(IEnumerable<ImageRecord> records)
    {
        var batch = records.ToArray();
        if (batch.Length == 0) return;
        using var transaction = _conn.BeginTransaction();
        foreach (var record in batch)
            UpsertImageInTransaction(record, transaction);
        transaction.Commit();
    }

    public void UpdateImageInTransaction(ImageRecord rec, SqliteTransaction tx)
    {
        var cmd = _imageUpdateCommand ??= Command("""
            UPDATE images SET source_id = $sid, path = $p, file_size = $fs, modified_utc = $m,
                sha256 = $sha, width = $w, height = $h, taken_utc = $t, camera = $cam,
                gps = $gps, thumb_path = $th, status = $st, indexed_utc = $ix,
                ahash = $ah, dhash = $dh, file_created_utc = $created, content_sha256 = $csha
            WHERE id = $id
            """);
        cmd.Transaction = tx;
        cmd.Parameters.Clear();
        BindRecord(cmd, rec);
        cmd.Parameters.AddWithValue("$id", rec.Id);
        cmd.ExecuteNonQuery();
    }

    public void UpsertContentInTransaction(string sha256, long fileSize, long ahash, long dhash, SqliteTransaction tx)
    {
        using var cmd = Command("""
            INSERT OR IGNORE INTO image_contents (sha256, file_size, ahash, dhash, content_hash_state, derivative_version)
            VALUES ($sha, $fs, $ah, $dh, 'complete', 1)
            """);
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$sha", sha256);
        cmd.Parameters.AddWithValue("$fs", fileSize);
        cmd.Parameters.AddWithValue("$ah", ahash);
        cmd.Parameters.AddWithValue("$dh", dhash);
        cmd.ExecuteNonQuery();
    }

    public void UpsertContent(string sha256, long fileSize, long ahash, long dhash)
    {
        using var transaction = _conn.BeginTransaction();
        UpsertContentInTransaction(sha256, fileSize, ahash, dhash, transaction);
        transaction.Commit();
    }

    public ImageRecord? FindRelocatableMissingRecordInTransaction(string sha256, string excludePath, long preferSourceId, SqliteTransaction tx)
    {
        using var cmd = Command("""
            SELECT * FROM images
            WHERE content_sha256 = $sha AND status = 'missing' AND path <> $exclude
            ORDER BY (source_id = $prefer) DESC, id ASC
            """);
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$sha", sha256);
        cmd.Parameters.AddWithValue("$exclude", excludePath);
        cmd.Parameters.AddWithValue("$prefer", preferSourceId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRecord(reader) : null;
    }

    public long CountContentRows() =>
        Convert.ToInt64(Command("SELECT COUNT(*) FROM image_contents").ExecuteScalar());

    public string? GetContentHashState(string sha256)
    {
        using var cmd = Command("SELECT content_hash_state FROM image_contents WHERE sha256 = $sha");
        cmd.Parameters.AddWithValue("$sha", sha256);
        return Convert.ToString(cmd.ExecuteScalar());
    }

    public void BackupTo(string destinationPath)
    {
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString());
        destination.Open();
        _conn.BackupDatabase(destination);
    }

    public void Dispose()
    {
        _imageInsertCommand?.Dispose();
        _mirroredImageCommand?.Dispose();
        _mirroredFaceCommand?.Dispose();
        _mirroredFaceAssignmentCommand?.Dispose();
        _imageUpdateCommand?.Dispose();
        _conn.Dispose();
        _lifetimeLease?.Dispose();
    }
}
