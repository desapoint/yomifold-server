using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ReleaseDeletionSource(DeletionAsset Asset, DateTime ModifiedAt, string? Protection, bool Unassigned);
internal sealed record ReleaseDeletionSelection(string Name, long Revision, string? RootPath, bool MihonExport,
    int Revisions, int VirtualEntries, int ReadingPositions, int Preferences, int Unavailable, ReleaseDeletionSource[] Sources);

internal sealed partial class LibraryStore
{
    public ReleaseDeletionSelection? ReadReleaseDeletion(Guid root, string series, string id)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        return ReadReleaseDeletion(command, root, id);
    }

    private static ReleaseDeletionSelection? ReadReleaseDeletion(SqliteCommand command, Guid root, string id)
    {
        if (ReleaseLayoutWork(command, root) is not { } work || work == id) return null;
        command.Parameters.AddWithValue("$release", id);
        command.CommandText = """
            SELECT revision.layout ->> 'Name', release.revision,
                EXISTS(SELECT 1 FROM mihon_release_export WHERE release_id = $release),
                (SELECT COUNT(*) FROM publication_release_revision WHERE release_id = $release),
                (SELECT COUNT(*) FROM mihon_release_entry WHERE release_id = $release),
                (SELECT COUNT(*) FROM reader_mapped_progress WHERE release_id = $release),
                (SELECT COUNT(*) FROM reader_release_policy WHERE release_id = $release)
            FROM publication_release release JOIN publication_release_revision revision
                ON revision.release_id = release.id AND revision.revision = release.revision
            WHERE release.id = $release AND
            """ + " " + ReleaseLayoutScope + ";";
        string name;
        long revision;
        bool mihonExport;
        int revisions, entries, positions, preferences;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return null;
            (name, revision, mihonExport, revisions, entries, positions, preferences) =
                (row.GetString(0), row.GetInt64(1), row.GetBoolean(2), row.GetInt32(3), row.GetInt32(4), row.GetInt32(5), row.GetInt32(6));
        }

        var rootPath = ReadDeletionRoot(command, "library-release");
        command.CommandText = """
            WITH candidates AS MATERIALIZED (
                SELECT content_id FROM publication_release_source WHERE release_id = $release
                UNION SELECT assignment.content_id FROM publication_release_assignment assignment JOIN library_file live
                    ON live.id = assignment.file_id AND live.content_id = assignment.content_id WHERE assignment.release_id = $release
            ), scope AS MATERIALIZED (
                SELECT f.* FROM candidates JOIN library_file f USING (content_id)
                WHERE f.root_id = $root AND
            """ + " " + GroupSeriesKeys + LibraryVisibility + """
            ), files AS (
                SELECT f.*, c.sha256,
                    EXISTS(SELECT 1 FROM publication_release_source saved JOIN publication_release other ON other.id = saved.release_id
                        WHERE saved.content_id = f.content_id AND saved.release_id <> $release AND NOT other.retired)
                    OR EXISTS(SELECT 1 FROM publication_release_assignment choice JOIN library_file live
                        ON live.id = choice.file_id AND live.content_id = choice.content_id
                        LEFT JOIN publication_release other ON other.id = choice.release_id
                        WHERE choice.content_id = f.content_id AND (choice.release_id IS NULL OR (other.id <> $release AND NOT other.retired))) AS shared,
                    EXISTS(SELECT 1 FROM library_file copy WHERE copy.content_id = f.content_id AND copy.id <> f.id) AS copies,
                    EXISTS(SELECT 1 FROM edition_volume_release legacy WHERE legacy.content_id = f.content_id) AS legacy,
                    EXISTS(SELECT 1 FROM canonical_chapter_state preference WHERE preference.preferred_content_id = f.content_id
                        OR preference.imported_preferred_content_id = f.content_id) AS preferred,
                    NOT EXISTS(SELECT 1 FROM publication_release saved WHERE saved.id = $workId AND NOT saved.retired)
                        AND NOT EXISTS(SELECT 1 FROM publication_release_assignment chosen WHERE chosen.file_id = f.id
                            AND chosen.content_id = f.content_id AND chosen.release_id = $release) AS assumed_default
                FROM scope f JOIN library_content c ON c.id = f.content_id
            )
            SELECT id, content_id, relative_path, size, sha256, series_key, series_title, volume_hint, chapter_hint,
                modified_at, extension, shared, copies, legacy, preferred, assumed_default, 0 FROM files
            UNION ALL SELECT NULL, NULL, NULL, 0, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 0, 0, 0, 0, 0,
                COUNT(*) FROM candidates WHERE NOT EXISTS(SELECT 1 FROM scope WHERE scope.content_id = candidates.content_id)
            ORDER BY relative_path, id;
            """;
        var sources = new List<ReleaseDeletionSource>();
        var unavailable = 0;
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                if (rows.IsDBNull(0)) { unavailable = rows.GetInt32(16); continue; }
                var shared = rows.GetBoolean(11);
                var defaultSource = rows.GetBoolean(15) && ArchivePages.Supports(rows.GetString(10));
                var reason = shared ? "Used by another release."
                    : defaultSource ? "Used by the generated Default release."
                    : rows.GetBoolean(12) ? "Another indexed path has the same contents."
                    : rows.GetBoolean(13) ? "Used by a verified edition volume."
                    : rows.GetBoolean(14) ? "Kept as a preferred chapter source."
                    : rows.GetString(10) == LooseImagePages.Format ? "Loose image folders are read-only."
                    : rootPath is null ? "Reviewed deletion is disabled or this folder is busy or unavailable."
                    : null;
                sources.Add(new(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3),
                    rows.GetFieldValue<byte[]>(4), rows.GetString(5), ReadText(rows, 6), ReadText(rows, 7), ReadText(rows, 8)),
                    rows.GetDateTimeOffset(9).UtcDateTime, reason, !shared && !defaultSource));
            }
        return new(name, revision, rootPath, mihonExport, revisions, entries, positions, preferences, unavailable, [.. sources]);
    }

    public void BeginReleaseDeletion(Guid root, string series, string id, ReleaseDeletionSelection expected, FileOperation[] operations)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        var current = ReadReleaseDeletion(command, root, id);
        if (current is null || JsonSerializer.Serialize(current) != JsonSerializer.Serialize(expected) ||
            !RetireReleaseLayout(command, expected.Revision))
            throw new FileOperationException("The release or its files changed. Review a fresh deletion preview.");
        foreach (var operation in operations) WriteFileOperation(command, operation);
        transaction.Commit();
    }
}
