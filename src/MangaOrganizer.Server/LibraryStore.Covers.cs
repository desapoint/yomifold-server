using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record ClearedArtwork(long Images, long ImageBytes);

internal sealed partial class LibraryStore
{
    public ClearedArtwork? ClearArtworkCache()
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM library_root WHERE state IN ('queued', 'scanning'))
                OR EXISTS(SELECT 1 FROM file_operation WHERE state IN ('applying', 'restoring'));
            """;
        if ((long)command.ExecuteScalar()! != 0) return null;

        command.CommandText = "SELECT COUNT(*), COALESCE(SUM(length(data)), 0) FROM artwork.image;";
        ClearedArtwork cleared;
        using (var rows = command.ExecuteReader())
        {
            rows.Read();
            cleared = new(rows.GetInt64(0), rows.GetInt64(1));
        }
        ClearIndexedArtwork(command);
        command.CommandText = "PRAGMA artwork.incremental_vacuum;";
        command.ExecuteNonQuery();
        transaction.Commit();
        return cleared;
    }

    private static void ClearIndexedArtwork(SqliteCommand command)
    {
        command.CommandText = """
            DELETE FROM artwork.archive_cover;
            DELETE FROM artwork.archive_without_pages;
            DELETE FROM library_sidecar_stamp;
            DELETE FROM artwork.folder_cover;
            DELETE FROM artwork.image;
            """;
        command.ExecuteNonQuery();
    }

    public SeriesCoverPicture? ReadCover(Guid rootId, string seriesKey, bool highResolution = false, bool localOnly = false,
        bool publishedOnly = false, string[]? knownTags = null, bool thumbnail = false)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", rootId);
        command.Parameters.AddWithValue("$series", seriesKey);
        if (rootId == Guid.Empty)
        {
            if (localOnly || LinkedMetadataId(command, seriesKey) == null) return null;
            var stored = ReadPreferredCover(command, "$linkedMetadata", knownTags, thumbnail);
            if (stored == null || stored.Data == null && stored.ETag == null) return null;
            if (!stored.NeedsThumbnail) return stored with { ProviderUrl = null };
            transaction.Commit();
            var thumb = CoverCache.SaveCoverThumbnail(database, seriesKey[32..], new(stored.Data, stored.ETag, true), preferred: true);
            return stored with { Data = thumb.Data, ETag = thumb.ETag, ProviderUrl = null };
        }
        var (source, metadataId, published) = ReadSavedCover(command, published: true);
        if (!published)
        {
            if (publishedOnly) return null;
            source = ReadAutomaticSeriesCover(command, published: false);
            if (!localOnly && GroupExists(command))
            {
                command.CommandText = "SELECT " + MetadataIdForGroup;
                metadataId = command.ExecuteScalar() as string;
            }
        }

        command.Parameters.AddWithValue("$coverMetadata", (object?)metadataId ?? DBNull.Value);
        if (!localOnly && metadataId is not null && ReadPreferredCover(command, "$coverMetadata", knownTags, thumbnail) is { } preferred &&
            (preferred.Data is not null || preferred.ETag is not null ||
                preferred.Provider is { } provider && MetadataProviderSettings.AllowsAutomatic(this, provider)))
        {
            if (preferred.Data is not null || preferred.ETag is not null)
            {
                if (!preferred.NeedsThumbnail) return preferred with { ProviderUrl = null };
                transaction.Commit();
                var preview = CoverCache.SaveCoverThumbnail(database, metadataId, new(preferred.Data, preferred.ETag, true), preferred: true);
                return preferred with { Data = preview.Data, ETag = preview.ETag, ProviderUrl = null };
            }
            return highResolution && preferred.Provider is { } coverSource &&
                ProviderArtworkUrls.Validate(coverSource, ReadMetadataById(command, "$coverMetadata")?.ProviderDetails?.CoverLargeUrl) is { } larger
                ? preferred with { ProviderUrl = larger } : preferred;
        }

        if (source is null) return null;
        if (new CoverCache(database, transaction).Read(source.Sha256, knownTags, thumbnail) is { } image)
        {
            if (image.NeedsThumbnail)
            {
                transaction.Commit();
                image = CoverCache.SaveCoverThumbnail(database, source.Sha256, image);
            }
            return new(image.Data, null, ETag: image.ETag);
        }

        // Populate older series cover records on their first request after an upgrade.
        command.CommandText = "SELECT path FROM library_folder WHERE root_id = $root;";
        var path = command.ExecuteScalar() as string;
        transaction.Commit();
        var cache = new CoverCache(database);
        if (path is null || CoverArt.Read(path, source) is not { } original || cache.StoreVerified(original, source.Sha256) is not { } digest ||
            cache.Read(digest, knownTags, thumbnail) is not { } rebuilt) return null;
        rebuilt = CoverCache.SaveCoverThumbnail(database, digest, rebuilt);
        return new(rebuilt.Data, null, ETag: rebuilt.ETag);
    }

    public CachedCoverImage? ReadFileCover(Guid rootId, string fileId, string[]? knownTags)
    {
        using var database = OpenCoverDatabase();
        using var command = database.CreateCommand();
        command.CommandText = $$"""
            SELECT {{CoverCache.SelectPayload(command, "image", knownTags)}}, image.etag
            FROM library_file file JOIN library_folder folder ON folder.root_id = file.root_id
            JOIN library_content content ON content.id = file.content_id
            JOIN artwork.archive_cover cover ON cover.archive_sha = content.sha256
            JOIN artwork.image image ON image.sha256 = cover.image_sha
            WHERE file.root_id = $root AND file.id = $file;
            """;
        command.Parameters.AddWithValue("$root", rootId);
        command.Parameters.AddWithValue("$file", fileId);
        return CoverCache.ReadImage(command);
    }

    private SqliteConnection OpenCoverDatabase()
    {
        var database = OpenDatabase();
        try
        {
            CoverCache.Attach(database, dataDirectory);
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    private static void StageCovers(SqliteConnection database, SqliteConnection artwork, LibraryRoot root, ScanProgress scan,
        CancellationToken cancellationToken, bool retryGroupsOnly = false)
    {
        using var snapshot = database.CreateCommand();
        var clearStaged = retryGroupsOnly ? """
            DELETE FROM scan_cover WHERE series_key IN (SELECT series_key FROM scan_retry_cover_group);
            DELETE FROM scan_sidecar WHERE series_key IN (SELECT series_key FROM scan_retry_cover_group);
            """ : """
            DELETE FROM scan_cover;
            DELETE FROM scan_sidecar;
            DELETE FROM scan_archive_pages;
            """;
        var scope = retryGroupsOnly ? "WHERE f.series_key IN (SELECT series_key FROM scan_retry_cover_group)" : "";
        snapshot.CommandText = clearStaged + "\n" + $$"""
            CREATE TEMP TABLE scan_cover_input AS
            WITH directories AS (
                SELECT directory, COUNT(DISTINCT series_key) = 1 AS unambiguous FROM scan_file GROUP BY directory
            )
            SELECT f.series_key, f.directory, d.unambiguous, f.relative_path, f.extension, f.size, f.modified_at,
                h.sha256 AS archive_sha, f.series_title, h.stamp, cover.entry, image.sha256 AS image_sha,
                no_pages.archive_sha IS NOT NULL AS without_pages,
                COALESCE(staged.page_count, content.archive_page_count) AS archive_page_count,
                f.volume_hint, f.chapter_hint, content.manual_volume, {{ArchiveCoverHints("content.id", "h.detected_chapters")}}, h.observation_stamp
            FROM scan_file f JOIN directories d USING(directory)
            LEFT JOIN scan_hash h ON h.relative_path = f.relative_path
            LEFT JOIN library_content content ON content.sha256 = h.sha256
            LEFT JOIN scan_archive_pages staged ON staged.archive_sha = h.sha256
            LEFT JOIN artwork.archive_cover cover ON cover.archive_sha = h.sha256 AND cover.codec_version = $codec
            LEFT JOIN artwork.image image ON image.sha256 = cover.image_sha AND {{CoverCache.CurrentImageEncoding}}
            LEFT JOIN artwork.archive_without_pages no_pages ON no_pages.archive_sha = h.sha256 AND no_pages.codec_version = $codec
            {{scope}};
            """;
        snapshot.Parameters.AddWithValue("$codec", CoverCache.ArchiveCodecVersion);
        snapshot.Parameters.AddWithValue("$imageEncoderVersion", CoverCache.ImageEncoderVersion);
        snapshot.ExecuteNonQuery();

        // Keep extraction and encoding outside any transaction on the persistent databases.
        using var transaction = database.BeginTransaction(deferred: true);
        using var query = database.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT COUNT(DISTINCT series_key) FROM scan_file;";
        var groups = (long)query.ExecuteScalar()!;
        if (retryGroupsOnly)
        {
            query.CommandText = """
                SELECT (SELECT COUNT(DISTINCT series_key) FROM scan_cover_input), (SELECT COUNT(*) FROM scan_cover);
                """;
            using var counts = query.ExecuteReader();
            counts.Read();
            scan.BeginCovers(groups, groups - counts.GetInt64(0), counts.GetInt64(1));
        }
        else scan.BeginCovers(groups);
        query.CommandText = """
            SELECT series_key, directory, unambiguous, relative_path, extension, size, modified_at, archive_sha, series_title,
                stamp, entry, image_sha, without_pages, archive_page_count, volume_hint, chapter_hint, manual_volume,
                assigned, inferred_volume, inferred_chapters, observation_stamp
            FROM scan_cover_input ORDER BY series_key, relative_path;
            """;
        using var insert = database.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO scan_cover VALUES ($seriesKey, $path, $size, $modified, $entry, $sha256);";
        var key = insert.Parameters.Add("$seriesKey", SqliteType.Text);
        var path = insert.Parameters.Add("$path", SqliteType.Text);
        var size = insert.Parameters.Add("$size", SqliteType.Integer);
        var modified = insert.Parameters.Add("$modified", SqliteType.Text);
        var entry = insert.Parameters.Add("$entry", SqliteType.Text);
        var sha256 = insert.Parameters.Add("$sha256", SqliteType.Blob);

        using var rememberSidecar = database.CreateCommand();
        rememberSidecar.Transaction = transaction;
        rememberSidecar.CommandText = "INSERT INTO scan_sidecar VALUES ($series, $path, $image, $stamp);";
        var candidateSeries = rememberSidecar.Parameters.Add("$series", SqliteType.Text);
        var candidatePath = rememberSidecar.Parameters.Add("$path", SqliteType.Text);
        var candidateImage = rememberSidecar.Parameters.Add("$image", SqliteType.Blob);
        var candidateStamp = rememberSidecar.Parameters.Add("$stamp", SqliteType.Text);

        using var findSidecar = artwork.CreateCommand();
        findSidecar.CommandText = $$"""
            SELECT cover.image_sha FROM library_sidecar_stamp saved
            JOIN artwork.folder_cover cover USING(root_id, relative_path)
            JOIN artwork.image image ON image.sha256 = cover.image_sha
            WHERE saved.root_id = $root AND saved.relative_path = $path AND saved.stamp = $stamp AND {{CoverCache.CurrentImageEncoding}};
            """;
        findSidecar.Parameters.AddWithValue("$root", root.Id);
        findSidecar.Parameters.AddWithValue("$imageEncoderVersion", CoverCache.ImageEncoderVersion);
        var sidecarPath = findSidecar.Parameters.Add("$path", SqliteType.Text);
        var sidecarStamp = findSidecar.Parameters.Add("$stamp", SqliteType.Text);

        using var rememberPages = database.CreateCommand();
        rememberPages.Transaction = transaction;
        rememberPages.CommandText = "INSERT OR IGNORE INTO scan_archive_pages VALUES ($sha, $count);";
        var archiveSha = rememberPages.Parameters.Add("$sha", SqliteType.Blob);
        var pageCount = rememberPages.Parameters.Add("$count", SqliteType.Integer);
        var counted = new HashSet<string>(StringComparer.Ordinal);

        var cache = new CoverCache(artwork);
        string? currentKey = null;
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var archiveCovers = new List<(CoverSource, ArchiveCoverOrder)>();
        using (var rows = query.ExecuteReader())
        {
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var seriesKey = rows.GetString(0);
                if (currentKey != seriesKey)
                {
                    PublishCandidate();
                    currentKey = seriesKey;
                    directories.Clear();
                    archiveCovers.Clear();
                }

                if (rows.GetBoolean(2)) directories.Add(rows.GetString(1));
                if (ArchivePages.Supports(rows.GetString(4)) && !rows.IsDBNull(7))
                {
                    var archiveDigest = rows.GetFieldValue<byte[]>(7);
                    var relativePath = rows.GetString(3);
                    scan.BeginFile(relativePath);
                    var fileSize = rows.GetInt64(5);
                    var modifiedAt = rows.GetDateTimeOffset(6);
                    var withoutPages = rows.GetBoolean(12);
                    var needsCount = rows.IsDBNull(13) || rows.IsDBNull(11) && !withoutPages;
                    if (withoutPages && !needsCount && rows.IsDBNull(11)) continue;

                    var cover = rows.IsDBNull(11)
                        ? cache.FindArchive(archiveDigest, relativePath, fileSize, modifiedAt)
                        : new CoverSource(relativePath, fileSize, modifiedAt, rows.GetString(10), rows.GetFieldValue<byte[]>(11));
                    var digest = needsCount ? Convert.ToHexString(archiveDigest) : null;
                    var findCover = cover is null && !withoutPages;
                    if ((findCover || digest is not null && !counted.Contains(digest)) &&
                        CoverArt.InspectArchiveCover(cache, root.Path, relativePath, fileSize, modifiedAt,
                            ReadText(rows, 9), findCover, cancellationToken, ReadText(rows, 20)) is { } inspected)
                    {
                        if (inspected.Cover is { } found)
                        {
                            cover = found;
                            cache.RememberArchive(archiveDigest, found);
                        }
                        else if (inspected.PageCount == 0)
                        {
                            cache.RememberArchiveWithoutPages(archiveDigest);
                        }
                        if (digest is not null && counted.Add(digest))
                        {
                            archiveSha.Value = archiveDigest;
                            pageCount.Value = inspected.PageCount;
                            rememberPages.ExecuteNonQuery();
                        }
                    }
                    if (cover is not null)
                    {
                        archiveCovers.Add((cover, ReadArchiveCoverOrder(rows, 14, relativePath, ReadText(rows, 8))));
                    }
                }
            }
        }

        PublishCandidate();
        transaction.Commit();
        snapshot.CommandText = "DROP TABLE scan_cover_input;";
        snapshot.ExecuteNonQuery();

        byte[]? ReuseSidecar(string relativePath, string stamp)
        {
            if (scan.Full) return null;
            sidecarPath.Value = relativePath;
            sidecarStamp.Value = stamp;
            return findSidecar.ExecuteScalar() as byte[];
        }

        void PublishCandidate()
        {
            if (currentKey is null) return;

            CoverSource? firstSidecar = null;
            candidateSeries.Value = currentKey;
            foreach (var sidecar in directories.SelectMany(directory => CoverArt.FindSidecars(root.Path, directory, cache, ReuseSidecar)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                firstSidecar ??= sidecar;
                candidatePath.Value = sidecar.RelativePath;
                candidateImage.Value = sidecar.Sha256;
                candidateStamp.Value = (object?)sidecar.Stamp ?? DBNull.Value;
                rememberSidecar.ExecuteNonQuery();
            }

            var source = firstSidecar ?? ArchiveCoverOrder.First(archiveCovers);
            scan.CheckedCover(source is not null);
            if (source is null) return;

            key.Value = currentKey;
            path.Value = source.RelativePath;
            size.Value = source.Size;
            modified.Value = source.ModifiedAt;
            entry.Value = (object?)source.ArchiveEntry ?? DBNull.Value;
            sha256.Value = source.Sha256;
            insert.ExecuteNonQuery();
        }
    }

    private static string ArchiveCoverHints(string content, string detected = "NULL") => $$"""
        (SELECT json_group_array(json_array(ch.volume, ch.chapter)) FROM content_chapter ch WHERE ch.content_id = {{content}}) AS assigned,
        (SELECT i.volume FROM active_inferred_volume_chapters i WHERE i.content_id = {{content}}) AS inferred_volume,
        COALESCE((SELECT i.chapters FROM active_inferred_volume_chapters i WHERE i.content_id = {{content}}), {{detected}}) AS inferred_chapters
        """;

    private static ArchiveCoverOrder ReadArchiveCoverOrder(SqliteDataReader row, int index, string path, string? title) =>
        ArchiveCoverOrder.ForFile(path, title, ReadText(row, index), ReadText(row, index + 1), ReadText(row, index + 2),
            JsonSerializer.Deserialize<string[][]>(row.GetString(index + 3)) ?? [], ReadText(row, index + 4),
            ReadText(row, index + 5) is { } inferred ? JsonSerializer.Deserialize<string[]>(inferred) ?? [] : []);

    private static void RefreshCoversForCoverage(SqliteConnection database, SqliteTransaction transaction, IEnumerable<string> contentIds)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT DISTINCT root_id, series_key FROM library_file
            WHERE series_key IS NOT NULL AND content_id IN (SELECT value FROM json_each($contentIds));
            """;
        command.Parameters.AddWithValue("$contentIds", JsonSerializer.Serialize(contentIds.Distinct()));
        var groups = new List<(Guid root, string series)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) groups.Add((rows.GetGuid(0), rows.GetString(1)));
        command.CommandText = """
            INSERT INTO published_cover_dirty
            SELECT DISTINCT root_id, series_key FROM library_file
            WHERE series_key IS NOT NULL AND content_id IN (SELECT value FROM json_each($contentIds))
            ON CONFLICT DO NOTHING;
            """;
        command.ExecuteNonQuery();
        foreach (var (root, series) in groups) RefreshManagedArchiveCover(database, transaction, root, series);
    }
}
