using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record ReaderReleasePolicy(string? ReleaseId, string? Fallback = null, string[]? Priority = null)
{
    public bool IsValid() => (ReleaseId is null || ReleaseLayout.IsId(ReleaseId, 32)) &&
        Fallback is null or "strict" or "verified" or "priority" &&
        (Priority is null || Priority.Length <= 20 && Priority.All(id => ReleaseLayout.IsId(id, 32)) &&
            Priority.Distinct(StringComparer.Ordinal).Count() == Priority.Length);
}

internal sealed record ReaderReleaseResume(string Node, string MappingRevision, bool Completed);

internal sealed partial class LibraryStore
{
    public ReaderReleasePolicy? ReadReleasePolicy(Guid owner, Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is null) return null;
        command.Parameters.AddWithValue("$owner", owner);
        command.CommandText = """
            SELECT release.id, policy.fallback, policy.priority_order FROM reader_release_policy policy
            LEFT JOIN publication_release release ON release.id = policy.release_id AND
            """ + " " + ReleaseLayoutScope + """
                AND EXISTS (SELECT 1 FROM publication_release_page page
                    WHERE page.release_id = release.id AND page.node = '' AND NOT page.extra)
            WHERE policy.owner_id = $owner AND (policy.work_id = $workId OR policy.work_id IN (
                SELECT previous_id FROM catalog_work_redirect WHERE work_id = $workId))
            ORDER BY policy.work_id = $workId DESC, policy.work_id LIMIT 1;
            """;
        using var row = command.ExecuteReader();
        return row.Read() ? new(ReadText(row, 0), row.GetString(1), JsonSerializer.Deserialize<string[]>(row.GetString(2)))
            : new(null, "strict", []);
    }

    public bool SaveReleasePolicy(Guid owner, Guid root, string series, ReaderReleasePolicy change)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is null) return false;
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$preferredRelease", (object?)change.ReleaseId ?? DBNull.Value);
        command.Parameters.AddWithValue("$fallback", (object?)change.Fallback ?? DBNull.Value);
        command.Parameters.AddWithValue("$priority", change.Priority is null ? DBNull.Value : JsonSerializer.Serialize(change.Priority));
        command.CommandText = """
            WITH allowed AS (
                SELECT release.id FROM publication_release release WHERE
            """ + " " + ReleaseLayoutScope + """
                    AND EXISTS (SELECT 1 FROM publication_release_page page
                        WHERE page.release_id = release.id AND page.node = '' AND NOT page.extra)
            )
            INSERT INTO reader_release_policy(owner_id, work_id, release_id, fallback, priority_order)
            SELECT $owner, $workId, $preferredRelease, COALESCE($fallback, 'strict'), COALESCE($priority, '[]')
            WHERE ($preferredRelease IS NULL OR $preferredRelease IN (SELECT id FROM allowed))
                AND NOT EXISTS (SELECT 1 FROM json_each($priority) requested WHERE requested.value NOT IN (SELECT id FROM allowed))
            ON CONFLICT(owner_id, work_id) DO UPDATE SET release_id = excluded.release_id,
                fallback = COALESCE($fallback, reader_release_policy.fallback),
                priority_order = COALESCE($priority, reader_release_policy.priority_order);
            """;
        if (command.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }

    public ReaderReleaseResume? ReadReleaseResume(Guid owner, Guid root, string series, string release)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$release", release);
        command.CommandText = """
            SELECT progress.node, progress.mapping_revision, progress.completed FROM reader_mapped_progress progress
            WHERE progress.owner_id = $owner AND progress.root_id = $root AND progress.release_id = $release
                AND progress.node IS NOT NULL AND progress.series_key IN (SELECT value FROM json_each($seriesKeys))
            ORDER BY progress.updated_at DESC, progress.window_id LIMIT 1;
            """;
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1), row.GetBoolean(2)) : null;
    }
}
