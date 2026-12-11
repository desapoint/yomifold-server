using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ManagedFile(string Id, string RelativePath, string ContentId, long Size, byte[] Sha256, string SeriesKey,
    string? SeriesTitle, string? Volume, string? Chapter);
internal sealed record FileOperation(Guid Id, string State, Guid SourceRoot, Guid TargetRoot, string SourceBase, string TargetBase,
    string SourcePath, string TargetPath, string FileId, string ContentId, long Size, byte[] Sha256, string SeriesKey,
    string? SeriesTitle, string? Volume, string? Chapter, string? Message, FileOperationCover[] Covers,
    string? QuarantineKeepFile = null, string? QuarantineKeepPath = null, bool IntakeTransfer = false,
    Guid? QuarantineKeepRoot = null, string? QuarantineKeepBase = null, int? TrashRetentionDays = null, string? DeletionKind = null);
internal sealed record FileOperationCover(string SourcePath, string TargetPath, long Size, byte[] Sha256, bool Published = false);

internal sealed partial class LibraryStore
{
    private const string OperationColumns = """
        id, state, source_root, target_root, source_base, target_base, source_path, target_path,
        file_id, content_id, size, sha256, series_key, series_title, volume_hint, chapter_hint, message,
        cover_plan, quarantine_keep_file, quarantine_keep_path, intake_transfer, quarantine_keep_root, quarantine_keep_base, trash_retention_days,
        deletion_kind
        """;

    public ManagedFile? ReadManagedFile(Guid root, string fileId)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT f.id, f.relative_path, f.content_id, f.size, c.sha256, f.series_key, f.series_title, f.volume_hint, f.chapter_hint
            FROM library_file f JOIN library_content c ON c.id = f.content_id
            JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND f.id = $file AND f.extension <> 'images' AND folder.managed = 1;
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$file", fileId);
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3), rows.GetFieldValue<byte[]>(4),
            rows.GetString(5), ReadText(rows, 6), ReadText(rows, 7), ReadText(rows, 8)) : null;
    }

    public string? ReadManagedRoot(Guid root)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT path FROM library_folder WHERE root_id = $root AND managed = 1;";
        command.Parameters.AddWithValue("$root", root);
        return command.ExecuteScalar() as string;
    }

    public bool HasOtherSeriesInFolder(Guid root, string path, string series)
    {
        using var database = OpenDatabase();
        return HasOtherSeriesInFolder(database, null, root, path, series);
    }

    private static bool HasOtherSeriesInFolder(SqliteConnection database, SqliteTransaction? transaction, Guid root, string path, string series)
    {
        var directory = path[..(path.LastIndexOf('/') + 1)];
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM library_file WHERE root_id = $root AND series_key <> $series
                AND substr(relative_path, 1, length($directory)) = $directory
                AND instr(substr(relative_path, length($directory) + 1), '/') = 0);
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$directory", directory);
        command.Parameters.AddWithValue("$series", series);
        return (long)command.ExecuteScalar()! != 0;
    }

    public IReadOnlyList<FileOperation> ReadFileOperations()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT " + OperationColumns + " FROM file_operation ORDER BY created_at DESC LIMIT 50;";
        using var rows = command.ExecuteReader();
        var result = new List<FileOperation>();
        while (rows.Read()) result.Add(ReadOperation(rows));
        return result;
    }

    public FileOperation? ReadFileOperation(Guid id)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT " + OperationColumns + " FROM file_operation WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        using var rows = command.ExecuteReader();
        return rows.Read() ? ReadOperation(rows) : null;
    }

    public void RecordFileOperation(FileOperation operation)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        WriteFileOperation(command, operation);
    }

    private static void WriteFileOperation(SqliteCommand command, FileOperation operation)
    {
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO file_operation(id, state, source_root, target_root, source_base, target_base, source_path,
                target_path, file_id, content_id, size, sha256, series_key, series_title, volume_hint, chapter_hint,
                created_at, updated_at, cover_plan, quarantine_keep_file, quarantine_keep_path, intake_transfer,
                quarantine_keep_root, quarantine_keep_base, trash_retention_days, deletion_kind)
            VALUES($id, $state, $sourceRoot, $targetRoot, $sourceBase, $targetBase, $sourcePath,
                $targetPath, $file, $content, $size, $sha256, $series, $title, $volume, $chapter, $now, $now,
                $covers, $keepFile, $keepPath, $intake, $keepRoot, $keepBase, $retention, $deletionKind);
            """;
        command.Parameters.AddWithValue("$id", operation.Id);
        command.Parameters.AddWithValue("$state", operation.State);
        command.Parameters.AddWithValue("$sourceRoot", operation.SourceRoot);
        command.Parameters.AddWithValue("$targetRoot", operation.TargetRoot);
        command.Parameters.AddWithValue("$sourceBase", operation.SourceBase);
        command.Parameters.AddWithValue("$targetBase", operation.TargetBase);
        command.Parameters.AddWithValue("$sourcePath", operation.SourcePath);
        command.Parameters.AddWithValue("$targetPath", operation.TargetPath);
        command.Parameters.AddWithValue("$file", operation.FileId);
        command.Parameters.AddWithValue("$content", operation.ContentId);
        command.Parameters.AddWithValue("$size", operation.Size);
        command.Parameters.AddWithValue("$sha256", operation.Sha256);
        AddSeriesParameters(command, operation);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.Parameters.AddWithValue("$covers", JsonSerializer.Serialize(operation.Covers));
        command.Parameters.AddWithValue("$keepFile", (object?)operation.QuarantineKeepFile ?? DBNull.Value);
        command.Parameters.AddWithValue("$keepPath", (object?)operation.QuarantineKeepPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$intake", operation.IntakeTransfer);
        command.Parameters.AddWithValue("$keepRoot", (object?)operation.QuarantineKeepRoot ?? DBNull.Value);
        command.Parameters.AddWithValue("$keepBase", (object?)operation.QuarantineKeepBase ?? DBNull.Value);
        command.Parameters.AddWithValue("$retention", (object?)operation.TrashRetentionDays ?? DBNull.Value);
        command.Parameters.AddWithValue("$deletionKind", (object?)operation.DeletionKind ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public void RecordCoverPublication(Guid id, FileOperationCover[] covers)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "UPDATE file_operation SET cover_plan = $covers, updated_at = $now WHERE id = $id AND state = 'applying';";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$covers", JsonSerializer.Serialize(covers));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.ExecuteNonQuery();
    }

    public bool BeginFileOperation(Guid id, bool restore)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            UPDATE file_operation AS op SET state = $next, updated_at = $now, message = NULL
            WHERE id = $id AND (($restore = 0 AND state = 'planned') OR ($restore = 1 AND state IN ('completed', 'review')))
                AND EXISTS (SELECT 1 FROM library_folder f WHERE f.root_id = op.source_root AND f.path = op.source_base
                    AND (f.managed = 1 OR ($restore = 1 AND op.deletion_kind IS NOT NULL AND f.allow_deletion = 1)))
                AND EXISTS (SELECT 1 FROM library_folder f WHERE f.root_id = op.target_root AND f.path = op.target_base
                    AND (f.managed = 1 OR ($restore = 1 AND op.deletion_kind IS NOT NULL AND f.allow_deletion = 1)))
                AND NOT EXISTS (SELECT 1 FROM library_root r WHERE r.id IN (op.source_root, op.target_root) AND r.state IN ('queued', 'scanning'))
                AND ($restore = 1 OR op.quarantine_keep_file IS NULL OR NOT EXISTS (
                    SELECT 1 FROM publication_release_source used WHERE used.content_id = op.content_id))
                AND ($restore = 1 OR op.quarantine_keep_root IS NULL OR EXISTS (
                    SELECT 1 FROM library_folder f JOIN library_root r ON r.id = f.root_id
                    WHERE f.root_id = op.quarantine_keep_root AND f.path = op.quarantine_keep_base AND r.state = 'complete'))
                AND ($restore = 1 OR op.intake_transfer = 0 AND (
                    op.source_root = op.target_root OR EXISTS (
                        SELECT 1 FROM library_folder f WHERE f.root_id = op.source_root AND f.kind <> 'import'))
                    OR op.intake_transfer = 1 AND EXISTS (
            """ + " " + IntakeTransferCandidates + """

                        AND f.root_id = op.source_root AND target.root_id = op.target_root
                        AND f.id = op.file_id AND f.content_id = op.content_id AND f.series_key = op.series_key));
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$next", restore ? "restoring" : "applying");
        command.Parameters.AddWithValue("$restore", restore);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        return command.ExecuteNonQuery() == 1;
    }

    public void ReviewFileOperation(Guid id, string message)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "UPDATE file_operation SET state = 'review', message = $message, updated_at = $now WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$message", message);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.ExecuteNonQuery();
    }

    private CoverSource? CacheManagedCovers(FileOperation operation, bool restore, DateTimeOffset modified,
        SqliteConnection database, SqliteTransaction transaction)
    {
        var id = restore ? operation.SourceRoot : operation.TargetRoot;
        var root = restore ? operation.SourceBase : operation.TargetBase;
        var path = restore ? operation.SourcePath : operation.TargetPath;
        var cache = new CoverCache(database, transaction);
        var directory = path[..Math.Max(0, path.LastIndexOf('/'))];
        if (ArchivePages.Supports(Path.GetExtension(path)[1..].ToLowerInvariant()) &&
            cache.FindArchive(operation.Sha256, path, operation.Size, modified) is null &&
            CoverArt.InspectArchiveCover(cache, root, path, operation.Size, modified, null, true, CancellationToken.None)?.Cover is { } archive)
        {
            cache.RememberArchive(operation.Sha256, archive);
        }

        return HasOtherSeriesInFolder(database, transaction, id, path, operation.SeriesKey)
            ? null : CoverArt.FindSidecars(root, directory, cache).FirstOrDefault();
    }

    private static void RefreshManagedArchiveCover(SqliteConnection database, SqliteTransaction transaction, Guid root, string series)
    {
        if (FindManagedArchiveCover(database, transaction, root, series) is { } cover)
            UpsertManagedCover(database, transaction, root, series, cover);
    }

    private static CoverSource? FindManagedArchiveCover(SqliteConnection database, SqliteTransaction transaction, Guid root, string series)
    {
        using var query = database.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = RankedArchiveCoverQuery + """
            WHERE f.root_id = $root AND f.series_key = $series AND NOT EXISTS (
                SELECT 1 FROM library_series_cover x WHERE x.root_id = $root AND x.series_key = $series AND x.archive_entry IS NULL)
            """;
        query.Parameters.AddWithValue("$root", root);
        query.Parameters.AddWithValue("$series", series);
        return ReadRankedArchiveCover(query);
    }

    private static string RankedArchiveCoverQuery => $$"""
        SELECT f.relative_path, f.size, f.modified_at, f.series_title, a.entry, a.image_sha,
            f.volume_hint, f.chapter_hint, c.manual_volume, {{ArchiveCoverHints("c.id")}}
        FROM library_file f INDEXED BY library_file_series_lookup JOIN library_content c ON c.id = f.content_id
        JOIN artwork.archive_cover a ON a.archive_sha = c.sha256
        JOIN artwork.image i ON i.sha256 = a.image_sha
        """ + " ";

    private static CoverSource? ReadRankedArchiveCover(SqliteCommand query)
    {
        query.CommandText += " ORDER BY f.relative_path;";
        var covers = new List<(CoverSource, ArchiveCoverOrder)>();
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            var path = rows.GetString(0);
            covers.Add((new(path, rows.GetInt64(1), rows.GetDateTimeOffset(2), rows.GetString(4), rows.GetFieldValue<byte[]>(5)),
                ReadArchiveCoverOrder(rows, 6, path, ReadText(rows, 3))));
        }
        return ArchiveCoverOrder.First(covers);
    }

    private static void UpsertManagedCover(SqliteConnection database, SqliteTransaction transaction, Guid root, string series, CoverSource cover)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO library_series_cover(root_id, series_key, relative_path, size, modified_at, archive_entry, sha256)
            VALUES($root, $series, $path, $size, $modified, $entry, $hash)
            ON CONFLICT(root_id, series_key) DO UPDATE SET relative_path = excluded.relative_path, size = excluded.size,
                modified_at = excluded.modified_at, archive_entry = excluded.archive_entry, sha256 = excluded.sha256
            WHERE library_series_cover.archive_entry IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", series);
        command.Parameters.AddWithValue("$path", cover.RelativePath);
        command.Parameters.AddWithValue("$size", cover.Size);
        command.Parameters.AddWithValue("$modified", cover.ModifiedAt);
        command.Parameters.AddWithValue("$entry", (object?)cover.ArchiveEntry ?? DBNull.Value);
        command.Parameters.AddWithValue("$hash", cover.Sha256);
        command.ExecuteNonQuery();
    }

    public void FinishFileOperation(FileOperation operation, bool restore, DateTimeOffset modified, bool retainTarget)
    {
        var root = restore ? operation.SourceRoot : operation.TargetRoot;
        var path = restore ? operation.SourcePath : operation.TargetPath;
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        var publishToCatalog = operation.DeletionKind != "cover" &&
            (restore || operation.QuarantineKeepFile is null && operation.DeletionKind is null);
        var sidecar = publishToCatalog || restore && operation.DeletionKind == "cover"
            ? CacheManagedCovers(operation, restore, modified, database, transaction) : null;
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", operation.Id);
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$file", operation.FileId);
        command.Parameters.AddWithValue("$content", operation.ContentId);
        command.Parameters.AddWithValue("$sourceRoot", operation.SourceRoot);
        command.Parameters.AddWithValue("$targetRoot", operation.TargetRoot);
        command.Parameters.AddWithValue("$modified", modified);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.Parameters.AddWithValue("$state", restore ? "restored" : "completed");
        command.Parameters.AddWithValue("$message", retainTarget ? "The destination was retained for inspection." : DBNull.Value);
        command.Parameters.AddWithValue("$targetPath", operation.TargetPath);
        command.Parameters.AddWithValue("$sourcePath", operation.SourcePath);
        if (publishToCatalog)
        {
            command.CommandText = """
                DELETE FROM library_file WHERE root_id = $root AND relative_path = $path AND id <> $file;
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                UPDATE library_file SET root_id = $root, relative_path = $path, modified_at = $modified,
                    scan_stamp = NULL, scan_chapters = NULL, scan_chapter_source = NULL
                WHERE id = $file AND content_id = $content;
                """;
            if (command.ExecuteNonQuery() == 0)
            {
                AddSeriesParameters(command, operation);
                command.Parameters.AddWithValue("$extension", Path.GetExtension(path)[1..].ToLowerInvariant());
                command.Parameters.AddWithValue("$size", operation.Size);
                command.CommandText = """
                    INSERT INTO library_file(id, root_id, relative_path, extension, size, modified_at, content_id, series_key, series_title, volume_hint, chapter_hint)
                    VALUES(CASE WHEN EXISTS(SELECT 1 FROM library_file WHERE id = $file) THEN lower(hex(randomblob(16))) ELSE $file END,
                        $root, $path, $extension, $size, $modified, $content, $series, $title, $volume, $chapter);
                    """;
                command.ExecuteNonQuery();
            }
        }
        if (restore ? !retainTarget : true)
        {
            command.CommandText = restore
                ? "DELETE FROM library_file WHERE root_id = $targetRoot AND relative_path = $targetPath AND content_id = $content;"
                : "DELETE FROM library_file WHERE root_id = $sourceRoot AND relative_path = $sourcePath AND content_id = $content;";
            command.ExecuteNonQuery();
        }
        command.CommandText = """
            UPDATE library_root SET file_count = (SELECT COUNT(*) FROM library_file WHERE root_id = library_root.id)
                WHERE id IN ($sourceRoot, $targetRoot);
            DELETE FROM library_series_cover
                WHERE root_id IN ($sourceRoot, $targetRoot) AND archive_entry IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = library_series_cover.root_id
                    AND f.relative_path = library_series_cover.relative_path);
            UPDATE file_operation SET state = $state, message = $message, updated_at = $now WHERE id = $id;
            """;
        command.ExecuteNonQuery();
        if (!restore && operation.DeletionKind is not null)
            CleanDeletedArtwork(database, transaction, operation);
        if (sidecar is not null) UpsertManagedCover(database, transaction, root, operation.SeriesKey, sidecar);
        if (!restore && operation.TrashRetentionDays is { } days)
        {
            var now = DateTimeOffset.UtcNow;
            command.Parameters.AddWithValue("$added", now);
            command.Parameters.AddWithValue("$expires", days == 0 ? DBNull.Value : now.AddDays(days));
            command.CommandText = "INSERT INTO managed_trash_entry(operation_id, added_at, expires_at) VALUES ($id, $added, $expires);";
            command.ExecuteNonQuery();
        }
        RefreshManagedArchiveCover(database, transaction, operation.SourceRoot, operation.SeriesKey);
        if (operation.SourceRoot != operation.TargetRoot)
        {
            RefreshManagedArchiveCover(database, transaction, operation.TargetRoot, operation.SeriesKey);
        }
        if (publishToCatalog) RecordLibraryAdditions(command, "f.root_id = $root AND f.relative_path = $path AND f.content_id = $content");
        CommitCoverChanges(transaction);
    }

    private static FileOperation ReadOperation(SqliteDataReader rows) => new(rows.GetGuid(0), rows.GetString(1), rows.GetGuid(2),
        rows.GetGuid(3), rows.GetString(4), rows.GetString(5), rows.GetString(6), rows.GetString(7), rows.GetString(8), rows.GetString(9),
        rows.GetInt64(10), rows.GetFieldValue<byte[]>(11), rows.GetString(12), ReadText(rows, 13), ReadText(rows, 14),
        ReadText(rows, 15), ReadText(rows, 16), JsonSerializer.Deserialize<FileOperationCover[]>(rows.GetString(17)) ?? [],
        ReadText(rows, 18), ReadText(rows, 19), rows.GetBoolean(20),
        rows.IsDBNull(21) ? null : rows.GetGuid(21), ReadText(rows, 22), ReadInt(rows, 23), ReadText(rows, 24));

    private static void AddSeriesParameters(SqliteCommand command, FileOperation operation)
    {
        command.Parameters.AddWithValue("$series", operation.SeriesKey);
        command.Parameters.AddWithValue("$title", (object?)operation.SeriesTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("$volume", (object?)operation.Volume ?? DBNull.Value);
        command.Parameters.AddWithValue("$chapter", (object?)operation.Chapter ?? DBNull.Value);
    }
}
