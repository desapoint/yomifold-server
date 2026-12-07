using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record SeriesFileReview(string FileId, string ContentId)
{
    public static bool IsValid(SeriesFileReview[]? files) => files is null || files.All(file =>
        file is not null && IsId(file.FileId) && IsId(file.ContentId));

    private static bool IsId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);
}

internal sealed partial class LibraryStore
{
    private const string ReviewedFiles = """
        SELECT f.id, f.content_id
        FROM json_each($reviewFiles) reviewed
        JOIN library_file f ON f.id = lower(reviewed.value ->> '$.FileId')
            AND f.content_id = lower(reviewed.value ->> '$.ContentId')
        WHERE f.root_id = $root AND f.series_key = $series
        """;

    private static bool BindReviewedFiles(SqliteCommand command, SeriesFileReview[]? files)
    {
        if (files is null) return true;
        command.Parameters.AddWithValue("$reviewFiles", JsonSerializer.Serialize(files));
        if (files.Length == 0) return true;
        command.CommandText = ReviewedFiles + " LIMIT 1;";
        return command.ExecuteScalar() is not null;
    }

    private static void AttachReviewedFiles(SqliteCommand command)
    {
        command.CommandText = """
            WITH eligible AS (
            """ + ReviewedFiles + """
            )
            INSERT INTO content_metadata(content_id, metadata_id, reviewed_locations_only)
            SELECT DISTINCT content_id, $id, 1 FROM eligible WHERE 1
            ON CONFLICT(content_id) DO NOTHING;

            WITH eligible AS (
            """ + ReviewedFiles + """
            )
            INSERT OR IGNORE INTO file_association_review(file_id, content_id)
            SELECT eligible.id, eligible.content_id FROM eligible JOIN content_metadata link USING(content_id)
            WHERE link.metadata_id = $id;
            """;
        command.ExecuteNonQuery();
    }

    public bool ConfirmExistingMatch(Guid root, string seriesKey, string metadataId, SeriesFileReview[] files, long? importRevision)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, seriesKey);
        if (!MatchesImportRevision(command, importRevision) || GroupHasActiveIntakeTransfer(command) ||
            GroupHasActiveDeletion(command) || !BindReviewedFiles(command, files)) return false;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (command.ExecuteScalar() is not string current || current != metadataId) return false;
        command.Parameters.AddWithValue("$id", current);
        command.CommandText = """
            WITH eligible AS (
            """ + ReviewedFiles + """
            )
            SELECT COUNT(DISTINCT eligible.id) FROM eligible LEFT JOIN content_metadata link USING(content_id)
            WHERE link.metadata_id IS NULL OR link.metadata_id = $id;
            """;
        if ((long)command.ExecuteScalar()! != files.Length) return false;

        AttachReviewedFiles(command);
        PublishImportDecisions(command, reviewedOnly: true);
        RecordGroupAdditions(command);
        AddWorkKey(command, root);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return true;
    }

    private static void StageRenamedReviews(SqliteCommand command)
    {
        // A single missing reviewed location with one new path for the same bytes is a rename.
        // Existing unreviewed copies and ambiguous moves remain pending.
        command.CommandText = """
            CREATE TEMP TABLE scan_renamed_file AS
            WITH missing AS (
                SELECT previous.id, previous.content_id FROM library_file previous
                WHERE previous.root_id = $id AND NOT EXISTS (
                    SELECT 1 FROM scan_file candidate WHERE candidate.relative_path = previous.relative_path)
            ), tracked AS (
                SELECT missing.content_id, 1 AS reviewed, NULL AS added_at FROM missing
                JOIN file_association_review review ON review.file_id = missing.id AND review.content_id = missing.content_id
                UNION ALL
                SELECT missing.content_id, 0, added.added_at FROM missing
                JOIN library_addition added ON added.file_id = missing.id AND added.content_id = missing.content_id
            ), vanished AS (
                SELECT content_id, reviewed, MIN(added_at) AS added_at FROM tracked
                GROUP BY content_id, reviewed HAVING COUNT(*) = 1
            )
            SELECT MIN(h.relative_path) AS relative_path, c.id AS content_id, vanished.reviewed, vanished.added_at FROM vanished
            JOIN library_content c ON c.id = vanished.content_id
            JOIN scan_hash h ON h.sha256 = c.sha256
            WHERE NOT EXISTS (SELECT 1 FROM library_file previous WHERE previous.root_id = $id AND previous.relative_path = h.relative_path)
            GROUP BY c.id, vanished.reviewed HAVING COUNT(*) = 1;
            """;
        command.ExecuteNonQuery();
    }
}
