using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static void StageHashes(SqliteConnection database, LibraryRoot root, ScanProgress scan, bool resume, MemoryCache loosePageDigests,
        CancellationToken cancellationToken)
    {
        scan.StartPhase("hashing");
        // Copy just the reusable metadata before reading files so the catalog is free for interactive writes.
        using var snapshot = database.CreateCommand();
        snapshot.CommandText = """
            CREATE TEMP TABLE scan_cached_hash AS
            SELECT f.relative_path, saved.scan_stamp, content.sha256, saved.scan_chapters, saved.scan_chapter_source
            FROM scan_file f
            JOIN library_file saved ON saved.root_id = $root AND saved.relative_path = f.relative_path
                AND saved.scan_stamp IS NOT NULL AND saved.size = f.size AND saved.modified_at = f.modified_at
                AND saved.volume_hint IS f.volume_hint
                AND (f.volume_hint IS NULL OR (saved.chapter_hint IS NULL) = (f.chapter_hint IS NULL))
            JOIN library_content content ON content.id = saved.content_id
            WHERE $reuse;
            CREATE UNIQUE INDEX temp.scan_cached_hash_path ON scan_cached_hash(relative_path);
            INSERT OR REPLACE INTO scan_cached_hash
            SELECT file.relative_path, saved.value ->> 8, unhex(saved.value ->> 5), saved.value ->> 6, saved.value ->> 7
            FROM library_scan_checkpoint checkpoint, json_each(checkpoint.digests) saved
            JOIN scan_file file ON file.relative_path = saved.value ->> 0
                AND file.size = saved.value ->> 1 AND file.modified_at = saved.value ->> 2
                AND file.volume_hint IS saved.value ->> 3
                AND (file.volume_hint IS NULL OR (file.chapter_hint IS NULL) = (saved.value ->> 4 IS NULL))
            WHERE checkpoint.root_id = $root AND $checkpoint;
            """;
        snapshot.Parameters.AddWithValue("$root", root.Id);
        snapshot.Parameters.AddWithValue("$reuse", !scan.Full);
        snapshot.Parameters.AddWithValue("$checkpoint", resume || !scan.Full);
        snapshot.ExecuteNonQuery();
        using var transaction = database.BeginTransaction(deferred: true);
        using var query = database.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT f.relative_path, f.size, f.modified_at, f.extension, f.volume_hint, f.chapter_hint,
                saved.scan_stamp, saved.sha256, saved.scan_chapters, saved.scan_chapter_source,
                COALESCE(previous.refresh_import_evidence, 0)
            FROM scan_file f
            LEFT JOIN scan_cached_hash saved ON saved.relative_path = f.relative_path
            LEFT JOIN library_file previous ON previous.root_id = $root AND previous.relative_path = f.relative_path
            ORDER BY f.relative_path;
            """;
        query.Parameters.AddWithValue("$root", root.Id);
        using var insert = database.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO scan_hash VALUES ($path, $sha256, $chapters, $source, $stamp, $observation);";
        var path = insert.Parameters.Add("$path", SqliteType.Text);
        var sha256 = insert.Parameters.Add("$sha256", SqliteType.Blob);
        var chapters = insert.Parameters.Add("$chapters", SqliteType.Text);
        var source = insert.Parameters.Add("$source", SqliteType.Text);
        var stamp = insert.Parameters.Add("$stamp", SqliteType.Text);
        var observation = insert.Parameters.Add("$observation", SqliteType.Text);
        insert.Prepare();

        using var cachedExtraction = database.CreateCommand();
        cachedExtraction.Transaction = transaction;
        cachedExtraction.CommandText = """
            SELECT EXISTS(SELECT 1 FROM scan_archive_extraction WHERE sha256 = $digest)
                OR EXISTS(SELECT 1 FROM library_content content
                    JOIN structure_archive_extraction stored ON stored.content_id = content.id
                    JOIN reader_page_manifest manifest ON manifest.content_id = content.id AND manifest.page_revision = $page
                    WHERE content.sha256 = $digest AND stored.extractor_revision = $extractor AND stored.page_revision = $page);
            """;
        var lookupDigest = cachedExtraction.Parameters.Add("$digest", SqliteType.Blob);
        cachedExtraction.Parameters.AddWithValue("$extractor", ArchiveStructureExtractor.Revision);
        cachedExtraction.Parameters.AddWithValue("$page", BookReader.PageRevision);
        cachedExtraction.Prepare();

        using var stageExtraction = database.CreateCommand();
        stageExtraction.Transaction = transaction;
        stageExtraction.CommandText = "INSERT INTO scan_archive_extraction VALUES ($digest, $evidence, $fingerprint, $pages);";
        var stageDigest = stageExtraction.Parameters.Add("$digest", SqliteType.Blob);
        var evidence = stageExtraction.Parameters.Add("$evidence", SqliteType.Text);
        var fingerprint = stageExtraction.Parameters.Add("$fingerprint", SqliteType.Text);
        var pages = stageExtraction.Parameters.Add("$pages", SqliteType.Text);
        stageExtraction.Prepare();

        bool NeedsExtraction(byte[] digest)
        {
            lookupDigest.Value = digest;
            return (long)cachedExtraction.ExecuteScalar()! == 0;
        }

        var buffer = new byte[64 * 1024];
        try
        {
            using var rows = query.ExecuteReader();
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = rows.GetString(0);
                scan.BeginFile(relativePath);
                var file = MediaFiles.Resolve(root.Path, relativePath);
                var volumePath = ArchivePages.Supports(rows.GetString(3)) && !rows.IsDBNull(4) && rows.IsDBNull(5) ? relativePath : null;
                var cached = rows.IsDBNull(7) || rows.IsDBNull(6) ? null : new IndexedDigest(rows.GetFieldValue<byte[]>(7), rows.GetString(6),
                    ReadText(rows, 8), ReadText(rows, 9));
                var result = file is null ? null : rows.GetString(3) == LooseImagePages.Format
                    ? ReadLoose(file, rows.GetInt64(1), rows.GetDateTimeOffset(2), cancellationToken, scan, loosePageDigests, NeedsExtraction)
                    : LibraryFileHasher.ReadForIndex(file, rows.GetInt64(1), rows.GetDateTimeOffset(2).UtcDateTime,
                    buffer, cancellationToken, scan.ReadBytes, volumePath, cached, rows.GetBoolean(10), NeedsExtraction);
                path.Value = relativePath;
                sha256.Value = (object?)result?.Digest ?? DBNull.Value;
                chapters.Value = (object?)result?.Chapters ?? DBNull.Value;
                source.Value = (object?)result?.ChapterSource ?? DBNull.Value;
                stamp.Value = (object?)result?.Stamp ?? DBNull.Value;
                observation.Value = (object?)result?.ObservationStamp ?? DBNull.Value;
                insert.ExecuteNonQuery();
                if (result?.Extraction is { } extraction)
                {
                    var payload = SerializePageManifest(extraction.PageManifest);
                    stageDigest.Value = result.Digest;
                    evidence.Value = (object?)SerializeArchiveExtraction(extraction) ?? DBNull.Value;
                    fingerprint.Value = payload is null ? DBNull.Value : extraction.PageManifest!.Fingerprint;
                    pages.Value = (object?)payload ?? DBNull.Value;
                    stageExtraction.ExecuteNonQuery();
                }
                scan.FinishedFile(result is not null, result?.Reused == true);
            }
        }
        catch (OperationCanceledException) when (scan.RequestedAction is not null)
        {
            transaction.Commit();
            throw;
        }

        transaction.Commit();
    }

    private static IndexedDigest? ReadLoose(FileInfo path, long size, DateTimeOffset modified, CancellationToken cancellationToken,
        ScanProgress scan, MemoryCache loosePageDigests, Func<byte[], bool> needsExtraction)
    {
        using var archive = LooseImagePages.Open(path, size, modified, cancellationToken, out var digest, scan.ReadBytes, pageDigests: loosePageDigests);
        if (archive is null || digest is null) return null;
        return new(digest, null, null, null)
        {
            Extraction = needsExtraction(digest) ? ArchiveStructureExtractor.Read(archive, cancellationToken) : null,
        };
    }

    private static void VerifyStagedSources(SqliteConnection database, LibraryRoot root, MemoryCache loosePageDigests, CancellationToken cancellationToken)
    {
        using var query = database.CreateCommand();
        query.CommandText = """
            SELECT f.relative_path, f.size, f.modified_at, f.extension, h.sha256, h.stamp, h.observation_stamp
            FROM scan_file f JOIN scan_hash h USING (relative_path);
            """;
        var buffer = new byte[64 * 1024];
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = rows.GetString(0);
            var file = MediaFiles.Resolve(root.Path, relative);
            var size = rows.GetInt64(1);
            var modified = rows.GetDateTimeOffset(2);
            var loose = rows.GetString(3) == LooseImagePages.Format;
            if (file is null) throw new ScanSourceChangedException();
            if (rows.IsDBNull(4))
            {
                var same = loose ? LooseImagePages.Describe(file, relative) is { } current && current.Size == size && current.ModifiedAt == modified :
                    file.Exists && file.Length == size && file.LastWriteTimeUtc == modified.UtcDateTime;
                if (!same) throw new ScanSourceChangedException();
                continue;
            }

            var digest = rows.GetFieldValue<byte[]>(4);
            if (loose)
            {
                using var archive = LooseImagePages.Open(file, size, modified, cancellationToken, out var currentDigest, pageDigests: loosePageDigests);
                if (archive is null || !currentDigest.AsSpan().SequenceEqual(digest)) throw new ScanSourceChangedException();
            }
            else if (!LibraryFileHasher.MatchesObservation(file, size, modified.UtcDateTime, buffer, cancellationToken,
                digest, ReadText(rows, 5), ReadText(rows, 6))) throw new ScanSourceChangedException();
        }
    }
}
