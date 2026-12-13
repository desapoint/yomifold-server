using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record DeletionAsset(string? FileId, string? ContentId, string RelativePath, long Size, byte[]? Hash,
    string SeriesKey, string? Title, string? Volume, string? Chapter);
internal sealed record DeletionExclusion(string Path, string Reason);
internal sealed record DeletionSelection(string RootPath, DeletionAsset[] Media, DeletionAsset[] Covers, DeletionExclusion[]? Exclusions = null,
    string[]? Series = null);

internal sealed partial class LibraryStore
{
    public DeletionSelection ReadDeletionSelection(Guid root, string scope, string[] ids)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        return ReadDeletionSelection(database, transaction, root, scope, ids);
    }

    private static string? ReadDeletionRoot(SqliteCommand command, string scope)
    {
        command.CommandText = """
            SELECT f.path FROM library_folder f JOIN library_root r ON r.id = f.root_id
            WHERE f.root_id = $root AND f.allow_deletion = 1
                AND (f.kind = 'both' OR f.kind = $kind)
                AND r.state NOT IN ('queued', 'scanning', 'unavailable')
                AND NOT EXISTS(SELECT 1 FROM file_operation op
                    WHERE op.state IN ('applying', 'restoring')
                        AND $root IN (op.source_root, op.target_root, op.quarantine_keep_root));
            """;
        command.Parameters.AddWithValue("$kind", scope.StartsWith("library-", StringComparison.Ordinal) ? "library" : "import");
        return command.ExecuteScalar() as string;
    }

    private static DeletionSelection ReadDeletionSelection(SqliteConnection database, SqliteTransaction transaction,
        Guid root, string scope, string[] ids)
    {
        var library = scope.StartsWith("library-", StringComparison.Ordinal);
        using var command = library ? GroupCommand(database, transaction, root, ids[0], published: true) : database.CreateCommand();
        command.Transaction = transaction;
        if (!library) command.Parameters.AddWithValue("$root", root);
        if (ReadDeletionRoot(command, scope) is not { } path)
            throw new FileOperationException("Enable reviewed deletion for this folder and wait for any scan or file operation to finish.");
        if (library && !GroupExists(command, published: true))
            throw new FileOperationException("This series is no longer in the library.");
        if (scope is "library-volumes" or "library-chapters")
            return ReadCoverageDeletion(command, root, path, scope == "library-volumes", ids[1..]);

        var titles = new List<string>();
        if (scope == "library-series")
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                using var series = GroupCommand(database, transaction, root, id, published: true);
                if (ReadPublishedGroupTitle(series) is not { } detectedTitle)
                    throw new FileOperationException("A selected series is no longer in the library. Refresh the selection.");
                if (keys.Contains(id)) continue;
                keys.UnionWith(ReadSeriesGroup(series));
                titles.Add(ReadMetadata(series)?.Title ?? detectedTitle);
            }
            command.Parameters["$seriesKeys"].Value = JsonSerializer.Serialize(keys.Order(StringComparer.Ordinal));
        }

        command.Parameters.AddWithValue("$selected", JsonSerializer.Serialize(ids));
        var filter = scope switch
        {
            "library-series" => GroupSeriesKeys,
            "import-series" => "f.series_key IN (SELECT value FROM json_each($selected))",
            _ => "f.id IN (SELECT value FROM json_each($selected))"
        };
        command.CommandText = $$"""
            SELECT f.id, f.content_id, f.relative_path, f.size, c.sha256, f.series_key, f.series_title, f.volume_hint, f.chapter_hint, f.extension,
                {{PublicationReleaseReference("f.content_id")}}
            FROM library_file f LEFT JOIN library_content c ON c.id = f.content_id
            WHERE f.root_id = $root AND {{filter}} ORDER BY f.relative_path;
            """;
        var files = new List<DeletionAsset>();
        var loose = new List<DeletionExclusion>();
        var layoutSources = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                if (rows.GetString(9) == LooseImagePages.Format)
                    loose.Add(new(rows.GetString(2), "Loose image folders are read-only."));
                else
                    files.Add(new(rows.GetString(0), ReadText(rows, 1), rows.GetString(2), rows.GetInt64(3),
                        rows.IsDBNull(4) ? null : rows.GetFieldValue<byte[]>(4), rows.GetString(5), ReadText(rows, 6), ReadText(rows, 7), ReadText(rows, 8)));
                if (rows.GetBoolean(10)) layoutSources.Add(rows.GetString(2));
            }
        if (loose.Count > 0 && !library)
            throw new FileOperationException("Loose image folders are read-only. Deselect them to review deletion.");
        var seriesKeys = files.Select(file => file.SeriesKey).ToHashSet(StringComparer.Ordinal);
        if (files.Count == 0 && loose.Count == 0 || !library && files.Any(file => file.ContentId is null || file.Hash is null) ||
            scope == "import-series" && !seriesKeys.SetEquals(ids) || scope == "import-files" && files.Count != ids.Length)
            throw new FileOperationException("The selection changed or contains unverified files. Refresh the inventory and try again.");
        var protectedSources = layoutSources.Select(path => new DeletionExclusion(path, LayoutSourceDeletionReason)).ToArray();
        files.RemoveAll(file => layoutSources.Contains(file.RelativePath));
        if (scope == "import-files") return new(path, files.ToArray(), [], protectedSources.Length > 0 ? protectedSources : null);

        command.Parameters.AddWithValue("$groups", JsonSerializer.Serialize(seriesKeys));
        command.CommandText = """
            SELECT relative_path, series_key, image_sha FROM artwork.folder_cover
            WHERE root_id = $root AND series_key IN (SELECT value FROM json_each($groups))
            UNION
            SELECT relative_path, series_key, sha256 FROM library_series_cover
            WHERE root_id = $root AND archive_entry IS NULL AND series_key IN (SELECT value FROM json_each($groups))
            ORDER BY relative_path;
            """;
        var covers = new List<DeletionAsset>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) covers.Add(new(null, null, rows.GetString(0), 0, rows.GetFieldValue<byte[]>(2),
                rows.GetString(1), null, null, null));
        var exclusions = files.Where(file => file.ContentId is null || file.Hash is null)
            .Select(file => new DeletionExclusion(file.RelativePath, "The file has not been verified by a scan."))
            .Concat(loose).Concat(protectedSources).ToArray();
        return new(path, files.Where(file => file.ContentId is not null && file.Hash is not null).ToArray(), covers.ToArray(),
            exclusions.Length == 0 ? null : exclusions, titles.Count == 0 ? null : titles.ToArray());
    }

    private const string LayoutSourceDeletionReason = "This file is assigned to a saved release layout.";

    private static DeletionSelection ReadCoverageDeletion(SqliteCommand command, Guid root, string path, bool volumes, string[] ids)
    {
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$selected", JsonSerializer.Serialize(ids));
        command.Parameters.AddWithValue("$byVolume", volumes);
        command.CommandText = "WITH covered AS (" + ScopedGroupCoverage(true) + "), verified AS (" + VerifiedChapterLabels + $$"""
        ), scoped AS MATERIALIZED (
            SELECT f.*, c.sha256, c.manual_volume FROM library_file_numbered f JOIN library_content c ON c.id = f.content_id
            WHERE f.root_id = $root AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}}
        ), targets AS (SELECT value AS key FROM json_each($selected)),
        whole_volumes AS (
            {{GroupVolumeArchives}}
            UNION SELECT manual_volume AS volume, content_id FROM scoped WHERE manual_volume IS NOT NULL
        ), reviewed_volumes AS (
            SELECT release.content_id, manifest.volume FROM edition_volume_release release
            JOIN edition_volume_manifest manifest ON manifest.id = release.manifest_id
            WHERE manifest.work_key IN ({{GroupWorkKeys}})
        ), file_volumes AS (
            SELECT content_id, volume FROM covered
            UNION SELECT content_id, volume FROM whole_volumes
            UNION SELECT content_id, volume FROM reviewed_volumes
            UNION
            SELECT f.content_id, f.volume_hint FROM scoped f
            WHERE f.volume_hint IS NOT NULL AND f.manual_volume IS NULL
                AND NOT EXISTS(SELECT 1 FROM covered c WHERE c.content_id = f.content_id)
        ), volume_chapters AS (
            SELECT volume, chapter FROM covered WHERE volume <> ''
            UNION SELECT volume, chapter FROM verified
        ), file_chapters AS (
            SELECT content_id, volume, chapter FROM covered
            UNION
            SELECT whole.content_id, chapters.volume, chapters.chapter
            FROM whole_volumes whole JOIN volume_chapters chapters USING(volume)
        ), selected_releases AS (
            SELECT v.content_id, target.key FROM file_volumes v JOIN targets target ON target.key = v.volume
            WHERE $byVolume AND EXISTS(SELECT 1 FROM scoped f WHERE f.content_id = v.content_id)
            UNION
            SELECT c.content_id, target.key FROM file_chapters c JOIN targets target ON target.key = c.volume || ':' || c.chapter
            WHERE NOT $byVolume AND EXISTS(SELECT 1 FROM scoped f WHERE f.content_id = c.content_id)
        ), matched AS (
            SELECT f.*,
                CASE
                WHEN {{PublicationReleaseReference("f.content_id")}}
                    THEN '{{LayoutSourceDeletionReason}}'
                WHEN f.extension = 'images' THEN 'Loose image folders are read-only.'
                WHEN $byVolume AND EXISTS(SELECT 1 FROM file_volumes v WHERE v.content_id = f.content_id
                    AND v.volume NOT IN (SELECT key FROM targets))
                    THEN 'The file also covers unselected or unassigned volumes.'
                WHEN NOT $byVolume AND EXISTS(
                    SELECT 1 FROM whole_volumes whole WHERE whole.content_id = f.content_id
                        AND NOT EXISTS(SELECT 1 FROM covered chapter WHERE chapter.content_id = whole.content_id
                            AND chapter.volume = whole.volume)
                        AND NOT EXISTS (
                            SELECT 1 FROM edition_volume_manifest manifest
                            JOIN edition_volume_release release ON release.manifest_id = manifest.id
                            WHERE release.content_id = whole.content_id AND manifest.volume = whole.volume
                                AND manifest.work_key IN ({{GroupWorkKeys}})
                        )
                ) THEN 'The chapter list for this archive is unverified. Select its volume instead.'
                WHEN NOT $byVolume AND EXISTS(SELECT 1 FROM file_chapters c WHERE c.content_id = f.content_id
                    AND c.volume || ':' || c.chapter NOT IN (SELECT key FROM targets))
                    THEN 'The file also covers unselected chapters.'
                WHEN NOT $byVolume AND EXISTS(
                    SELECT 1 FROM reviewed_volumes v WHERE v.content_id = f.content_id
                        AND NOT EXISTS(SELECT 1 FROM file_chapters c WHERE c.content_id = v.content_id AND c.volume = v.volume)
                ) THEN 'The file is also linked to a volume with unknown chapter coverage.'
                WHEN NOT $byVolume AND (
                    EXISTS (SELECT 1 FROM whole_volumes whole WHERE whole.content_id = f.content_id)
                    OR (SELECT COUNT(*) FROM file_chapters c WHERE c.content_id = f.content_id) > 1
                ) THEN 'These chapters share an archive. Use the volume or series removal preview to review the whole archive.'
                END AS exclusion
            FROM scoped f WHERE EXISTS(SELECT 1 FROM selected_releases release WHERE release.content_id = f.content_id)
        )
        SELECT id, content_id, relative_path, size, sha256, series_key, series_title, volume_hint, chapter_hint, exclusion
        FROM matched
        UNION ALL
        SELECT NULL, NULL,
            CASE WHEN $byVolume THEN 'Volume ' || target.key
                ELSE 'Chapter ' || substr(target.key, instr(target.key, ':') + 1)
                    || CASE WHEN instr(target.key, ':') > 1
                        THEN ' (volume ' || substr(target.key, 1, instr(target.key, ':') - 1) || ')' ELSE '' END
            END, 0, NULL, NULL, NULL, NULL, NULL, 'No indexed file covers this entry.'
        FROM targets target WHERE NOT EXISTS(SELECT 1 FROM selected_releases release WHERE release.key = target.key)
        ORDER BY relative_path;
        """;
        var files = new List<DeletionAsset>();
        var exclusions = new List<DeletionExclusion>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (ReadText(rows, 9) is { } reason) exclusions.Add(new(rows.GetString(2), reason));
            else files.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3),
                rows.GetFieldValue<byte[]>(4), rows.GetString(5), ReadText(rows, 6), ReadText(rows, 7), ReadText(rows, 8)));
        }
        return new(path, files.ToArray(), [], exclusions.Count == 0 ? null : exclusions.ToArray());
    }

    private static bool GroupHasActiveDeletion(SqliteCommand command)
    {
        command.CommandText = """
            SELECT 1 FROM library_file f JOIN file_operation op ON op.content_id = f.content_id
            WHERE f.root_id = $root AND
            """ + " " + GroupSeriesKeys + """
                AND op.deletion_kind IS NOT NULL AND op.state IN ('applying', 'restoring') LIMIT 1;
            """;
        return command.ExecuteScalar() is not null;
    }

    public FileOperation[] BeginDeletion(Guid root, string scope, string[] ids, DeletionSelection selection, FileOperation[] operations)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        var current = ReadDeletionSelection(database, transaction, root, scope, ids);
        if (current.RootPath != selection.RootPath ||
            JsonSerializer.Serialize(current.Media) != JsonSerializer.Serialize(selection.Media) ||
            selection.Covers.Any(cover => !current.Covers.Any(item => item.RelativePath == cover.RelativePath &&
                item.SeriesKey == cover.SeriesKey && item.Hash!.AsSpan().SequenceEqual(cover.Hash))))
            throw new FileOperationException("The selection changed after preview. Review it again.");
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        var prepared = new List<FileOperation>(operations.Length);
        foreach (var item in operations)
        {
            var operation = item;
            if (operation.DeletionKind == "cover")
            {
                command.Parameters.Clear();
                command.CommandText = """
                    INSERT INTO library_content(sha256) VALUES ($hash)
                    ON CONFLICT(sha256) DO UPDATE SET sha256 = excluded.sha256 RETURNING id;
                    """;
                command.Parameters.AddWithValue("$hash", operation.Sha256);
                operation = operation with { ContentId = (string)command.ExecuteScalar()! };
            }
            WriteFileOperation(command, operation);
            prepared.Add(operation);
        }
        transaction.Commit();
        return prepared.ToArray();
    }

    public bool IsDeletionFileCurrent(FileOperation operation)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
                JOIN library_root r ON r.id = f.root_id WHERE f.root_id = $root AND f.id = $file
                AND f.relative_path = $path AND f.series_key = $series AND f.content_id = $content
                AND folder.path = $base AND folder.allow_deletion AND r.state NOT IN ('queued', 'scanning', 'unavailable')) AND NOT
            """ + " " + PublicationReleaseReference("$content") + ";";
        command.Parameters.AddWithValue("$root", operation.SourceRoot);
        command.Parameters.AddWithValue("$base", operation.SourceBase);
        command.Parameters.AddWithValue("$file", operation.FileId);
        command.Parameters.AddWithValue("$path", operation.SourcePath);
        command.Parameters.AddWithValue("$series", operation.SeriesKey);
        command.Parameters.AddWithValue("$content", operation.ContentId);
        return (long)command.ExecuteScalar()! != 0;
    }

    private static void CleanDeletedArtwork(SqliteConnection database, SqliteTransaction transaction, FileOperation operation)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", operation.SourceRoot);
        command.Parameters.AddWithValue("$series", operation.SeriesKey);
        command.Parameters.AddWithValue("$path", operation.SourcePath);
        command.Parameters.AddWithValue("$hash", operation.Sha256);
        command.Parameters.AddWithValue("$content", operation.ContentId);
        command.Parameters.AddWithValue("$cover", operation.DeletionKind == "cover");
        command.Parameters.AddWithValue("$seriesDeletion", operation.DeletionKind == "series");
        command.CommandText = """
            DELETE FROM artwork.folder_cover WHERE $cover AND root_id = $root AND relative_path = $path;
            DELETE FROM library_sidecar_stamp WHERE $cover AND root_id = $root AND relative_path = $path;
            DELETE FROM library_series_cover WHERE $cover AND root_id = $root AND relative_path = $path;
            DELETE FROM library_series_cover WHERE root_id = $root AND series_key = $series AND NOT EXISTS (
                SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.series_key = $series);

            DELETE FROM series_cover_preference AS preference WHERE $seriesDeletion
                AND (preference.series_id IN (SELECT metadata_id FROM content_metadata WHERE content_id = $content)
                    OR preference.series_id IN (SELECT metadata_id FROM series_metadata_binding WHERE root_id = $root AND series_key = $series))
                AND NOT EXISTS (
                    SELECT 1 FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
                    LEFT JOIN content_metadata cm ON cm.content_id = f.content_id
                    LEFT JOIN series_metadata_binding binding ON binding.root_id = f.root_id AND binding.series_key = f.series_key
                    WHERE preference.series_id IN (cm.metadata_id, binding.metadata_id));
            DELETE FROM metadata_suggestion WHERE $seriesDeletion AND series_key = $series
                AND NOT EXISTS(SELECT 1 FROM library_file f WHERE f.series_key = $series);
            DELETE FROM artwork.archive_cover WHERE archive_sha = $hash
                AND NOT EXISTS(SELECT 1 FROM library_file f WHERE f.content_id = $content);
            DELETE FROM artwork.archive_without_pages WHERE archive_sha = $hash
                AND NOT EXISTS(SELECT 1 FROM library_file f WHERE f.content_id = $content);
            DELETE FROM artwork.image WHERE sha256 NOT IN (
                SELECT image_sha FROM artwork.archive_cover
                UNION SELECT image_sha FROM artwork.folder_cover
                UNION SELECT sha256 FROM library_series_cover);
            PRAGMA artwork.incremental_vacuum(128);
            """;
        command.ExecuteNonQuery();
    }
}
