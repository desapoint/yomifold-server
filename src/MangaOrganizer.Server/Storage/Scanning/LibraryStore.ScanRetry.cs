using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static void StageScanGroups(SqliteConnection database, LibraryRoot root)
    {
        StageYearQualifiedChapters(database, root);
        StageKnownSeries(database, root.Id);
        StageIntakeSplits(database, root.Id);
    }

    private static void SavePathGroups(SqliteConnection database)
    {
        using var command = database.CreateCommand();
        command.CommandText = """
            CREATE TEMP TABLE scan_path_group AS
                SELECT relative_path, series_key, series_title, chapter_hint FROM scan_file;
            CREATE UNIQUE INDEX temp.scan_path_group_path ON scan_path_group(relative_path);
            """;
        command.ExecuteNonQuery();
    }

    private static void RetryChangedArchive(SqliteConnection database, LibraryRoot root, ScanProgress scan,
        string path, MemoryCache loosePageDigests, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = MediaFiles.Resolve(root.Path, path);
        if (file is null || !file.Exists ||
            (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new ScanSourceChangedException();

        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$path", path);
        command.CommandText = """
            SELECT f.size, h.sha256, h.reused
            FROM scan_file f JOIN scan_hash h USING (relative_path)
            WHERE f.relative_path = $path AND h.sha256 IS NOT NULL;
            """;
        long previousSize;
        byte[] previousDigest;
        bool previousReused;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) throw new ScanSourceChangedException();
            previousSize = row.GetInt64(0);
            previousDigest = row.GetFieldValue<byte[]>(1);
            previousReused = row.GetBoolean(2);
        }

        var size = file.Length;
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$modified", new DateTimeOffset(file.LastWriteTimeUtc));
        command.CommandText = """
            CREATE TEMP TABLE scan_groups_before_retry AS
                SELECT relative_path, series_key, series_title, chapter_hint FROM scan_file;
            DELETE FROM scan_hash WHERE relative_path = $path;
            UPDATE scan_file SET size = $size, modified_at = $modified WHERE relative_path = $path;
            -- Undo content-based grouping so an old digest's assignment cannot follow the replacement.
            UPDATE scan_file AS f SET series_key = g.series_key, series_title = g.series_title, chapter_hint = g.chapter_hint
            FROM scan_path_group g WHERE f.relative_path = g.relative_path
                AND (f.series_key, f.series_title, f.chapter_hint) IS NOT (g.series_key, g.series_title, g.chapter_hint);
            """;
        command.ExecuteNonQuery();
        scan.RetryFile(size - previousSize, previousReused);
        StageHashes(database, root, scan, resume: false, loosePageDigests, cancellationToken, retryPath: path);
        StageScanGroups(database, root);

        command.Parameters.AddWithValue("$digest", previousDigest);
        command.CommandText = """
            DELETE FROM scan_archive_extraction WHERE sha256 = $digest
                AND NOT EXISTS (SELECT 1 FROM scan_hash WHERE sha256 = $digest);
            DELETE FROM scan_archive_pages WHERE archive_sha = $digest
                AND NOT EXISTS (SELECT 1 FROM scan_hash WHERE sha256 = $digest);
            CREATE TEMP TABLE scan_retry_cover_group (series_key TEXT PRIMARY KEY) WITHOUT ROWID;
            INSERT OR IGNORE INTO scan_retry_cover_group
            SELECT value FROM scan_groups_before_retry previous JOIN scan_file current USING (relative_path),
                json_each(json_array(previous.series_key, current.series_key))
            WHERE current.relative_path = $path OR
                (previous.series_key, previous.series_title, previous.chapter_hint)
                    IS NOT (current.series_key, current.series_title, current.chapter_hint);
            """;
        command.ExecuteNonQuery();
    }

    private static void VerifyScanMembership(SqliteConnection database, LibraryRoot root, long skippedLinks,
        CancellationToken cancellationToken)
    {
        // Compare the inventory facts without reparsing filenames or rebuilding the scan tables.
        var remaining = new Dictionary<string, LibraryFileFact>(StringComparer.Ordinal);
        using (var command = database.CreateCommand())
        {
            command.CommandText = "SELECT relative_path, extension, size, modified_at FROM scan_file;";
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = new LibraryFileFact(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetDateTimeOffset(3));
                remaining.Add(file.RelativePath, file);
            }
        }

        LibraryScanner.RequireRoot(root.Path);
        var currentSkippedLinks = LibraryScanner.Collect(root.Path, file =>
        {
            if (!remaining.Remove(file.RelativePath, out var staged) || file != staged)
                throw new ScanSourceChangedException();
        }, cancellationToken);
        if (remaining.Count != 0 || currentSkippedLinks != skippedLinks)
            throw new ScanSourceChangedException();
    }
}
