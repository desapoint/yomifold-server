using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ResetScope(string Level, Guid[] RootIds);
internal sealed record ResetRows(string Label, long Count);
internal sealed record ResetPlan(ResetScope Scope, IReadOnlyList<ResetRows> Affected, string Fingerprint);
internal sealed record CompletedReset(Guid Id, string Level, IReadOnlyList<ResetRows> Affected, string BackupDirectory, DateTimeOffset CompletedAt);
internal sealed class MaintenanceResetException(string message) : Exception(message);

internal sealed partial class LibraryStore
{
    private sealed record ResetStep(string Table, string Label, string Condition, string Order, string? Assignment = null)
    {
        public string ReadSql => $"SELECT * FROM {Table} WHERE {Condition} ORDER BY {Order};";
        public string ApplySql => Assignment is null ? $"DELETE FROM {Table} WHERE {Condition};"
            : $"UPDATE {Table} SET {Assignment} WHERE {Condition};";
    }

    private const string SelectedRoot = "lower(root_id) IN (SELECT value FROM json_each($roots))";
    private const string SelectedSource = "lower(source_root) IN (SELECT value FROM json_each($roots))";
    private const string HasScanState = """
        (state <> 'idle' OR file_count <> 0 OR last_attempt_at IS NOT NULL OR last_scanned_at IS NOT NULL OR last_scan IS NOT NULL OR skipped_links <> 0)
        """;
    private const string ClearScanState = """
        state = 'idle', file_count = 0, last_attempt_at = NULL, last_scanned_at = NULL, last_scan = NULL, skipped_links = 0
        """;
    private const string SelectedState = "lower(id) IN (SELECT value FROM json_each($roots)) AND " + HasScanState;
    private const string ExclusiveContent = """
        content_id IN (SELECT f.content_id FROM library_file f WHERE lower(f.root_id) IN (SELECT value FROM json_each($roots)))
        AND NOT EXISTS (SELECT 1 FROM library_file f WHERE f.content_id = content_metadata.content_id
            AND lower(f.root_id) NOT IN (SELECT value FROM json_each($roots)))
        """;

    private static readonly ResetStep[] CatalogReset =
    [
        new("file_association_review", "Reviewed file associations",
            "file_id IN (SELECT id FROM library_file WHERE " + SelectedRoot + ") OR file_id IN (SELECT file_id FROM file_operation WHERE "
                + SelectedSource + ")", "file_id, content_id"),
        new("content_metadata", "Series associations for files exclusive to the selected folders", ExclusiveContent, "content_id"),
        new("series_metadata_binding", "Series bindings for selected folders", SelectedRoot, "root_id, series_key"),
        new("library_series_cover", "Indexed series covers", SelectedRoot, "root_id, series_key"),
        new("library_scan_checkpoint", "Saved scan progress", SelectedRoot, "root_id"),
        new("intake_review_queue", "Queued Import changes and their results", SelectedRoot, "root_id, id"),
        new("library_scan_metadata", "Scan lookup progress", SelectedRoot, "root_id, series_key"),
        new("import_file_split", "Import grouping decisions", "file_id IN (SELECT id FROM library_file WHERE " + SelectedRoot + ")", "file_id"),
        new("library_addition", "Library addition records",
            "file_id IN (SELECT id FROM library_file WHERE " + SelectedRoot + ") OR file_id IN (SELECT file_id FROM file_operation WHERE "
                + SelectedSource + ")", "file_id, content_id"),
        new("structure_candidate_review", "Publication candidate review history", SelectedRoot, "root_id, group_id, version"),
        new("structure_candidate_lookup", "Publication candidate and dependency keys", SelectedRoot, "root_id, group_id, kind, lookup_key"),
        new("structure_candidate_group", "Publication candidate proposals", SelectedRoot, "root_id, location_id, group_key, revision"),
        new("structure_path_snapshot", "Indexed structure path history", SelectedRoot, "root_id, location_id, revision"),
        new("structure_folder_context", "Indexed structure folder context", SelectedRoot, "root_id, relative_path"),
        new("yomi_catalog_projection", "Cached mobile chapter lists", SelectedRoot, "root_id, series_key"),
        new("simple_chapter_mapping", "Resolved chapter page mappings", SelectedRoot, "root_id, series_key"),
        new("yomi_virtual_chapter", "Active mobile chapter links", SelectedRoot + " AND active", "root_id, id", "active = 0"),
        new("library_file", "Indexed files", SelectedRoot, "root_id, relative_path"),
        new("library_root", "Folder scan records", SelectedState, "id", ClearScanState),
    ];

    private static readonly ResetStep[] ProgressReset =
    [
        new("reading_progress_event", "Reading progress events", "owner_id = $owner", "content_id, update_id"),
        new("reading_progress", "Saved reading positions and file completion", "owner_id = $owner", "content_id"),
        new("reader_mapped_progress", "Saved chapter and release positions", "owner_id = $owner", "window_id"),
        new("provisional_chapter_read", "Provisional chapter progress", "owner_id = $owner", "work_key, slot"),
        new("canonical_chapter_state", "Canonical chapter reading status", "owner_id = $owner AND (completed IS NOT NULL OR imported_completed IS NOT NULL)", "chapter_id",
            "completed = NULL, completion_members = NULL, imported_completed = NULL"),
        new("volume_completion", "Volume reading status", "owner_id = $owner", "work_key, volume"),
    ];

    private static readonly ResetStep[] ConfigurationReset =
    [
        new("library_intake_target", "Saved intake targets for selected source folders", SelectedSource, "source_root"),
        new("library_intake_naming", "Intake naming patterns", SelectedRoot, "root_id"),
        new("library_intake_rule", "Intake routing rules", SelectedRoot, "root_id, priority"),
        new("library_folder", "Folder names, roles and file permissions",
            SelectedRoot + " AND (name IS NOT NULL OR kind <> 'library' OR managed <> 0 OR allow_deletion <> 0)", "root_id",
            "name = NULL, kind = 'library', managed = 0, allow_deletion = 0"),
    ];

    public ResetPlan PreviewReset(Guid owner, ResetScope scope)
    {
        using var database = scope.Level == "library" ? OpenCoverDatabase() : OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = ResetCommand(database, transaction, owner, scope);
        return InspectReset(command, scope);
    }

    public CompletedReset ApplyReset(Guid owner, ResetScope scope, string fingerprint)
    {
        using var database = scope.Level == "progress" ? OpenDatabase() : OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = ResetCommand(database, transaction, owner, scope);
        var plan = InspectReset(command, scope);
        if (plan.Fingerprint != fingerprint)
            throw new MaintenanceResetException("The selected data changed. Preview the reset again.");
        if (plan.Affected.All(item => item.Count == 0))
            throw new MaintenanceResetException("There are no matching changes to apply.");

        command.CommandText = "SELECT MAX(version) FROM schema_migration;";
        var schema = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        var tables = new List<string>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) tables.Add(rows.GetString(0));
        var backup = UpgradeBackup.Create(dataDirectory, command, tables, schema, schema, maintenance: true);

        foreach (var step in ResetSteps(scope.Level))
        {
            command.CommandText = step.ApplySql;
            command.ExecuteNonQuery();
        }
        if (scope.Level == "library")
        {
            command.CommandText = "UPDATE library_folder SET import_revision = import_revision + 1;";
            command.ExecuteNonQuery();
            ClearIndexedArtwork(command);
        }
        if (scope.Level == "configuration")
            RecordLibraryAdditions(command, "lower(f.root_id) IN (SELECT value FROM json_each($roots))");

        var completed = new CompletedReset(Guid.NewGuid(), scope.Level, plan.Affected, Path.GetFileName(backup), DateTimeOffset.UtcNow);
        command.CommandText = """
            INSERT INTO maintenance_reset(id, owner_id, level, affected, backup_directory, completed_at)
            VALUES ($id, $owner, $level, $affected, $backup, $at);
            """;
        command.Parameters.AddWithValue("$id", completed.Id);
        command.Parameters.AddWithValue("$level", completed.Level);
        command.Parameters.AddWithValue("$affected", JsonSerializer.Serialize(completed.Affected));
        command.Parameters.AddWithValue("$backup", completed.BackupDirectory);
        command.Parameters.AddWithValue("$at", completed.CompletedAt);
        command.ExecuteNonQuery();
        CommitCoverChanges(transaction);
        return completed;
    }

    public IReadOnlyList<CompletedReset> ReadResets(Guid owner)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT id, level, affected, backup_directory, completed_at FROM maintenance_reset
            WHERE owner_id = $owner ORDER BY completed_at DESC LIMIT 20;
            """;
        command.Parameters.AddWithValue("$owner", owner);
        var result = new List<CompletedReset>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            result.Add(new(rows.GetGuid(0), rows.GetString(1), JsonSerializer.Deserialize<ResetRows[]>(rows.GetString(2)) ?? [],
                rows.GetString(3), rows.GetDateTimeOffset(4)));
        return result;
    }

    private static ResetPlan InspectReset(SqliteCommand command, ResetScope scope)
    {
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM library_root WHERE state IN ('queued', 'scanning'))
                OR EXISTS(SELECT 1 FROM file_operation WHERE state IN ('applying', 'restoring'));
            """;
        if ((long)command.ExecuteScalar()! != 0)
            throw new MaintenanceResetException("Wait for library scans and file operations to finish.");
        command.CommandText = "SELECT COUNT(*) FROM library_folder WHERE " + SelectedRoot;
        if ((long)command.ExecuteScalar()! != scope.RootIds.Length)
            throw new MaintenanceResetException("A selected folder changed. Select the current folders and preview again.");

        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(scope));
        var affected = new List<ResetRows>();
        foreach (var step in ResetSteps(scope.Level))
        {
            fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(step.Table));
            command.CommandText = step.ReadSql;
            using var rows = command.ExecuteReader();
            var values = new object[rows.FieldCount];
            long count = 0;
            while (rows.Read())
            {
                rows.GetValues(values);
                fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(values));
                count++;
            }
            affected.Add(new(step.Label, count));
        }
        if (scope.Level == "library")
        {
            command.CommandText = """
                SELECT (SELECT COUNT(*) FROM artwork.archive_cover)
                    + (SELECT COUNT(*) FROM artwork.archive_without_pages)
                    + (SELECT COUNT(*) FROM artwork.folder_cover)
                    + (SELECT COUNT(*) FROM artwork.image);
                """;
            var artworkCount = (long)command.ExecuteScalar()!;
            fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(artworkCount));
            affected.Add(new("Artwork cache records", artworkCount));
        }
        return new(scope, affected, Convert.ToHexString(fingerprint.GetHashAndReset()));
    }

    private static ResetStep[] ResetSteps(string level) => level switch
    {
        "catalog" => CatalogReset,
        "progress" => ProgressReset,
        "configuration" => ConfigurationReset,
        "library" => FullLibraryReset,
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    private static SqliteCommand ResetCommand(SqliteConnection database, SqliteTransaction transaction, Guid owner, ResetScope scope)
    {
        var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$roots", JsonSerializer.Serialize(scope.RootIds));
        return command;
    }
}
