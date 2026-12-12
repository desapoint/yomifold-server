using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record IntakeReleaseChoice(string FileId, string ContentId, string Choice, string? ReleaseId, string? NewName)
{
    public bool IsValid() => ReleaseLayout.IsId(FileId, 32) && ReleaseLayout.IsId(ContentId, 32) && Choice switch
    {
        "default" => ReleaseId is null && NewName is null,
        "existing" => ReleaseLayout.IsId(ReleaseId, 32) && NewName is null,
        "new" => ReleaseId is null && NewName is { Length: > 0 and <= 160 } name &&
            !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl),
        _ => false,
    };
}

internal sealed record IntakeReleaseOption(string Id, string Name);
internal sealed record IntakeReleaseFile(string FileId, string ContentId, string Path, string Choice, string? ReleaseId, string? NewName);
internal sealed record IntakeReleaseView(IntakeReleaseOption[] Releases, IntakeReleaseFile[] Files);
internal sealed record PublicationSourceAssignment(string FileId, string ReleaseId, bool Mapped);

internal sealed partial class LibraryStore
{
    private const string IntakeReleaseConflict = "RELEASE_ASSIGNMENT_CHANGED: A reviewed release or source file changed. Review the release assignments before confirming.";
    private const string AssignmentWorkScope = """
        (assignment.work_id = $workId OR assignment.work_id IN (SELECT previous_id FROM catalog_work_redirect WHERE work_id = $workId))
        """;

    private const string ConfirmedPublicationRelease = """
        EXISTS (SELECT 1 FROM publication_release_assignment assignment
            JOIN content_metadata cm ON cm.content_id = f.content_id
            JOIN catalog_work_alias alias ON alias.work_key = cm.metadata_id
            WHERE assignment.file_id = f.id AND assignment.content_id = f.content_id AND
                (assignment.work_id = alias.work_id OR EXISTS (SELECT 1 FROM catalog_work_redirect redirected
                    WHERE redirected.previous_id = assignment.work_id AND redirected.work_id = alias.work_id)))
        """;

    private const string IntakeReleaseLabel = """
        COALESCE(
            (SELECT CASE draft.choice WHEN 'new' THEN 'New · ' || draft.new_name WHEN 'default' THEN 'Default'
                ELSE COALESCE(revision.layout ->> 'Name', 'Release unavailable') END
            FROM import_publication_release_draft draft LEFT JOIN publication_release release ON release.id = draft.release_id AND NOT release.retired
            LEFT JOIN publication_release_revision revision ON revision.release_id = release.id AND revision.revision = release.revision
            WHERE draft.file_id = f.id AND draft.content_id = f.content_id),
            (SELECT CASE WHEN assignment.release_id IS NULL THEN 'Default'
                ELSE COALESCE(revision.layout ->> 'Name', 'Release unavailable') END
            FROM publication_release_assignment assignment JOIN catalog_work_alias alias ON alias.work_key = linked.id
            LEFT JOIN publication_release release ON release.id = assignment.release_id AND NOT release.retired
            LEFT JOIN publication_release_revision revision ON revision.release_id = release.id AND revision.revision = release.revision
            WHERE assignment.file_id = f.id AND assignment.content_id = f.content_id AND
                (assignment.work_id = alias.work_id OR EXISTS (SELECT 1 FROM catalog_work_redirect redirected
                    WHERE redirected.previous_id = assignment.work_id AND redirected.work_id = alias.work_id))))
        """;

    public IntakeReleaseView? ReadIntakeReleaseChoices(Guid root, string series, string? metadataId, string[]? files)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series);
        if (!GroupExists(command) || !BindIntakeReleaseDestination(command, metadataId)) return null;
        var releases = ReadIntakeReleaseOptions(command);
        command.Parameters.AddWithValue("$files", files is null ? DBNull.Value : JsonSerializer.Serialize(files));
        command.CommandText = """
            SELECT f.id, f.content_id, f.relative_path, COALESCE(draft.choice, 'default'), draft.release_id, draft.new_name
            FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id AND folder.kind IN ('import', 'both')
            LEFT JOIN import_publication_release_draft draft ON draft.file_id = f.id AND draft.content_id = f.content_id
            WHERE f.root_id = $root AND f.series_key = $series AND f.content_id IS NOT NULL
                AND ($files IS NULL OR f.id IN (SELECT value FROM json_each($files))) AND NOT (
            """ + ConfirmedSeries + ") ORDER BY f.relative_path;";
        using var rows = command.ExecuteReader();
        var choices = new List<IntakeReleaseFile>();
        while (rows.Read()) choices.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), ReadText(rows, 4), ReadText(rows, 5)));
        return new(releases, [.. choices]);
    }

    public bool SaveIntakeReleaseChoices(Guid root, string series, string? metadataId, Guid owner, IntakeReleaseChoice[] choices)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series);
        if (!GroupExists(command) || !BindIntakeReleaseDestination(command, metadataId) ||
            GroupHasActiveIntakeTransfer(command) || GroupHasActiveDeletion(command)) return false;
        var releases = ReadIntakeReleaseOptions(command).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (choices.Any(choice => choice.Choice == "existing" && !releases.Contains(choice.ReleaseId!))) return false;
        var names = choices.Where(choice => choice.Choice == "new").Select(choice => choice.NewName!.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length > 1) return false;
        command.Parameters.AddWithValue("$choices", JsonSerializer.Serialize(choices.Select(choice => choice with { NewName = choice.NewName?.Trim() })));
        command.CommandText = """
            SELECT COUNT(*) FROM json_each($choices) choice
            JOIN library_file f ON f.id = choice.value ->> 'FileId' AND f.content_id = choice.value ->> 'ContentId'
            JOIN library_folder folder ON folder.root_id = f.root_id AND folder.kind IN ('import', 'both')
            WHERE f.root_id = $root AND f.series_key = $series AND NOT (
            """ + ConfirmedSeries + ");";
        if ((long)command.ExecuteScalar()! != choices.Length) return false;

        var intent = Guid.NewGuid().ToString("N");
        if (names.Length == 1)
        {
            command.CommandText = """
                SELECT draft.intent FROM import_publication_release_draft draft
                JOIN library_file f ON f.id = draft.file_id AND f.content_id = draft.content_id
                WHERE f.root_id = $root AND f.series_key = $series AND draft.choice = 'new'
                ORDER BY draft.intent LIMIT 1;
                """;
            intent = command.ExecuteScalar() as string ?? intent;
            command.Parameters.AddWithValue("$name", names[0]);
            command.Parameters.AddWithValue("$newIntent", intent);
            command.CommandText = """
                UPDATE import_publication_release_draft AS draft SET new_name = $name, intent = $newIntent
                WHERE draft.choice = 'new' AND EXISTS (SELECT 1 FROM library_file f
                    WHERE f.id = draft.file_id AND f.content_id = draft.content_id AND f.root_id = $root AND f.series_key = $series);
                """;
            command.ExecuteNonQuery();
        }
        command.Parameters.AddWithValue("$intent", intent);
        command.Parameters.AddWithValue("$owner", owner);
        command.CommandText = """
            INSERT INTO import_publication_release_draft(file_id, content_id, choice, release_id, new_name, intent, owner_id)
            SELECT value ->> 'FileId', value ->> 'ContentId', value ->> 'Choice', value ->> 'ReleaseId', value ->> 'NewName',
                CASE WHEN value ->> 'Choice' = 'new' THEN $intent END, $owner
            FROM json_each($choices) WHERE 1
            ON CONFLICT(file_id, content_id) DO UPDATE SET choice = excluded.choice, release_id = excluded.release_id,
                new_name = excluded.new_name, intent = excluded.intent, owner_id = excluded.owner_id;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    private static bool BindIntakeReleaseDestination(SqliteCommand command, string? target)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var current = command.ExecuteScalar() as string;
        if (target is not null && target != current &&
            (current is not null || !IsPublishedAssociationWork(command.Connection!, command.Transaction!, target))) return false;
        command.Parameters.AddWithValue("$targetMetadata", (object?)(target ?? current) ?? DBNull.Value);
        command.CommandText = "SELECT work_id FROM catalog_work_alias WHERE work_key = $targetMetadata;";
        command.Parameters.AddWithValue("$workId", command.ExecuteScalar() ?? DBNull.Value);
        return true;
    }

    private static IntakeReleaseOption[] ReadIntakeReleaseOptions(SqliteCommand command)
    {
        command.CommandText = """
            SELECT release.id, revision.layout ->> 'Name'
            FROM publication_release release JOIN publication_release_revision revision
                ON revision.release_id = release.id AND revision.revision = release.revision
            WHERE release.id <> $workId AND
            """ + " " + ReleaseLayoutScope + " ORDER BY revision.layout ->> 'Name' COLLATE NOCASE, release.id;";
        using var rows = command.ExecuteReader();
        var result = new List<IntakeReleaseOption>();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1)));
        return [.. result];
    }

    private static string? PublishIntakeReleaseAssignments(SqliteCommand group, Guid root, string? onlyFile = null,
        bool reviewedOnly = false, string? releaseBatch = null)
    {
        using var command = GroupCommand(group.Connection!, group.Transaction!, root, (string)group.Parameters["$series"].Value!);
        command.Parameters.AddWithValue("$onlyFile", (object?)onlyFile ?? DBNull.Value);
        command.CommandText = """
            SELECT f.id, f.content_id, draft.choice, draft.release_id, draft.new_name, draft.intent, draft.owner_id
            FROM library_file f JOIN import_publication_release_draft draft ON draft.file_id = f.id AND draft.content_id = f.content_id
            WHERE f.root_id = $root AND f.series_key = $series AND ($onlyFile IS NULL OR f.id = $onlyFile) AND
            """ + " " + ConfirmedSeries + ImportDecisionFileScope(group, command, reviewedOnly) + " ORDER BY f.id;";
        var pending = new List<(IntakeReleaseChoice Choice, string? Intent, Guid Owner)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                pending.Add((new(rows.GetString(0), rows.GetString(1), rows.GetString(2), ReadText(rows, 3), ReadText(rows, 4)),
                    ReadText(rows, 5), rows.GetGuid(6)));
        if (pending.Count == 0) return null;

        AddWorkKey(command, root);
        if (command.Parameters["$workId"].Value is not string work) return IntakeReleaseConflict;
        var releases = ReadIntakeReleaseOptions(command).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (pending.Any(row => row.Choice.Choice == "existing" && !releases.Contains(row.Choice.ReleaseId!))) return IntakeReleaseConflict;

        string? newReleaseId = null;
        var newRows = pending.Where(row => row.Choice.Choice == "new").ToArray();
        if (newRows.Length != 0)
        {
            var names = newRows.Select(row => row.Choice.NewName).Distinct(StringComparer.Ordinal).ToArray();
            if (names.Length != 1) return IntakeReleaseConflict;
            var intents = newRows.Select(row => row.Intent!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var ids = intents.Select(intent => IntakeReleaseId(work, intent)).ToArray();
            var alreadyCreated = ids.Where(releases.Contains).ToArray();
            if (alreadyCreated.Length > 1) return IntakeReleaseConflict;
            newReleaseId = alreadyCreated.FirstOrDefault() ?? (releaseBatch is null ? ids[0] : IntakeReleaseId(work, releaseBatch));
            if (!releases.Contains(newReleaseId) &&
                SaveReleaseLayout(command, work, newReleaseId, 0, newRows[0].Owner, new(names[0]!, null, null, null, [])) is null)
                return IntakeReleaseConflict;
            // Stage the concrete choice on any rows left over from partial confirmation.
            command.Parameters.AddWithValue("$acceptedIntents", JsonSerializer.Serialize(intents));
            command.Parameters.AddWithValue("$acceptedRelease", newReleaseId);
            command.CommandText = """
                UPDATE import_publication_release_draft SET choice = 'existing', release_id = $acceptedRelease, new_name = NULL, intent = NULL
                WHERE choice = 'new' AND intent IN (SELECT value FROM json_each($acceptedIntents))
                    AND EXISTS (SELECT 1 FROM library_file f WHERE f.id = import_publication_release_draft.file_id
                        AND f.content_id = import_publication_release_draft.content_id AND f.root_id = $root AND f.series_key = $series);
                """;
            command.ExecuteNonQuery();
        }

        command.Parameters.AddWithValue("$acceptedReleases", JsonSerializer.Serialize(pending.Select(row => new
        {
            row.Choice.FileId, row.Choice.ContentId, ReleaseId = row.Choice.Choice == "new" ? newReleaseId : row.Choice.ReleaseId,
        })));
        command.CommandText = """
            INSERT INTO publication_release_assignment(file_id, content_id, work_id, release_id)
            SELECT value ->> 'FileId', value ->> 'ContentId', $workId, value ->> 'ReleaseId'
            FROM json_each($acceptedReleases) WHERE 1
            ON CONFLICT(file_id, content_id) DO NOTHING;
            DELETE FROM import_publication_release_draft AS draft
            WHERE EXISTS (SELECT 1 FROM json_each($acceptedReleases) accepted
                WHERE draft.file_id = accepted.value ->> 'FileId' AND draft.content_id = accepted.value ->> 'ContentId');
            """;
        command.ExecuteNonQuery();
        return null;
    }

    private static string IntakeReleaseId(string work, string intent) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes($"intake-publication-release:{work}:{intent}")).AsSpan(0, 16));

    private static string ScopedPublicationAssignments => """
            WITH same_bytes AS (
                SELECT assignment.content_id, MIN(COALESCE(assignment.release_id, $workId)) AS release_id
                FROM publication_release_assignment assignment JOIN library_file live
                    ON live.id = assignment.file_id AND live.content_id = assignment.content_id
                WHERE
            """ + " " + AssignmentWorkScope + """
                GROUP BY assignment.content_id HAVING COUNT(DISTINCT COALESCE(assignment.release_id, $workId)) = 1
            ), scoped AS (
                SELECT f.id, f.content_id, CASE WHEN assignment.file_id IS NOT NULL THEN COALESCE(assignment.release_id, $workId)
                    ELSE COALESCE(same_bytes.release_id, $workId) END AS release_id
                FROM library_file f LEFT JOIN publication_release_assignment assignment
                    ON assignment.file_id = f.id AND assignment.content_id = f.content_id AND
            """ + " " + AssignmentWorkScope + """
                LEFT JOIN same_bytes ON same_bytes.content_id = f.content_id
                WHERE f.root_id = $root AND f.content_id IS NOT NULL AND
            """ + " " + GroupSeriesKeys + LibraryVisibility + """
                    AND ($includeDefault OR assignment.file_id IS NOT NULL OR same_bytes.release_id <> $workId)
            )
            """;

    public IReadOnlyList<PublicationSourceAssignment> ReadPublicationSourceAssignments(Guid root, string series, bool includeDefault = false)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is null) return [];
        command.CommandText = ScopedPublicationAssignments + """

            SELECT scoped.id, scoped.release_id, EXISTS(
                SELECT 1 FROM publication_release_page pages
                JOIN reader_page_manifest manifest ON manifest.content_id = pages.content_id
                    AND manifest.fingerprint = pages.manifest AND manifest.page_revision = $pagePolicy
                WHERE pages.release_id = scoped.release_id AND pages.content_id = scoped.content_id)
            FROM scoped;
            """;
        command.Parameters.AddWithValue("$includeDefault", includeDefault);
        command.Parameters.AddWithValue("$pagePolicy", BookReader.PageRevision);
        using var rows = command.ExecuteReader();
        var result = new List<PublicationSourceAssignment>();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetBoolean(2)));
        return result;
    }
}
