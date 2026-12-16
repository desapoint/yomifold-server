using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record IntakeFileReview(string SeriesKey, string FileId, string ContentId);
internal sealed record IntakeGroupingDraftChoice(string SeriesKey, string Revision);
internal sealed record IntakeGroupPlan(string Title, string? Target, bool Confirm, string Kind, SeriesTag[]? Tags,
    PendingMetadataMatch? PendingMatch, IntakeNumberingEdit[]? Numbering = null, string? LibraryWorkId = null,
    IntakeGroupingDraftChoice? DraftSource = null);
internal sealed record IntakeReviewResult(string? Error = null, long? QueuedId = null, IntakeNumberingRow[]? Numbering = null);
internal sealed record IntakeReviewStatus(long Id, string Kind, string Label, int FileCount, string State, string? Problem);

internal sealed partial class LibraryStore
{
    private sealed record IntakeFileSnapshot(string FileId, string? ContentId, string SeriesKey, string Path,
        string? MetadataId, string? BindingId, bool Busy);
    private sealed record IntakeReviewPlan(IntakeGroupPlan? Group, IntakeFileSnapshot[] Files, string? TargetMetadataId);

    private const string IntakeCatalogFile = """
        SELECT f.id, f.content_id, f.series_key, f.relative_path, cm.metadata_id, binding.metadata_id,
            EXISTS(SELECT 1 FROM file_operation op WHERE op.content_id = f.content_id AND op.state IN ('applying', 'restoring'))
        FROM library_file f LEFT JOIN content_metadata cm ON cm.content_id = f.content_id
        LEFT JOIN series_metadata_binding binding ON binding.root_id = f.root_id AND binding.series_key = f.series_key
        WHERE f.root_id = $root AND
        """;

    public IntakeReviewResult GroupIntakeSeries(Guid root, string[] keys, IntakeFileReview[]? reviewed, IntakeGroupPlan group,
        bool previewNumbering) => SubmitIntakeReview(root, keys, reviewed, group, previewNumbering);

    public IntakeReviewResult SplitIntakeFile(Guid root, string seriesKey, string fileId, string contentId) =>
        SubmitIntakeReview(root, [seriesKey], [new(seriesKey, fileId, contentId)], null);

    private IntakeReviewResult SubmitIntakeReview(Guid root, string[] keys, IntakeFileReview[]? reviewed, IntakeGroupPlan? group,
        bool previewNumbering = false)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        command.CommandText = """
            SELECT state.state FROM library_root state JOIN library_folder folder ON folder.root_id = state.id
            WHERE state.id = $root AND folder.kind IN ('import', 'both');
            """;
        if (command.ExecuteScalar() is not string state || state == "unavailable")
            return new("This Import folder is unavailable.");

        var waiting = state is "queued" or "scanning" or "paused";
        if (waiting && reviewed is null)
            return new("Refresh Import and select the files to review before grouping during a scan.");

        command.Parameters.AddWithValue("$selected", JsonSerializer.Serialize(keys));
        command.CommandText = IntakeCatalogFile + " f.series_key IN (SELECT value FROM json_each($selected));";
        var candidates = new Dictionary<string, IntakeFileSnapshot>(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                var file = ReadIntakeSnapshot(rows);
                candidates.Add(file.FileId, file);
            }

        var files = new List<IntakeFileSnapshot>();
        if (reviewed is null)
            files.AddRange(candidates.Values);
        else
            foreach (var selected in reviewed)
            {
                if (!candidates.TryGetValue(selected.FileId, out var file) ||
                    file.SeriesKey != selected.SeriesKey || file.ContentId != selected.ContentId)
                    return new("A reviewed file changed or was regrouped. Refresh Import and review your selection.");
                files.Add(file);
            }

        if (!files.Select(file => file.SeriesKey).ToHashSet(StringComparer.Ordinal).SetEquals(keys) ||
            files.Any(file => file.ContentId is null || file.Busy))
            return new("The selection changed or contains busy or unverified files. Refresh Import and review your selection.");

        string? targetMetadata = null;
        if (group?.Target is { } target)
        {
            using var targetCommand = GroupCommand(database, transaction, root, target);
            targetCommand.CommandText = "SELECT " + MetadataIdForGroup;
            targetMetadata = targetCommand.ExecuteScalar() as string;
        }
        var plan = new IntakeReviewPlan(group, files.ToArray(), targetMetadata);
        if (previewNumbering && group is not null)
        {
            var previewProblem = ApplyIntakeGroup(database, transaction, root, group, plan.Files, targetMetadata, false, out var numbering,
                previewNumbering: true);
            return previewProblem is null ? new(Numbering: numbering) : new(previewProblem);
        }
        if (ApplyIntakeReview(database, transaction, root, plan, plan.Files, apply: !waiting) is { } problem)
            return new(problem);
        if (!waiting)
        {
            CommitCoverChanges(transaction);
            if (group?.Confirm != true) WakeMetadataSuggestions();
            return new();
        }

        var ordered = plan.Files.OrderBy(file => file.FileId, StringComparer.Ordinal).ToArray();
        var payload = JsonSerializer.Serialize(plan with { Files = ordered });
        command.Parameters.AddWithValue("$kind", group is null ? "split" : "group");
        command.Parameters.AddWithValue("$label", group is null ? plan.Files[0].Path : group.Title);
        command.Parameters.AddWithValue("$count", plan.Files.Length);
        command.Parameters.AddWithValue("$plan", payload);
        command.CommandText = """
            INSERT INTO intake_review_queue(root_id, kind, label, file_count, plan)
            SELECT $root, $kind, $label, $count, $plan WHERE NOT EXISTS (
                SELECT 1 FROM intake_review_queue WHERE root_id = $root AND state = 'queued' AND plan = $plan);
            SELECT id FROM intake_review_queue WHERE root_id = $root AND state = 'queued' AND plan = $plan ORDER BY id LIMIT 1;
            """;
        var queuedId = (long)command.ExecuteScalar()!;
        CommitCoverChanges(transaction);
        return new(QueuedId: queuedId);
    }

    public IReadOnlyList<IntakeReviewStatus> ReadIntakeReviews(Guid root)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.CommandText = """
            SELECT id, kind, label, file_count, state, problem FROM intake_review_queue
            WHERE root_id = $root ORDER BY CASE state WHEN 'queued' THEN 0 WHEN 'review' THEN 1 ELSE 2 END, id DESC;
            """;
        var actions = new List<IntakeReviewStatus>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            actions.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetInt32(3), rows.GetString(4), ReadText(rows, 5)));
        return actions;
    }

    public bool DismissIntakeReview(Guid root, long id, string state)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$action", id);
        command.Parameters.AddWithValue("$state", state);
        command.CommandText = "DELETE FROM intake_review_queue WHERE root_id = $root AND id = $action AND state = $state;";
        return command.ExecuteNonQuery() != 0;
    }

    private static IntakeFileSnapshot ReadIntakeSnapshot(SqliteDataReader row) =>
        new(row.GetString(0), ReadText(row, 1), row.GetString(2), row.GetString(3), ReadText(row, 4), ReadText(row, 5), row.GetBoolean(6));

    private string? ApplyIntakeReview(SqliteConnection database, SqliteTransaction transaction, Guid root,
        IntakeReviewPlan plan, IntakeFileSnapshot[] files, bool apply)
    {
        if (plan.Group is null) return ApplyIntakeSplit(database, transaction, root, files[0], apply);
        return ApplyIntakeGroup(database, transaction, root, plan.Group, files, plan.TargetMetadataId, apply, out _);
    }

    // Snapshot unique old-to-new path matches before publishing overwrites the old locations.
    private static void StageIntakeReviewRenames(SqliteCommand command)
    {
        command.CommandText = """
            CREATE TEMP TABLE scan_intake_renames AS
            WITH missing AS (
                SELECT MIN(old.id) AS file_id, old.content_id, MIN(old.series_key) AS series_key
                FROM library_file old
                WHERE old.root_id = $id AND old.content_id IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM scan_file WHERE relative_path = old.relative_path)
                GROUP BY old.content_id HAVING COUNT(*) = 1
            )
            SELECT missing.file_id, missing.series_key, MIN(h.relative_path) AS relative_path, MIN(scan.series_key) AS new_series_key
            FROM missing JOIN library_content content ON content.id = missing.content_id
            JOIN scan_hash h ON h.sha256 = content.sha256
            JOIN scan_file scan ON scan.relative_path = h.relative_path
            WHERE NOT EXISTS (SELECT 1 FROM library_file old WHERE old.root_id = $id AND old.relative_path = h.relative_path)
            GROUP BY missing.file_id, missing.series_key HAVING COUNT(*) = 1;
            CREATE UNIQUE INDEX scan_intake_rename_file ON scan_intake_renames(file_id);
            """;
        command.ExecuteNonQuery();
    }

    private void CompleteIntakeReviews(SqliteConnection database, SqliteTransaction transaction, Guid root,
        CancellationToken cancellationToken)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        command.CommandText = "SELECT id, plan FROM intake_review_queue WHERE root_id = $root AND state = 'queued' ORDER BY id;";
        var actions = new List<(long Id, IntakeReviewPlan Plan)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                actions.Add((rows.GetInt64(0), JsonSerializer.Deserialize<IntakeReviewPlan>(rows.GetString(1))!));

        command.CommandText = "SELECT kind FROM library_folder WHERE root_id = $root;";
        var acceptsIntake = command.ExecuteScalar() as string is "import" or "both";
        command.Parameters.AddWithValue("$action", 0);
        command.Parameters.AddWithValue("$problem", DBNull.Value);
        command.CommandText = """
            UPDATE intake_review_queue SET state = CASE WHEN $problem IS NULL THEN 'complete' ELSE 'review' END,
                problem = $problem, plan = '' WHERE id = $action;
            """;
        foreach (var (id, plan) in actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? problem = "This folder no longer accepts Import changes.";
            if (acceptsIntake)
            {
                problem = ResolveIntakeReview(database, transaction, root, plan, out var files);
                if (problem is null)
                {
                    transaction.Save("apply_intake_review");
                    problem = ApplyIntakeReview(database, transaction, root, plan, files, apply: true);
                    if (problem is not null) transaction.Rollback("apply_intake_review");
                    transaction.Release("apply_intake_review");
                }
            }
            command.Parameters["$action"].Value = id;
            command.Parameters["$problem"].Value = (object?)problem ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
    }

    private static string? ResolveIntakeReview(SqliteConnection database, SqliteTransaction transaction, Guid root,
        IntakeReviewPlan plan, out IntakeFileSnapshot[] files)
    {
        files = new IntakeFileSnapshot[plan.Files.Length];
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        var id = command.Parameters.Add("$file", SqliteType.Text);
        var series = command.Parameters.Add("$source", SqliteType.Text);
        command.CommandText = IntakeCatalogFile + """
             (f.id = $file OR EXISTS (SELECT 1 FROM scan_intake_renames moved
                WHERE moved.file_id = $file AND moved.series_key = $source
                    AND moved.relative_path = f.relative_path AND moved.new_series_key = f.series_key))
            ORDER BY f.id = $file DESC LIMIT 1;
            """;
        for (var i = 0; i < plan.Files.Length; i++)
        {
            var expected = plan.Files[i];
            id.Value = expected.FileId;
            series.Value = expected.SeriesKey;
            using var row = command.ExecuteReader();
            if (!row.Read()) return $"{expected.Path} is missing or could not be matched to a unique renamed file.";
            var current = ReadIntakeSnapshot(row);
            if (current.ContentId != expected.ContentId) return $"{expected.Path} was replaced or could not be verified.";
            if (current.FileId == expected.FileId && current.SeriesKey != expected.SeriesKey)
                return $"{expected.Path} is now in a different group.";
            if (current.MetadataId != expected.MetadataId || current.BindingId != expected.BindingId)
                return $"The series association for {expected.Path} changed.";
            if (current.Busy) return $"{expected.Path} is involved in a file operation.";
            files[i] = current;
        }
        return null;
    }
}
