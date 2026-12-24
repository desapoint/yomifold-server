using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record CacheMaintenanceResult(long Images, long ImageBytes, int ExpiredProviderEntries = 0,
    long ThumbnailBytes = 0);
internal sealed record CacheMaintenancePreview(long CacheBytes, CacheMaintenanceResult Eligible, bool CanMaintain);

internal sealed partial class LibraryStore
{
    private const string CacheMaintenanceBusy = """
        SELECT EXISTS(SELECT 1 FROM library_root WHERE state IN ('queued', 'scanning', 'paused'))
            OR EXISTS(SELECT 1 FROM file_operation WHERE state IN ('applying', 'restoring', 'review'));
        """;

    // A stale archive mapping does not protect its image unless another live reference uses it.
    private const string CacheMaintenanceCandidates = """
        WITH retained(sha256) AS MATERIALIZED (
            SELECT cover.image_sha
                FROM artwork.archive_cover cover
                JOIN library_content content ON content.sha256 = cover.archive_sha
                WHERE EXISTS(SELECT 1 FROM library_file file WHERE file.content_id = content.id)
            UNION
            SELECT image_sha FROM artwork.folder_cover
            UNION
            SELECT sha256 FROM library_series_cover
        )
        SELECT image.sha256 AS sha256, length(image.data) AS image_bytes,
            coalesce(length(image.thumbnail_data), 0) AS thumbnail_bytes
        FROM artwork.image image
        LEFT JOIN retained ON retained.sha256 = image.sha256
        WHERE retained.sha256 IS NULL
        """;

    public CacheMaintenancePreview PreviewCacheMaintenance()
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CacheMaintenanceBusy;
        var canMaintain = (long)command.ExecuteScalar()! == 0;
        command.CommandText = """
            SELECT pages.page_count * size.page_size
            FROM pragma_page_count('artwork') pages, pragma_page_size('artwork') size;
            """;
        var cacheBytes = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT COUNT(*), coalesce(SUM(image_bytes), 0), coalesce(SUM(thumbnail_bytes), 0) FROM (" +
            CacheMaintenanceCandidates + ");";
        return new(cacheBytes, ReadCacheMaintenanceTotals(command), canMaintain);
    }

    public CacheMaintenanceResult? MaintainCaches()
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CacheMaintenanceBusy;
        if ((long)command.ExecuteScalar()! != 0) return null;

        // Remove obsolete derived archive mappings only when no indexed file references that content.
        // Keep mappings for retained content and all folder/series covers, including offline roots.
        command.CommandText = """
            DELETE FROM artwork.archive_cover
                WHERE NOT EXISTS(SELECT 1 FROM library_content c JOIN library_file f ON f.content_id = c.id
                    WHERE c.sha256 = archive_cover.archive_sha);
            DELETE FROM artwork.archive_without_pages
                WHERE NOT EXISTS(SELECT 1 FROM library_content c JOIN library_file f ON f.content_id = c.id
                    WHERE c.sha256 = archive_without_pages.archive_sha);
            CREATE TEMP TABLE cache_maintenance_candidates (
                sha256 BLOB PRIMARY KEY, image_bytes INTEGER NOT NULL, thumbnail_bytes INTEGER NOT NULL
            ) WITHOUT ROWID;
            INSERT INTO temp.cache_maintenance_candidates(sha256, image_bytes, thumbnail_bytes)
            """ + "\n" + CacheMaintenanceCandidates + ";";
        command.ExecuteNonQuery();

        command.CommandText = """
            SELECT COUNT(*), coalesce(SUM(image_bytes), 0), coalesce(SUM(thumbnail_bytes), 0)
            FROM temp.cache_maintenance_candidates;
            """;
        var removed = ReadCacheMaintenanceTotals(command);

        command.CommandText = """
            DELETE FROM artwork.image
                WHERE sha256 IN (SELECT sha256 FROM temp.cache_maintenance_candidates);
            DROP TABLE temp.cache_maintenance_candidates;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        command.Transaction = null;
        command.CommandText = "PRAGMA artwork.incremental_vacuum;";
        command.ExecuteNonQuery();
        return removed;
    }

    private static CacheMaintenanceResult ReadCacheMaintenanceTotals(SqliteCommand command)
    {
        using var row = command.ExecuteReader();
        row.Read();
        return new(row.GetInt64(0), row.GetInt64(1), ThumbnailBytes: row.GetInt64(2));
    }
}
