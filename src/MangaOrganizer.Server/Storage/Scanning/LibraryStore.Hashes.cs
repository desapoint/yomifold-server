using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static void StageHashes(SqliteConnection database, LibraryRoot root, ScanProgress scan, bool resume,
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
        insert.CommandText = "INSERT INTO scan_hash VALUES ($path, $sha256, $chapters, $source, $stamp);";
        var path = insert.Parameters.Add("$path", SqliteType.Text);
        var sha256 = insert.Parameters.Add("$sha256", SqliteType.Blob);
        var chapters = insert.Parameters.Add("$chapters", SqliteType.Text);
        var source = insert.Parameters.Add("$source", SqliteType.Text);
        var stamp = insert.Parameters.Add("$stamp", SqliteType.Text);
        insert.Prepare();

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
                    ? ReadLoose(file, rows.GetInt64(1), rows.GetDateTimeOffset(2), cancellationToken, scan)
                    : LibraryFileHasher.ReadForIndex(file, rows.GetInt64(1), rows.GetDateTimeOffset(2).UtcDateTime,
                    buffer, cancellationToken, scan.ReadBytes, volumePath, cached, rows.GetBoolean(10));
                path.Value = relativePath;
                sha256.Value = (object?)result?.Digest ?? DBNull.Value;
                chapters.Value = (object?)result?.Chapters ?? DBNull.Value;
                source.Value = (object?)result?.ChapterSource ?? DBNull.Value;
                stamp.Value = (object?)result?.Stamp ?? DBNull.Value;
                insert.ExecuteNonQuery();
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

    private static IndexedDigest? ReadLoose(FileInfo path, long size, DateTimeOffset modified, CancellationToken cancellationToken, ScanProgress scan)
    {
        using var archive = LooseImagePages.Open(path, size, modified, cancellationToken, out var digest, scan.ReadBytes);
        return digest is null ? null : new(digest, null, null, null);
    }
}
