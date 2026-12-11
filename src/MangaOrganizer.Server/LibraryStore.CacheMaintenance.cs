namespace MangaOrganizer.Server;

internal sealed record CacheMaintenanceResult(long Images, long ImageBytes, int ExpiredProviderEntries);

internal sealed partial class LibraryStore
{
    public CacheMaintenanceResult? MaintainCaches()
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM library_root WHERE state IN ('queued', 'scanning', 'paused'))
                OR EXISTS(SELECT 1 FROM file_operation WHERE state IN ('applying', 'restoring', 'review'));
            """;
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
            """;
        command.ExecuteNonQuery();

        const string orphan = """
            NOT EXISTS(SELECT 1 FROM artwork.archive_cover c WHERE c.image_sha = image.sha256)
            AND NOT EXISTS(SELECT 1 FROM artwork.folder_cover c WHERE c.image_sha = image.sha256)
            AND NOT EXISTS(SELECT 1 FROM library_series_cover c WHERE c.sha256 = image.sha256)
            """;
        command.CommandText = "SELECT COUNT(*), COALESCE(SUM(length(data)), 0) FROM artwork.image AS image WHERE " + orphan;
        long images, bytes;
        using (var rows = command.ExecuteReader())
        {
            rows.Read();
            images = rows.GetInt64(0);
            bytes = rows.GetInt64(1);
        }

        command.CommandText = "DELETE FROM artwork.image AS image WHERE " + orphan;
        command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM provider_metadata_cache WHERE fetched_at <= $cutoff;";
        command.Parameters.AddWithValue("$cutoff", (DateTimeOffset.UtcNow - ProviderMetadataFreshness).ToUnixTimeMilliseconds());
        var expired = command.ExecuteNonQuery();
        transaction.Commit();
        command.Transaction = null;
        command.CommandText = "PRAGMA artwork.incremental_vacuum;";
        command.ExecuteNonQuery();
        return new(images, bytes, expired);
    }
}
