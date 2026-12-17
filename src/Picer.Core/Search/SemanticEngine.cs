using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Picer.Core.Data;
using Picer.Core.Models;

namespace Picer.Core.Search;

/// <summary>
/// Semantic classification engine: tags, albums, auto-rules, and AI suggestions.
/// Purely logical — does not move files on disk.
/// </summary>
public static class SemanticEngine
{
    #region Tags

    public static List<Tag> GetTags(PicerDatabase db)
        => GetTags(db, null);

    private static List<Tag> GetTags(PicerDatabase db, SqliteTransaction? transaction)
    {
        using var cmd = db.Command("SELECT * FROM tags ORDER BY name");
        if (transaction is not null) cmd.Transaction = transaction;
        var tags = new List<Tag>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            tags.Add(new Tag { Id = r.GetInt64(0), Name = r.GetString(1), CreatedUtc = Parse(r.GetString(2)) });
        return tags;
    }

    public static Tag AddTag(PicerDatabase db, string name, SqliteTransaction? transaction = null)
    {
        using var cmd = db.Command("INSERT INTO tags (name, created_utc) VALUES ($n, $c); SELECT last_insert_rowid();");
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$c", Fmt(DateTime.UtcNow));
        var id = (long)cmd.ExecuteScalar()!;
        return new Tag { Id = id, Name = name.Trim(), CreatedUtc = DateTime.UtcNow };
    }

    public static void DeleteTag(PicerDatabase db, long tagId)
    {
        using var transaction=db.BeginTransaction();
        var retirements=db.RecordCatalogRetirement("tag",tagId,transaction);
        using (var tx = db.Command("DELETE FROM image_tags WHERE tag_id = $id"))
        {
            tx.Transaction=transaction;
            tx.Parameters.AddWithValue("$id", tagId);
            tx.ExecuteNonQuery();
        }
        using (var cmd = db.Command("DELETE FROM tags WHERE id = $id"))
        {
            cmd.Transaction=transaction;
            cmd.Parameters.AddWithValue("$id", tagId);
            cmd.ExecuteNonQuery();
        }
        db.SealCatalogRetirements(retirements,transaction);
        transaction.Commit();
    }

    public static void AssignTag(PicerDatabase db, long imageId, long tagId)
    {
        using var transaction = db.BeginTransaction();
        AssignTag(db, imageId, tagId, transaction);
        transaction.Commit();
    }

    private static void AssignTag(PicerDatabase db, long imageId, long tagId, SqliteTransaction transaction)
    {
        using var cmd = db.Command("INSERT OR IGNORE INTO image_tags (image_id, tag_id) VALUES ($img, $tag)");
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$img", imageId);
        cmd.Parameters.AddWithValue("$tag", tagId);
        cmd.ExecuteNonQuery();
        db.RecordMetadataEdit("tag-link", imageId, tagId.ToString(System.Globalization.CultureInfo.InvariantCulture), "1", transaction);
    }

    public static void RemoveTag(PicerDatabase db, long imageId, long tagId)
    {
        using var transaction = db.BeginTransaction();
        RemoveTag(db, imageId, tagId, transaction);
        transaction.Commit();
    }

    private static void RemoveTag(PicerDatabase db, long imageId, long tagId, SqliteTransaction transaction)
    {
        using var cmd = db.Command("DELETE FROM image_tags WHERE image_id = $img AND tag_id = $tag");
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$img", imageId);
        cmd.Parameters.AddWithValue("$tag", tagId);
        cmd.ExecuteNonQuery();
        db.RecordMetadataEdit("tag-link", imageId, tagId.ToString(System.Globalization.CultureInfo.InvariantCulture), "0", transaction);
    }

    public static void ApplyPhotoTagChanges(PicerDatabase db, IReadOnlyCollection<long> imageIds,
        IReadOnlyCollection<(string Name, bool Assigned)> changes)
    {
        using var transaction = db.BeginTransaction();
        ApplyPhotoTagChanges(db, imageIds, changes, transaction);
        transaction.Commit();
    }

    public static IReadOnlyList<Tag> ApplyPhotoTagChanges(PicerDatabase db, IReadOnlyCollection<long> imageIds,
        IReadOnlyCollection<(string Name, bool Assigned)> changes, SqliteTransaction transaction,
        bool ensureTagAlbums = false)
    {
        var tags = GetTags(db, transaction);
        var affected = new List<Tag>();
        foreach (var change in changes)
        {
            var tag = tags.FirstOrDefault(existing => string.Equals(existing.Name, change.Name, StringComparison.Ordinal));
            if (tag is null)
            {
                var matches = tags.Where(existing => string.Equals(existing.Name, change.Name, StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
                if (matches.Length > 1) throw new InvalidOperationException("catalog_tag_name_ambiguous");
                tag = matches.FirstOrDefault();
            }
            if (tag is null && change.Assigned)
            {
                tag = AddTag(db, change.Name, transaction);
                tags.Add(tag);
            }
            if (tag is null) continue;
            affected.Add(tag);
            var linkedAlbum = FindAlbumByName(db, tag.Name, transaction);
            if (linkedAlbum is null && change.Assigned && ensureTagAlbums)
            {
                linkedAlbum = AddAlbum(db, tag.Name, TagAlbumDescription, transaction: transaction);
                using var seed = db.Command("""
                    INSERT INTO album_images(album_id,image_id,added_utc)
                    SELECT $album,image_id,$utc FROM image_tags WHERE tag_id=$tag
                    """);
                seed.Transaction = transaction;
                seed.Parameters.AddWithValue("$album", linkedAlbum.Id);
                seed.Parameters.AddWithValue("$tag", tag.Id);
                seed.Parameters.AddWithValue("$utc", Fmt(DateTime.UtcNow));
                seed.ExecuteNonQuery();
            }
            if (linkedAlbum?.Description != TagAlbumDescription) linkedAlbum = null;
            foreach (var id in imageIds)
            {
                if (change.Assigned)
                {
                    AssignTag(db, id, tag.Id, transaction);
                    if (linkedAlbum is not null) AddToAlbum(db, linkedAlbum.Id, id, true, transaction);
                }
                else
                {
                    RemoveTag(db, id, tag.Id, transaction);
                    if (linkedAlbum is not null) RemoveFromAlbum(db, linkedAlbum.Id, id, transaction);
                }
            }
        }
        return affected;
    }

    public static List<Tag> GetImageTags(PicerDatabase db, long imageId)
    {
        using var cmd = db.Command("SELECT t.* FROM tags t INNER JOIN image_tags it ON it.tag_id = t.id WHERE it.image_id = $img ORDER BY t.name");
        cmd.Parameters.AddWithValue("$img", imageId);
        var tags = new List<Tag>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            tags.Add(new Tag { Id = r.GetInt64(0), Name = r.GetString(1), CreatedUtc = Parse(r.GetString(2)) });
        return tags;
    }

    #endregion

    #region Albums

    public static List<Album> GetAlbums(PicerDatabase db)
    {
        using var cmd = db.Command("SELECT * FROM albums ORDER BY created_utc DESC");
        var albums = new List<Album>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            albums.Add(new Album
            {
                Id = r.GetInt64(0),
                Name = r.GetString(1),
                CreatorId = r.IsDBNull(2) ? (long?)null : r.GetInt64(2),
                CreatedUtc = Parse(r.GetString(3)),
                Description = r.IsDBNull(4) ? null : r.GetString(4)
            });
        return albums;
    }

    public static Album AddAlbum(PicerDatabase db, string name, string? description = null, long? creatorId = null,
        SqliteTransaction? transaction = null)
    {
        using var cmd = db.Command("INSERT INTO albums (name, creator_id, created_utc, description) VALUES ($n, $cid, $c, $d); SELECT last_insert_rowid();");
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$cid", (object?)creatorId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$c", Fmt(DateTime.UtcNow));
        cmd.Parameters.AddWithValue("$d", (object?)description ?? DBNull.Value);
        var id = (long)cmd.ExecuteScalar()!;
        return new Album { Id = id, Name = name.Trim(), CreatedUtc = DateTime.UtcNow, Description = description };
    }

    public static void DeleteAlbum(PicerDatabase db, long albumId)
    {
        using var transaction=db.BeginTransaction();
        var retirements=db.RecordCatalogRetirement("album",albumId,transaction);
        using (var cmd = db.Command("DELETE FROM album_images WHERE album_id = $id"))
        {
            cmd.Transaction=transaction;
            cmd.Parameters.AddWithValue("$id", albumId);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = db.Command("DELETE FROM albums WHERE id = $id"))
        {
            cmd.Transaction=transaction;
            cmd.Parameters.AddWithValue("$id", albumId);
            cmd.ExecuteNonQuery();
        }
        db.SealCatalogRetirements(retirements,transaction);
        transaction.Commit();
    }

    public static void AddToAlbum(PicerDatabase db, long albumId, long imageId, bool recordEdit = true)
    {
        using var transaction = db.BeginTransaction();
        AddToAlbum(db, albumId, imageId, recordEdit, transaction);
        transaction.Commit();
    }

    private static void AddToAlbum(PicerDatabase db, long albumId, long imageId, bool recordEdit, SqliteTransaction transaction)
    {
        using var cmd = db.Command("INSERT OR IGNORE INTO album_images (album_id, image_id, added_utc) VALUES ($aid, $iid, $ts)");
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$aid", albumId);
        cmd.Parameters.AddWithValue("$iid", imageId);
        cmd.Parameters.AddWithValue("$ts", Fmt(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
        if (recordEdit) db.RecordMetadataEdit("album-link", albumId, imageId.ToString(System.Globalization.CultureInfo.InvariantCulture), "1", transaction);
    }

    public static void RemoveFromAlbum(PicerDatabase db, long albumId, long imageId)
    {
        using var transaction = db.BeginTransaction();
        RemoveFromAlbum(db, albumId, imageId, transaction);
        transaction.Commit();
    }

    private static void RemoveFromAlbum(PicerDatabase db, long albumId, long imageId, SqliteTransaction transaction)
    {
        using var cmd = db.Command("DELETE FROM album_images WHERE album_id = $aid AND image_id = $iid");
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$aid", albumId);
        cmd.Parameters.AddWithValue("$iid", imageId);
        cmd.ExecuteNonQuery();
        db.RecordMetadataEdit("album-link", albumId, imageId.ToString(System.Globalization.CultureInfo.InvariantCulture), "0", transaction);
    }

    public static List<ImageRecord> GetAlbumImages(PicerDatabase db, long albumId)
    {
        using var cmd = db.Command("SELECT i.* FROM images i INNER JOIN album_images ai ON ai.image_id = i.id WHERE ai.album_id = $aid AND i.status='active' ORDER BY i.taken_utc IS NULL, i.taken_utc DESC, i.path");
        cmd.Parameters.AddWithValue("$aid", albumId);
        return ReadRecords(cmd.ExecuteReader());
    }

    public static IReadOnlyDictionary<long, ImageRecord[]> GetAlbumImageMap(PicerDatabase db)
    {
        var links = new List<(long Album, long Image)>();
        using (var command = db.Command("SELECT ai.album_id,ai.image_id FROM album_images ai JOIN images i ON i.id=ai.image_id WHERE i.status='active'"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) links.Add((reader.GetInt64(0), reader.GetInt64(1)));
        var images = db.GetImagesByIds(links.Select(link => link.Image)).ToDictionary(image => image.Id);
        return links.GroupBy(link => link.Album).ToDictionary(group => group.Key,
            group => group.Select(link => images[link.Image]).OrderBy(image => image.TakenUtc is null)
                .ThenByDescending(image => image.TakenUtc).ThenBy(image => image.Path).ToArray());
    }

    public static int GetAlbumImageCount(PicerDatabase db, long albumId)
    {
        using var cmd = db.Command("SELECT COUNT(*) FROM album_images WHERE album_id = $aid");
        cmd.Parameters.AddWithValue("$aid", albumId);
        return (int)(long)cmd.ExecuteScalar()!;
    }

    #endregion

    #region Tag Albums

    /// <summary>
    /// Marker description for albums that mirror a user tag. Only albums carrying this
    /// description are removed together with their tag; manually created or camera
    /// albums that happen to share the tag name are left untouched.
    /// </summary>
    public const string TagAlbumDescription = "用户标签相册（自动同步）";

    private const string CameraAlbumDescription = "按相机品牌自动创建";
    private const string CameraAlbumPrefix = "相机: ";

    public static Tag? FindTag(PicerDatabase db, string name, SqliteTransaction? transaction = null)
    {
        using var cmd = db.Command("SELECT id, name, created_utc FROM tags WHERE name = $n");
        if (transaction is not null) cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$n", name);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new Tag { Id = reader.GetInt64(0), Name = reader.GetString(1), CreatedUtc = Parse(reader.GetString(2)) } : null;
    }

    public static Album? FindAlbumByName(PicerDatabase db, string name, SqliteTransaction? transaction = null)
    {
        using var cmd = db.Command("SELECT id, name, creator_id, created_utc, description FROM albums WHERE name = $n");
        if (transaction is not null) cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$n", name);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new Album
        {
            Id = reader.GetInt64(0),
            Name = reader.GetString(1),
            CreatorId = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2),
            CreatedUtc = Parse(reader.GetString(3)),
            Description = reader.IsDBNull(4) ? null : reader.GetString(4)
        };
    }

    /// <summary>
    /// Creates (or reuses) a user tag and its same-named album, then applies both to the
    /// given images so the tag is visible under "我的相册" in directory browsing. An existing
    /// album with the same name is reused as-is and only gains membership.
    /// </summary>
    public static (Tag Tag, Album Album) AddTagWithAlbum(PicerDatabase db, string name, IReadOnlyCollection<long> imageIds)
    {
        using var transaction = db.BeginTransaction();
        var result = AddTagWithAlbum(db, name, imageIds, transaction);
        transaction.Commit();
        return result;
    }

    public static (Tag Tag, Album Album) AddTagWithAlbum(PicerDatabase db, string name,
        IReadOnlyCollection<long> imageIds, SqliteTransaction transaction)
    {
        name = name.Trim();
        var tag = FindTag(db, name, transaction) ?? AddTag(db, name, transaction);
        var album = FindAlbumByName(db, name, transaction) ?? AddAlbum(db, name, TagAlbumDescription, transaction: transaction);
        foreach (var imageId in imageIds)
        {
            AssignTag(db, imageId, tag.Id, transaction);
            AddToAlbum(db, album.Id, imageId, recordEdit: true, transaction);
        }
        return (tag, album);
    }

    /// <summary>
    /// Deletes a tag together with its linked user-tag album (identified by
    /// <see cref="TagAlbumDescription"/>). Returns whether a linked album was removed;
    /// same-named manual or camera albums always survive.
    /// </summary>
    public static bool DeleteTagWithLinkedAlbum(PicerDatabase db, long tagId)
    {
        var tag = GetTags(db).FirstOrDefault(item => item.Id == tagId);
        if (tag is null) return false;
        DeleteTag(db, tagId);
        var album = FindAlbumByName(db, tag.Name);
        if (album is null || !string.Equals(album.Description, TagAlbumDescription, StringComparison.Ordinal)) return false;
        DeleteAlbum(db, album.Id);
        return true;
    }

    /// <summary>
    /// Ensures every existing tag has a same-named album mirroring its image membership.
    /// Camera-brand tags created by <see cref="AutoCreateCameraAlbums"/> are reconciled with
    /// their existing "相机: X" album instead of creating a duplicate. Returns the number of
    /// albums created; repeated runs are incremental no-ops.
    /// </summary>
    public static int BackfillTagAlbums(PicerDatabase db)
    {
        var created = 0;
        foreach (var tag in GetTags(db))
        {
            var album = FindAlbumByName(db, tag.Name) ?? TryFindCameraAlbumForTag(db, tag.Name);
            if (album is null)
            {
                album = AddAlbum(db, tag.Name, TagAlbumDescription);
                created++;
            }
            foreach (var imageId in GetTagImageIds(db, tag.Id))
                AddToAlbum(db, album.Id, imageId);
        }
        return created;
    }

    private static Album? TryFindCameraAlbumForTag(PicerDatabase db, string tagName)
    {
        foreach (var album in GetAlbums(db))
        {
            if (!string.Equals(album.Description, CameraAlbumDescription, StringComparison.Ordinal)) continue;
            if (!album.Name.StartsWith(CameraAlbumPrefix, StringComparison.Ordinal)) continue;
            var brand = album.Name[CameraAlbumPrefix.Length..];
            if (string.Equals(tagName, brand.ToLowerInvariant().Replace(" ", "_"), StringComparison.Ordinal))
                return album;
        }
        return null;
    }

    private static List<long> GetTagImageIds(PicerDatabase db, long tagId)
    {
        using var cmd = db.Command("SELECT it.image_id FROM image_tags it JOIN images i ON i.id = it.image_id WHERE it.tag_id = $id");
        cmd.Parameters.AddWithValue("$id", tagId);
        var ids = new List<long>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    #endregion

    #region Auto Classification

    /// <summary>
    /// Automatically creates time-line albums for each year/month combination that has images with taken dates.
    /// Returns list of created albums.
    /// </summary>
    public static List<Album> AutoCreateTimeLineAlbums(PicerDatabase db)
    {
        // First get all distinct year-month combinations from images with taken_utc
        using var cmd = db.Command(@"
            SELECT DISTINCT 
                strftime('%Y', taken_utc) as year,
                strftime('%m', taken_utc) as month
            FROM images 
            WHERE taken_utc IS NOT NULL
            ORDER BY year, month
        ");

        var albums = new List<Album>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var year = reader.GetString(0);
            var month = reader.GetString(1);
            var albumName = $"{year}年{month}月照片";

            // Check if album already exists
            var checkCmd = db.Command("SELECT id FROM albums WHERE name = $name");
            checkCmd.Parameters.AddWithValue("$name", albumName);
            var existingId = checkCmd.ExecuteScalar() as long?;

            long albumId;
            if (existingId.HasValue && existingId.Value > 0)
            {
                var updateCmd = db.Command("UPDATE albums SET description = $desc WHERE id = $id");
                updateCmd.Parameters.AddWithValue("$desc", $"时间线相册（自动生成）");
                updateCmd.Parameters.AddWithValue("$id", existingId.Value);
                updateCmd.ExecuteNonQuery();
                albumId = existingId.Value;
            }
            else
            {
                var album = AddAlbum(db, albumName, "时间线相册（自动生成）", null);
                albums.Add(album);
                albumId = album.Id;
            }

            // INSERT OR IGNORE makes repeated runs incremental: only newly indexed images are added.
            var addCmd = db.Command(@"
                INSERT OR IGNORE INTO album_images (album_id, image_id, added_utc)
                SELECT $aid, i.id, $ts FROM images i
                WHERE i.status='active' AND STRFTIME('%Y', i.taken_utc) = $year AND STRFTIME('%m', i.taken_utc) = $month
            ");
            addCmd.Parameters.AddWithValue("$aid", albumId);
            addCmd.Parameters.AddWithValue("$ts", Fmt(DateTime.UtcNow));
            addCmd.Parameters.AddWithValue("$year", year);
            addCmd.Parameters.AddWithValue("$month", month);
            addCmd.ExecuteNonQuery();
        }

        return albums;
    }

    /// <summary>
    /// Automatically creates camera-specific albums for all unique camera brands.
    /// Also adds a "CameraBrand" tag to matching images.
    /// </summary>
    public static List<Album> AutoCreateCameraAlbums(PicerDatabase db, bool autoTag = true)
    {
        using var cmd = db.Command(@"
            SELECT DISTINCT camera FROM images 
            WHERE camera IS NOT NULL AND camera <> ''
            ORDER BY camera
        ");

        var albums = new List<Album>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var cameraName = reader.GetString(0).Split(' ')[0]; // Use brand only
            var albumName = $"相机: {cameraName}";

            // Check if album already exists
            var checkCmd = db.Command("SELECT id FROM albums WHERE name = $name");
            checkCmd.Parameters.AddWithValue("$name", albumName);
            var existingId = checkCmd.ExecuteScalar() as long?;

            long albumId;
            if (existingId.HasValue && existingId.Value > 0)
                albumId = existingId.Value;
            else
            {
                var album = AddAlbum(db, albumName, "按相机品牌自动创建", null);
                albums.Add(album);
                albumId = album.Id;
            }

            // Existing albums are retained; only new matching image relations are inserted.
            var addCmd = db.Command(@"
                INSERT OR IGNORE INTO album_images (album_id, image_id, added_utc)
                SELECT $aid, i.id, $ts FROM images i
                WHERE i.status='active' AND i.camera LIKE $pattern
            ");
            addCmd.Parameters.AddWithValue("$aid", albumId);
            addCmd.Parameters.AddWithValue("$ts", Fmt(DateTime.UtcNow));
            addCmd.Parameters.AddWithValue("$pattern", cameraName + "%");
            addCmd.ExecuteNonQuery();

            // Auto-tag if enabled
            if (autoTag)
            {
                EnsureAndAssignTag(db, cameraName.ToLowerInvariant().Replace(" ", "_"), albumId);
            }
        }

        return albums;
    }

    private static void EnsureAndAssignTag(PicerDatabase db, string tagName, long albumId)
    {
        using var cmd = db.Command("SELECT id FROM tags WHERE name = $name");
        cmd.Parameters.AddWithValue("$name", tagName);
        var tagId = cmd.ExecuteScalar() as long?;

        if (!tagId.HasValue || tagId.Value <= 0)
            tagId = AddTag(db, tagName).Id;

        // Add all album images to tag
        using var imgCmd = db.Command("SELECT image_id FROM album_images WHERE album_id = $aid");
        imgCmd.Parameters.AddWithValue("$aid", albumId);
        using var imgReader = imgCmd.ExecuteReader();
        while (imgReader.Read())
            AssignTag(db, imgReader.GetInt64(0), tagId.Value);
    }

    #endregion

    #region Local metadata suggestions

    /// <summary>
    /// Suggests tags based on GPS coordinates or EXIF data.
    /// Suggestions are deterministic local rules and are kept separate from user tags.
    /// </summary>
    public static List<SuggestedTag> ExtractAISuggestions(PicerDatabase db, long imageId)
    {
        var suggestions = new List<SuggestedTag>();

        using var cmd = db.Command(@"
            SELECT gps, width, height, taken_utc, camera FROM images WHERE id = $id
        ");
        cmd.Parameters.AddWithValue("$id", imageId);

        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                if (!reader.IsDBNull(0))
                    suggestions.Add(new SuggestedTag("有GPS信息", Confidence.Medium));

                if (!reader.IsDBNull(1))
                {
                    var w = reader.GetInt32(1);
                    var h = reader.GetInt32(2);
                    if (w > 3000 || h > 3000)
                        suggestions.Add(new SuggestedTag("高像素", Confidence.High));
                    if (w > h)
                        suggestions.Add(new SuggestedTag("横构图", Confidence.Medium));
                }

                if (!reader.IsDBNull(3))
                {
                    var taken = Parse(reader.GetString(3));
                    if (taken.Hour >= 6 && taken.Hour < 9)
                        suggestions.Add(new SuggestedTag("清晨拍摄", Confidence.Low));
                    else if (taken.Hour >= 17 && taken.Hour < 20)
                        suggestions.Add(new SuggestedTag("黄昏拍摄", Confidence.Low));
                }
            }
        }

        var excluded = GetExcludedSuggestionNames(db, imageId);
        return suggestions.Where(suggestion => !excluded.Contains(suggestion.TagName)).ToList();
    }

    public static HashSet<string> GetExcludedSuggestionNames(PicerDatabase db, long imageId)
    {
        using var rejected = db.Command("""
            SELECT tag_name FROM rejected_suggestions WHERE image_id = $id
            UNION ALL
            SELECT t.name FROM image_tags i JOIN tags t ON t.id = i.tag_id WHERE i.image_id = $id
            """);
        rejected.Parameters.AddWithValue("$id", imageId);
        var rejectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var result = rejected.ExecuteReader()) while (result.Read()) rejectedNames.Add(result.GetString(0));
        return rejectedNames;
    }

    public static void RejectSuggestion(PicerDatabase db, long imageId, string tagName)
    {
        using var cmd = db.Command("INSERT OR REPLACE INTO rejected_suggestions(image_id, tag_name, rejected_utc) VALUES($id, $tag, $utc)");
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$tag", tagName);
        cmd.Parameters.AddWithValue("$utc", Fmt(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    #endregion

    private static string Fmt(DateTime dt) => dt.ToUniversalTime().ToString("o");

    private static DateTime Parse(string s) =>
        DateTime.Parse(s, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static List<ImageRecord> ReadRecords(SqliteDataReader reader)
    {
        var list = new List<ImageRecord>();
        while (reader.Read())
        {
            var ordSha = reader.GetOrdinal("sha256");
            var ordThumb = reader.GetOrdinal("thumb_path");
            var ordCam = reader.GetOrdinal("camera");
            var ordGps = reader.GetOrdinal("gps");
            var ordTaken = reader.GetOrdinal("taken_utc");
            var ordModified = reader.GetOrdinal("modified_utc");
            var ordIndexed = reader.GetOrdinal("indexed_utc");
            var ordAhash = reader.GetOrdinal("ahash");
            var ordDhash = reader.GetOrdinal("dhash");

            list.Add(new ImageRecord
            {
                Id = reader.GetInt64(reader.GetOrdinal("id")),
                SourceId = reader.GetInt64(reader.GetOrdinal("source_id")),
                Path = reader.GetString(reader.GetOrdinal("path")),
                FileSize = reader.GetInt64(reader.GetOrdinal("file_size")),
                ModifiedUtc = Parse(reader.GetString(ordModified)),
                Sha256 = reader.IsDBNull(ordSha) ? null : reader.GetString(ordSha),
                Width = reader.GetInt32(reader.GetOrdinal("width")),
                Height = reader.GetInt32(reader.GetOrdinal("height")),
                TakenUtc = reader.IsDBNull(ordTaken) ? null : Parse(reader.GetString(ordTaken)),
                Camera = reader.IsDBNull(ordCam) ? null : reader.GetString(ordCam),
                Gps = reader.IsDBNull(ordGps) ? null : reader.GetString(ordGps),
                ThumbPath = reader.IsDBNull(ordThumb) ? null : reader.GetString(ordThumb),
                Status = reader.GetString(reader.GetOrdinal("status")) == "active" ? ImageStatus.Active : ImageStatus.Missing,
                IndexedUtc = Parse(reader.GetString(ordIndexed)),
                AverageHash = reader.GetInt64(ordAhash),
                DifferenceHash = reader.GetInt64(ordDhash)
            });
        }
        return list;
    }
}
