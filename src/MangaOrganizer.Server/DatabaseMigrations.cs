using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal static class DatabaseMigrations
{
    private sealed record Migration(string Name, Action<SqliteConnection, SqliteCommand, string>? Upgrade = null);

    private static readonly Migration[] Migrations =
    [
        new("0001-foundation"),
        new("0002-content-identity", (_, command, _) => AddContentIdentity(command)),
        new("0003-folder-series", (database, command, sql) =>
        {
            LibraryStore.UpgradeFolderRoles(command, sql);
            LibraryStore.InitializeSeries(database, command);
        }),
        new("0004-cover-sources"),
        new("0005-series-metadata", (database, command, _) => LibraryStore.BackfillBookNumbers(database, command)),
        new("0006-reading-progress"),
        new("0007-managed-files"),
        new("0008-operation-artwork"),
        new("0009-anilist-details"),
        new("0010-series-collections"),
        new("0011-inferred-volume-chapters"),
        new("0012-chapter-editions"),
        new("0013-duplicate-quarantine"),
        new("0014-preferred-chapter-release"),
        new("0015-metadata-suggestions"),
        new("0016-intake-destinations"),
        new("0017-release-tags"),
        new("0018-maintenance-resets"),
        new("0019-duplicate-review-decisions"),
        new("0020-metadata-page-priority"),
        new("0021-quarantine-retained-location"),
        new("0022-import-file-splits"),
        new("0023-manual-whole-volumes"),
        new("0024-manual-series-tags"),
        new("0025-series-cover-preferences"),
        new("0026-canonical-series-identity"),
        new("0027-series-release-metadata"),
        new("0028-incremental-scan"),
        new("0029-scan-checkpoints"),
        new("0030-review-file-associations"),
        new("0031-series-alternate-titles"),
        new("0032-series-summary-markup"),
        new("0033-alternatives-and-trash"),
        new("0034-library-additions", (_, command, _) => LibraryStore.InitializeLibraryAdditions(command)),
        new("0035-intake-naming"),
        new("0036-canonical-chapters", (database, command, _) => LibraryStore.RecordLegacyChapterIdentities(database, command)),
        new("0037-archive-page-count"),
        new("0038-intake-indexed-date"),
        new("0039-library-cover-columns"),
        new("0040-jpeg-xl-page-index"),
        new("0041-folder-deletion-permission"),
        new("0042-reviewed-deletion"),
        new("0043-release-source-type"),
        new("0044-library-page-size"),
        new("0045-chapter-volume-links"),
        new("0046-volume-reading-marks"),
        new("0047-reader-preferences"),
        new("0048-continuous-reader"),
        new("0049-reader-width-percent"),
        new("0050-reader-profiles"),
        new("0051-reader-profile-detection", (_, command, _) => LibraryStore.InitializeReaderDetections(command)),
        new("0052-reader-finish-tile"),
        new("0053-update-channel"),
        new("0054-intake-review-queue"),
        new("0055-work-chapter-crosswalk", (database, command, _) => LibraryStore.RecordChapterIdentities(database, command)),
        new("0056-server-appearance"),
        new("0057-series-cover-revision"),
        new("0058-yomi-reader-token"),
        new("0059-library-reading-summary", (_, command, _) => CreateReadingSummaryTriggers(command)),
        new("0060-series-creator-credits"),
        new("0061-reader-page-cache"),
        new("0062-reader-continuous-releases"),
        new("0063-decensored-release-tags"),
        new("0064-metadata-field-origins"),
        new("0065-provider-cover-source-digest"),
        new("0066-provider-metadata-cache"),
        new("0067-series-staff-credits"),
        new("0068-import-revision"),
        new("0069-import-drafts"),
        new("0070-metadata-provider-settings"),
        new("0071-provider-suggestion-state"),
        new("0072-provider-neutral-chapter-coverage", (database, command, _) => LibraryStore.RecordChapterIdentities(database, command)),
        new("0073-import-provider-drafts", (database, command, _) => LibraryStore.MigrateImportProviderDrafts(database, command)),
        new("0074-canonical-reading-state", (database, command, _) => LibraryStore.MigrateCanonicalReadingState(database, command)),
        new("0075-provider-suggestion-cache", (_, command, _) => LibraryStore.MigrateProviderSuggestions(command)),
        new("0076-series-title-variants"),
        new("0077-series-chapter-volume-map"),
        new("0078-reader-chapter-alignment"),
        new("0079-yomi-chapter-slices"),
        new("0080-full-library-reset"),
        new("0081-retire-provider-chapter-volume-map", (database, command, _) => LibraryStore.RecordChapterIdentities(database, command)),
        new("0082-chapter-publication-declarations"),
        new("0083-chapter-availability-summary"),
        new("0084-known-unreadable-availability"),
        new("0085-structure-source-context"),
        new("0086-mangabaka-volume-labels"),
        new("0087-structure-extraction-evidence"),
        new("0088-structure-candidate-review"),
        new("0089-chapter-title-source"),
        new("0090-canonical-chapter-titles"),
        new("0091-reader-offset-manifests"),
        new("0092-manual-chapter-starts"),
        new("0093-published-series-covers", (database, command, _) => LibraryStore.BackfillPublishedCovers(database, command.Transaction!)),
        new("0094-cover-etags", (database, command, _) => CoverCache.BackfillPreferredEntityTags(database, command)),
        new("0095-reader-page-manifests"),
        new("0096-publication-release-layouts"),
        new("0097-mihon-release-export"),
        new("0098-release-page-occurrences"),
        new("0099-reader-mapped-progress"),
        new("0100-yomi-virtual-chapter-registry", (_, command, _) => LibraryStore.CreateYomiCatalogTriggers(command)),
        new("0101-intake-release-assignments"),
        new("0102-reader-release-policy"),
        new("0103-provisional-chapter-progress"),
        new("0104-retire-unavailable-mobile-chapters"),
        new("0105-volume-file-preference"),
        new("0106-page-review"),
        new("0107-reader-visible-page-counts", (database, command, _) => LibraryStore.BackfillPageReviewProjections(database, command.Transaction!)),
        new("0108-simple-chapter-continuation", (_, command, _) => LibraryStore.CreateSimpleChapterMappingTriggers(command)),
        new("0109-recheck-chapter-editions", (_, command, _) => LibraryStore.CreateMappingEditionTriggers(command)),
        new("0110-mobile-catalog-version"),
        new("0111-retain-provider-listings"),
        new("0112-reader-window-revisions"),
        new("0113-scope-mobile-page-review"),
        new("0114-import-draft-polling"),
        new("0115-metadata-queue-polling", (_, command, _) => CreateMetadataQueueRevisionTriggers(command)),
        new("0116-file-path-pagination"),
        new("0117-native-extension-repositories"),
        new("0118-extension-manager-setting"),
        new("0119-extension-icons"),
        new("0120-extension-work-links"),
        new("0121-linked-chapter-availability"),
        new("0122-linked-release-review"),
        new("0123-episode-destination"),
        new("0124-stock-binding"),
        new("0125-archive-intent"),
        new("0126-transfer-review"),
        new("0127-catalogue-consent"),
    ];

    public static int Apply(string dataDirectory)
    {
        using var database = ServerStore.CreateConnection(dataDirectory);
        UpgradeBackup.RequireOrdinaryPath(database.DataSource);
        database.Open();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT name FROM sqlite_schema WHERE type = 'table' AND substr(name, 1, 7) <> 'sqlite_' ORDER BY name;
            """;
        var tables = new List<string>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read()) tables.Add(rows.GetString(0));
        }
        var hasHistory = tables.Contains("schema_migration", StringComparer.OrdinalIgnoreCase);
        var applied = hasHistory ? ReadHistory(command) : 0;
        if (applied == Migrations.Length) return applied;
        if (tables.Count > 0)
        {
            var snapshot = UpgradeBackup.Create(dataDirectory, command, tables, applied, Migrations.Length);
            Console.WriteLine($"Verified pre-upgrade backup saved in {snapshot}");
        }
        if (!hasHistory)
        {
            command.CommandText = """
                CREATE TABLE schema_migration (
                    version INTEGER PRIMARY KEY,
                    name TEXT NOT NULL UNIQUE,
                    applied_at TEXT NOT NULL
                );
                """;
            command.ExecuteNonQuery();
        }

        for (var index = applied; index < Migrations.Length; index++)
        {
            var migration = Migrations[index];
            var sql = ReadSql(migration.Name);
            command.Parameters.Clear();
            command.CommandText = sql;
            command.ExecuteNonQuery();
            migration.Upgrade?.Invoke(database, command, sql);

            command.Parameters.Clear();
            command.CommandText = "INSERT INTO schema_migration(version, name, applied_at) VALUES ($version, $name, $appliedAt);";
            command.Parameters.AddWithValue("$version", index + 1);
            command.Parameters.AddWithValue("$name", migration.Name);
            command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        return Migrations.Length;
    }

    private static int ReadHistory(SqliteCommand command)
    {
        command.CommandText = "SELECT version, name FROM schema_migration ORDER BY version;";
        var applied = 0;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (applied >= Migrations.Length || rows.GetInt64(0) != applied + 1 || rows.GetString(1) != Migrations[applied].Name)
            {
                throw new InvalidOperationException("The database migration history is incompatible with this version of Yomifold Server.");
            }
            applied++;
        }
        return applied;
    }

    private static string ReadSql(string name)
    {
        var resource = $"{typeof(DatabaseMigrations).Namespace}.Migrations.{name}.sql";
        using var stream = typeof(DatabaseMigrations).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing embedded database migration {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void AddContentIdentity(SqliteCommand command)
    {
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('library_file') WHERE name = 'content_id';";
        if ((long)command.ExecuteScalar()! == 0)
        {
            command.CommandText = "ALTER TABLE library_file ADD COLUMN content_id TEXT REFERENCES library_content(id);";
            command.ExecuteNonQuery();
        }

        command.CommandText = "CREATE INDEX IF NOT EXISTS library_file_content ON library_file(content_id, root_id);";
        command.ExecuteNonQuery();
    }

    private static void CreateMetadataQueueRevisionTriggers(SqliteCommand command)
    {
        // Dependencies of the queue listing and the Library matching it performs.
        (string Table, string Columns)[] dependencies =
        [
            ("metadata_suggestion", "series_key, queued, revision, candidates, message, priority, lookup_failed, lookup_state"),
            ("library_file", "id, root_id, series_key, series_title, content_id, relative_path, extension, size, modified_at"),
            ("library_folder", "root_id, kind, import_revision"),
            ("library_settings", "singleton, metadata_providers"),
            ("import_series_draft", "root_id, series_key, revision"),
            ("series_metadata", "id, series_key, title, kind, alternate_title, alternate_titles"),
            ("series_metadata_binding", "root_id, series_key, metadata_id"),
            ("series_metadata_provider", "series_id, provider, external_id"),
            ("content_metadata", "content_id, metadata_id, reviewed_locations_only"),
            ("file_association_review", "file_id, content_id"),
            ("catalog_work_alias", "work_key, work_id"),
            ("library_series_cover", "root_id, series_key"),
            ("series_cover_preference", "series_id"),
        ];
        command.CommandText = string.Join('\n', dependencies.SelectMany(dependency =>
        {
            var (table, columns) = dependency;
            var changed = string.Join(" OR ", columns.Split(", ").Select(column => $"OLD.{column} IS NOT NEW.{column}"));
            return new[]
            {
                Trigger(table, "insert", "INSERT"),
                Trigger(table, "update", $"UPDATE OF {columns}", $"WHEN {changed}"),
                Trigger(table, "delete", "DELETE"),
            };
        }));
        command.ExecuteNonQuery();

        static string Trigger(string table, string name, string action, string condition = "") =>
            $"CREATE TRIGGER metadata_queue_poll_{table}_{name} AFTER {action} ON {table} {condition} " +
            "BEGIN UPDATE metadata_queue_revision SET generation = generation + 1 WHERE id = 1; END;";
    }

    private static void CreateReadingSummaryTriggers(SqliteCommand command)
    {
        const string local = "lower({row}.root_id) || '/' || {row}.series_key";
        const string content = "FROM cover_reading_content_work WHERE content_id = {row}.content_id";
        const string contentWork = "SELECT work_key, NULL " + content;
        const string work = "SELECT {row}.work_key, NULL";
        const string ownerWork = "SELECT {row}.work_key, {row}.owner_id";

        void Add(string table, string keys, string? columns = null, string? changed = null, string? activity = null)
        {
            string For(string row) => keys.Replace("{row}", row, StringComparison.Ordinal);
            foreach (var action in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var condition = action == "UPDATE"
                    ? changed ?? (columns is null ? null : string.Join(" OR ", columns.Split(", ")
                        .Select(column => $"OLD.{column} IS NOT NEW.{column}")))
                    : activity?.Replace("{row}", action == "INSERT" ? "NEW" : "OLD", StringComparison.Ordinal);
                var clause = condition is null ? "" : " WHEN " + condition;
                var updateColumns = action == "UPDATE" && columns is not null ? " OF " + columns : "";
                var keysForChange = action switch
                {
                    "INSERT" => For("NEW"),
                    "DELETE" => For("OLD"),
                    _ => For("OLD") + " UNION " + For("NEW"),
                };
                command.CommandText = $"""
                    CREATE TRIGGER cover_reading_{table}_{action.ToLowerInvariant()} AFTER {action}{updateColumns} ON {table}{clause}
                    BEGIN
                        INSERT INTO cover_reading_invalidate {keysForChange};
                    END;
                    """;
                command.ExecuteNonQuery();
            }
        }

        // A page turn after a file is started does not change Library card counts.
        const string active = "({row}.completed OR {row}.page_index > 0 OR ({row}.page_count > 1 AND {row}.revision > 1))";
        Add("reading_progress", "SELECT work_key, {row}.owner_id " + content,
            "owner_id, content_id, completed, page_index, page_count, revision",
            "OLD.owner_id IS NOT NEW.owner_id OR OLD.content_id IS NOT NEW.content_id OR OLD.completed IS NOT NEW.completed OR "
            + active.Replace("{row}", "OLD", StringComparison.Ordinal) + " IS NOT " + active.Replace("{row}", "NEW", StringComparison.Ordinal),
            active);
        Add("chapter_completion", ownerWork, "owner_id, work_key, volume, chapter, completed");
        Add("volume_completion", ownerWork, "owner_id, work_key, volume, completed");
        Add("canonical_chapter_state", "SELECT work_key, {row}.owner_id FROM canonical_chapter WHERE id = {row}.chapter_id",
            "chapter_id, owner_id, completed, completion_members");

        Add("library_file", "SELECT " + local + ", NULL"
            + " UNION SELECT metadata_id, NULL FROM content_metadata WHERE content_id = {row}.content_id"
            + " UNION SELECT metadata_id, NULL FROM series_metadata_binding WHERE root_id = {row}.root_id AND series_key = {row}.series_key",
            "id, root_id, series_key, content_id, extension, volume_hint, chapter_hint");
        Add("library_content", "SELECT work_key, NULL FROM cover_reading_content_work WHERE content_id = {row}.id", "id, manual_volume");
        Add("content_chapter", contentWork, "content_id, volume, chapter");
        Add("inferred_volume_chapters", contentWork, "content_id, volume, chapters");
        Add("chapter_volume_link", "SELECT " + local + ", NULL", "root_id, series_key, chapter, volume");

        Add("series_metadata", "SELECT {row}.id, NULL", "id, series_key, provider_id, status, total_chapters, total_volumes");
        Add("series_metadata_binding", "SELECT " + local + ", NULL UNION SELECT {row}.metadata_id, NULL", "root_id, series_key, metadata_id");
        Add("content_metadata", contentWork + " UNION SELECT {row}.metadata_id, NULL", "content_id, metadata_id, reviewed_locations_only");
        Add("file_association_review", contentWork, "file_id, content_id");
        Add("series_identity_alias", "SELECT {row}.previous_id, NULL UNION SELECT {row}.series_id, NULL", "previous_id, series_id");
        Add("catalog_work_alias", work + " UNION SELECT work_key, NULL FROM catalog_work_alias WHERE work_id = {row}.work_id", "work_key, work_id");

        Add("canonical_chapter", work, "id, work_key, source, volume, label");
        const string mapping = "SELECT work_key, NULL FROM canonical_chapter WHERE id IN ({row}.source_id, {row}.target_id)";
        Add("canonical_chapter_mapping", mapping, "source_id, target_id");
        Add("chapter_automatic_mapping", mapping, "source_id, target_id, basis");
        Add("chapter_mapping_exclusion", "SELECT work_key, NULL FROM canonical_chapter WHERE id = {row}.reference_id", "reference_id");
        Add("edition_volume_manifest", work, "id, work_key, edition, volume, chapters, absolute_numbering");
        Add("edition_volume_release", "SELECT work_key, NULL FROM edition_volume_manifest WHERE id = {row}.manifest_id", "manifest_id, content_id");
    }
}
