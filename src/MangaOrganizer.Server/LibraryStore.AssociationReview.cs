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

    private static string PublishedAssociationWorks => """
        SELECT DISTINCT cm.metadata_id FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id
        WHERE 1
        """ + LibraryVisibility;

    private static bool IsPublishedAssociationWork(SqliteConnection database, SqliteTransaction transaction, string id)
    {
        using var lookup = database.CreateCommand();
        lookup.Transaction = transaction;
        lookup.Parameters.AddWithValue("$targetWork", id);
        lookup.CommandText = "SELECT EXISTS(SELECT 1 FROM (" + PublishedAssociationWorks + ") published WHERE published.metadata_id = $targetWork);";
        return (long)lookup.ExecuteScalar()! != 0;
    }

    internal bool HasUniqueLibraryMatch(string title)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        return FindLibraryMatches(database, transaction, title).Length == 1;
    }

    private static AssociationSeries[] FindLibraryMatches(SqliteConnection database, SqliteTransaction transaction, string title)
    {
        var normalized = SeriesSuggestions.Normalize(title);
        if (normalized.Length == 0) return [];
        using var lookup = database.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = "SELECT m.id, m.title, m.alternate_title, m.kind, " + AssociationProviderLinks +
            ", m.alternate_titles FROM series_metadata m WHERE m.id IN (" + PublishedAssociationWorks + ") ORDER BY m.title, m.id;";
        using var rows = lookup.ExecuteReader();
        var matches = new List<AssociationSeries>();
        while (rows.Read())
        {
            var match = ReadAssociationSeries(rows);
            if (SeriesSuggestions.Normalize(match.Title) == normalized ||
                match.AlternateTitle is { } alternate && SeriesSuggestions.Normalize(alternate) == normalized ||
                match.AlternateTitles.Any(value => SeriesSuggestions.Normalize(value) == normalized))
                matches.Add(match);
        }
        return matches.ToArray();
    }

    // Unlike ordinary draft edits, attachment consumes the series draft. A null
    // revision must mean there is no draft, not permission to discard a new one.
    private static bool MatchesAttachmentDraftRevision(SqliteCommand command, string? revision)
    {
        command.CommandText = "SELECT revision FROM import_series_draft WHERE root_id = $root AND series_key = $series;";
        return command.ExecuteScalar() as string == revision;
    }

    private static string? ValidateAttachmentFiles(SqliteCommand command, string metadataId, SeriesFileReview[]? files)
    {
        using var check = command.Connection!.CreateCommand();
        check.Transaction = command.Transaction;
        check.Parameters.AddWithValue("$root", command.Parameters["$root"].Value);
        check.Parameters.AddWithValue("$series", command.Parameters["$series"].Value);
        check.Parameters.AddWithValue("$target", metadataId);
        // A binding applies to the entire local group, so even unselected files
        // must not already be owned by a different work.
        check.CommandText = """
            SELECT f.relative_path, m.title, cm.metadata_id
            FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id
            JOIN series_metadata m ON m.id = cm.metadata_id
            WHERE f.root_id = $root AND f.series_key = $series AND cm.metadata_id <> $target
            ORDER BY f.relative_path LIMIT 5;
            """;
        var conflicts = new List<string>();
        using (var rows = check.ExecuteReader())
            while (rows.Read()) conflicts.Add($"'{rows.GetString(0)}' belongs to '{rows.GetString(1)}' ({rows.GetString(2)})");
        if (conflicts.Count > 0)
            return "REVIEWED_FILE_CONFLICT: " + string.Join("; ", conflicts) +
                ". Resolve the conflicting file associations or split them from this group before confirming.";
        if (files is null) return null;
        if (files.Select(file => file.FileId.ToLowerInvariant()).Distinct().Count() != files.Length)
            return "DUPLICATE_REVIEW_FILES: A file is listed more than once. Reload Import and review the selection again.";
        check.Parameters.AddWithValue("$reviewFiles", JsonSerializer.Serialize(files));
        check.CommandText = """
            SELECT COALESCE(f.relative_path, reviewed.value ->> '$.FileId')
            FROM json_each($reviewFiles) reviewed
            LEFT JOIN library_file f ON f.id = lower(reviewed.value ->> '$.FileId')
            WHERE f.id IS NULL OR f.root_id <> $root OR f.series_key IS NOT $series
                OR f.content_id IS NOT lower(reviewed.value ->> '$.ContentId')
            LIMIT 5;
            """;
        using (var rows = check.ExecuteReader())
            while (rows.Read()) conflicts.Add(rows.GetString(0));
        return conflicts.Count == 0 ? null : "REVIEWED_FILES_CHANGED: " + string.Join(", ", conflicts) +
            ". These file locations or content identities changed. Refresh Import and review them again.";
    }

    // Both a selected Library candidate and a compatible provider confirmation
    // use this path. No series metadata, provider links or cover preference is written.
    private static void AttachExistingWork(SqliteCommand command, Guid root, string metadataId, bool bindGroup,
        bool scoped, bool clearDraft)
    {
        command.Parameters.AddWithValue("$id", metadataId);
        if (bindGroup)
            BindMetadataToGroup(command, null, attachFiles: true, scoped: scoped);
        else if (scoped)
            AttachReviewedFiles(command);
        else
            AttachSeriesMetadata(command);
        PublishImportDecisions(command, reviewedOnly: scoped);
        if (clearDraft) ClearImportDraft(command);
        RecordGroupAdditions(command);
        AddWorkKey(command, root);
        RecordChapterIdentities(command.Connection!, command, GroupWorkKeys);
    }

    public bool ConfirmExistingMatch(Guid root, string seriesKey, string metadataId, SeriesFileReview[] files, long? importRevision,
        Action<string>? reportFailure = null, string? draftRevision = null, bool selectLibraryWork = false)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, seriesKey);
        bool Reject(string message) { reportFailure?.Invoke(message); return false; }
        if (selectLibraryWork && importRevision is null || !MatchesImportRevision(command, importRevision))
            return Reject("IMPORT_REVISION_CHANGED: Import inventory changed or its revision is missing. Refresh and review the current files.");
        if (selectLibraryWork && !MatchesAttachmentDraftRevision(command, draftRevision))
            return Reject("DRAFT_REVISION_CHANGED: The import draft changed. Reload before confirming the Library match.");
        if (!GroupExists(command))
            return Reject("SERIES_NOT_FOUND: The import group no longer exists. Refresh the inventory.");
        if (GroupHasActiveIntakeTransfer(command))
            return Reject("TRANSFER_IN_PROGRESS: Wait for the transfer to finish, then refresh Import.");
        if (GroupHasActiveDeletion(command))
            return Reject("DELETION_IN_PROGRESS: Wait for the deletion to finish, then refresh Import.");
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var current = command.ExecuteScalar() as string;
        if (selectLibraryWork && !IsPublishedAssociationWork(database, transaction, metadataId))
            return Reject("LIBRARY_WORK_UNAVAILABLE: The chosen work is no longer published. Reload the existing-series search.");
        if (current != metadataId && (!selectLibraryWork || current is not null))
            return Reject("SERIES_ASSOCIATION_CHANGED: This group already has a different saved association. Review the file associations before selecting another work.");
        if (files.Length == 0)
            return Reject("NO_REVIEWED_FILES: Select files to review before confirming.");
        if (ValidateAttachmentFiles(command, metadataId, files) is { } error) return Reject(error);
        BindReviewedFiles(command, files);
        AttachExistingWork(command, root, metadataId, current is null, scoped: true, clearDraft: selectLibraryWork);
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
