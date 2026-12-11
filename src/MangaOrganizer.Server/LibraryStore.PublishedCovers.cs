using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    internal static void BackfillPublishedCovers(SqliteConnection database, SqliteTransaction transaction)
    {
        // Some legacy backups contain only the catalog. Its saved scan covers can still be used in that case.
        var directory = Path.GetDirectoryName(database.DataSource)!;
        if (File.Exists(Path.Combine(directory, "cover-cache.sqlite"))) CoverCache.Attach(database, directory);
        RefreshPublishedCovers(transaction);
    }

    private static void CommitCoverChanges(SqliteTransaction transaction)
    {
        RefreshPublishedCovers(transaction);
        transaction.Commit();
    }

    private static void RefreshPublishedCovers(SqliteTransaction transaction)
    {
        var database = transaction.Connection!;
        using var changes = database.CreateCommand();
        changes.Transaction = transaction;
        changes.CommandText = """
            SELECT root_id, series_key FROM published_cover_dirty
            UNION
            SELECT peer.root_id, peer.series_key FROM published_cover_dirty dirty
            JOIN published_series_cover old USING(root_id, series_key)
            JOIN published_series_cover peer ON peer.root_id = old.root_id AND peer.canonical_key = old.canonical_key;
            """;
        var dirtyGroups = new List<(string Root, string Key)>();
        using (var rows = changes.ExecuteReader())
            while (rows.Read()) dirtyGroups.Add((rows.GetString(0), rows.GetString(1)));
        if (dirtyGroups.Count == 0) return;

        bool? hasArtwork = null;
        using var save = database.CreateCommand();
        save.Transaction = transaction;
        save.CommandText = """
            INSERT INTO published_series_cover(root_id, series_key, canonical_key, metadata_id, relative_path, size, modified_at, archive_entry, sha256)
            SELECT $root, value, $series, $metadata, CASE WHEN value = $series THEN $path END,
                CASE WHEN value = $series THEN $size END, CASE WHEN value = $series THEN $modified END,
                CASE WHEN value = $series THEN $entry END, CASE WHEN value = $series THEN $sha256 END
            FROM json_each($seriesKeys) WHERE 1
            ON CONFLICT(root_id, series_key) DO UPDATE SET canonical_key = excluded.canonical_key, metadata_id = excluded.metadata_id,
                relative_path = excluded.relative_path, size = excluded.size, modified_at = excluded.modified_at,
                archive_entry = excluded.archive_entry, sha256 = excluded.sha256;
            """;
        var updated = new HashSet<(string Root, string Key)>();
        foreach (var (root, key) in dirtyGroups)
        {
            if (updated.Contains((root, key))) continue;
            using var group = database.CreateCommand();
            group.Transaction = transaction;
            group.Parameters.AddWithValue("$root", root);
            BindSeriesGroup(group, key, published: true);
            var keys = ReadSeriesGroup(group);
            foreach (var member in keys) updated.Add((root, member));

            if (!GroupExists(group, published: true))
            {
                group.CommandText = "DELETE FROM published_series_cover WHERE root_id = $root AND series_key = $series;";
                group.ExecuteNonQuery();
                continue;
            }

            group.CommandText = "SELECT " + MetadataIdForGroup;
            var metadataId = group.ExecuteScalar();
            var linked = keys.Length > 1;
            if (linked && hasArtwork is null)
            {
                changes.CommandText = "SELECT 1 FROM pragma_table_list WHERE schema = 'artwork' AND name = 'archive_cover';";
                hasArtwork = changes.ExecuteScalar() is not null;
            }
            var cover = SelectPublishedCover(group, linked, hasArtwork == true);
            save.Parameters.Clear();
            save.Parameters.AddWithValue("$root", root);
            save.Parameters.AddWithValue("$series", keys[0]);
            save.Parameters.AddWithValue("$seriesKeys", group.Parameters["$seriesKeys"].Value!);
            save.Parameters.AddWithValue("$metadata", metadataId ?? DBNull.Value);
            save.Parameters.AddWithValue("$path", (object?)cover?.RelativePath ?? DBNull.Value);
            save.Parameters.AddWithValue("$size", (object?)cover?.Size ?? DBNull.Value);
            save.Parameters.AddWithValue("$modified", (object?)cover?.ModifiedAt ?? DBNull.Value);
            save.Parameters.AddWithValue("$entry", (object?)cover?.ArchiveEntry ?? DBNull.Value);
            save.Parameters.AddWithValue("$sha256", (object?)cover?.Sha256 ?? DBNull.Value);
            save.ExecuteNonQuery();
        }

        changes.CommandText = "DELETE FROM published_cover_dirty;";
        changes.ExecuteNonQuery();
    }

    private static CoverSource? SelectPublishedCover(SqliteCommand command, bool linked, bool hasArtwork)
    {
        command.CommandText = """
            SELECT relative_path, size, modified_at, archive_entry, sha256 FROM library_series_cover f
            WHERE root_id = $root AND
            """ + " " + (linked ? GroupSeriesKeys + " AND archive_entry IS NULL" : "series_key = $series") +
            " ORDER BY series_key LIMIT 1;";
        using (var row = command.ExecuteReader())
            if (row.Read()) return ReadCoverSource(row);
        if (!linked) return null;

        command.CommandText = hasArtwork
            ? RankedArchiveCoverQuery + " WHERE f.root_id = $root AND " + GroupSeriesKeys + SeriesVisibility(true)
            : $$"""
                SELECT f.relative_path, f.size, f.modified_at, f.series_title, a.archive_entry, a.sha256,
                    f.volume_hint, f.chapter_hint, c.manual_volume, {{ArchiveCoverHints("c.id")}}
                FROM library_file f INDEXED BY library_file_series_lookup JOIN library_content c ON c.id = f.content_id
                JOIN library_series_cover a ON a.root_id = f.root_id AND a.series_key = f.series_key
                    AND a.relative_path = f.relative_path AND a.archive_entry IS NOT NULL
                WHERE f.root_id = $root AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}}
                """;
        return ReadRankedArchiveCover(command);
    }

    private static CoverSource? ReadAutomaticSeriesCover(SqliteCommand command, bool published = true) =>
        ReadSavedCover(command, published).Cover;

    private static (CoverSource? Cover, string? MetadataId, bool Published) ReadSavedCover(SqliteCommand command, bool published)
    {
        command.CommandText = published ? """
            SELECT winner.relative_path, winner.size, winner.modified_at, winner.archive_entry, winner.sha256, winner.metadata_id
            FROM published_series_cover member JOIN published_series_cover winner
                ON winner.root_id = member.root_id AND winner.series_key = member.canonical_key
            WHERE member.root_id = $root AND member.series_key = $series;
            """ : """
            SELECT relative_path, size, modified_at, archive_entry, sha256
            FROM library_series_cover WHERE root_id = $root AND series_key = $series;
            """;
        using var row = command.ExecuteReader();
        return row.Read() ? (ReadCoverSource(row), published ? ReadText(row, 5) : null, published) : (null, null, false);
    }

    private static CoverSource? ReadCoverSource(SqliteDataReader row) => row.IsDBNull(0) ? null :
        new(row.GetString(0), row.GetInt64(1), row.GetDateTimeOffset(2), ReadText(row, 3), row.GetFieldValue<byte[]>(4));
}
