using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    // The same published cohort and cheap predicates are used when filling misses
    // and when reading the persisted projection. Never include import drafts.
    private static string CoverageCandidates(string selection) => """
        , coverage_members AS MATERIALIZED (
            SELECT root_id, library_key, json_group_array(series_key ORDER BY series_key) AS member_keys,
                json_group_array(DISTINCT work_key ORDER BY work_key) FILTER (WHERE work_key IS NOT NULL) AS member_works
            FROM published_members GROUP BY root_id, library_key
        ), coverage_candidates AS MATERIALIZED (
            SELECT candidate.root_id, candidate.series_key, COALESCE(candidate.total_volumes, 0) AS reported_volumes,
                members.member_keys, members.member_works
            FROM folder_series candidate JOIN coverage_members members
                ON members.root_id = candidate.root_id AND members.library_key = candidate.series_key
        """ + selection + ReportedSeriesFilter + ")";

    // Exact cohort identity guards against changes in grouping even when the
    // representative series key itself did not change.
    private const string AvailabilityCacheMatch = """
        cached.root_id = scope.root_id AND cached.series_key = scope.series_key
            AND cached.member_keys = scope.member_keys AND cached.member_works = scope.member_works
            AND cached.reported_volumes = scope.reported_volumes
        """;

    private sealed record AvailabilityScope(string Root, string Series, int ReportedVolumes, string MemberKeys, string MemberWorks);
    private sealed record AvailabilityMetrics(int Identified, int Owned, int Readable, int Missing, int Unavailable, int Unresolved,
        bool AllMapped, int VolumeSlots, long? PageSum);
    private sealed record AvailabilityRefresh(AvailabilityScope Scope, AvailabilityMetrics Metrics, string WorkKeys);

    // Resolve the same identities as AddWorkKey for the selected published cohorts.
    // The numeric scope ID keeps all joins and aggregates local to their original cohort.
    private static readonly string PublishedChapterBatchSql = $$"""
        WITH RECURSIVE batch_scopes AS MATERIALIZED (
            SELECT key AS scope_id, value ->> 'Root' AS root_id, value ->> 'Series' AS series_key,
                value ->> 'ReportedVolumes' AS reported_volumes, value ->> 'MemberKeys' AS member_keys,
                value ->> 'MemberWorks' AS member_works
            FROM json_each($missingScopes)
        ), identities AS MATERIALIZED (
            SELECT scope.*, {{MetadataIdForSeries("scope.root_id", "scope.series_key")}} AS metadata_id
            FROM batch_scopes scope
        ), batch_members AS MATERIALIZED (
            SELECT scope.scope_id, scope.root_id, member.value AS series_key
            FROM batch_scopes scope, json_each(scope.member_keys) member
        ), batch_work_keys AS MATERIALIZED (
            SELECT scope_id, lower(root_id) || '/' || series_key AS work_key FROM batch_members
            UNION SELECT scope_id, metadata_id FROM identities WHERE metadata_id IS NOT NULL
            UNION SELECT scope.scope_id, alias.previous_id FROM identities scope
                JOIN series_identity_alias alias ON alias.series_id = scope.metadata_id
            UNION SELECT scope.scope_id, alias.work_key FROM identities scope
                JOIN catalog_work_alias work ON work.work_key = COALESCE(scope.metadata_id, lower(scope.root_id) || '/' || scope.series_key)
                JOIN catalog_work_alias alias ON alias.work_id = work.work_id
        ), batch_dependencies AS (
            SELECT scope_id, work_key FROM batch_work_keys
            UNION SELECT scope.scope_id, work.value FROM batch_scopes scope, json_each(scope.member_works) work
        ), dependencies AS (
            SELECT scope_id, json_group_array(work_key) AS work_keys FROM batch_dependencies GROUP BY scope_id
        ), chapter_refs AS MATERIALIZED (
            SELECT work.scope_id, ref.* FROM batch_work_keys work JOIN chapter_reference ref USING (work_key)
        ), active_legacy_coverage AS MATERIALIZED (
            SELECT work.scope_id, evidence.* FROM batch_work_keys work JOIN canonical_legacy_coverage evidence USING (work_key)
        ), batch_files AS MATERIALIZED (
            SELECT member.scope_id, f.id, f.root_id, f.series_key, f.content_id, f.volume_hint, f.chapter_hint, f.extension,
                (1 {{LibraryVisibility}}) AS published
            FROM batch_members member
            CROSS JOIN library_file_numbered f ON f.root_id = member.root_id AND f.series_key = member.series_key
            WHERE f.content_id IS NOT NULL
        ), filter_files AS MATERIALIZED (
            SELECT * FROM batch_files WHERE published
        ), readable AS MATERIALIZED (
            SELECT DISTINCT f.scope_id, f.content_id FROM filter_files f JOIN library_root r ON r.id = f.root_id
            WHERE {{ReadableLocation}}
        ), batch_volume_links AS MATERIALIZED (
            SELECT member.scope_id, f.chapter, MIN(f.volume) AS volume FROM batch_members member
            JOIN chapter_volume_link f ON f.root_id = member.root_id AND f.series_key = member.series_key
            GROUP BY member.scope_id, f.chapter HAVING COUNT(DISTINCT f.volume) = 1
        ), indexed_chapters AS MATERIALIZED (
            {{IndexedChapterRows("batch_files", "f.scope_id, f.content_id, f.published", "1")}}
        ), coverage AS MATERIALIZED (
            SELECT DISTINCT chapter.scope_id, chapter.content_id, COALESCE(link.volume, chapter.volume) AS volume, chapter.chapter
            FROM indexed_chapters chapter LEFT JOIN batch_volume_links link ON link.scope_id = chapter.scope_id
                AND chapter.volume = '' AND link.chapter = chapter.chapter
            WHERE EXISTS (
                SELECT 1 FROM filter_files file WHERE file.scope_id = chapter.scope_id AND file.content_id = chapter.content_id)
        ), volume_archives AS MATERIALIZED (
            -- The grouped coverage is already distinct. More than one chapter/volume row
            -- identifies a volume archive, including archives with cross-volume coverage.
            SELECT file.scope_id, file.content_id FROM batch_files file
            WHERE file.volume_hint IS NOT NULL AND file.chapter_hint IS NULL AND NOT EXISTS (
                SELECT 1 FROM coverage c WHERE c.scope_id = file.scope_id AND c.content_id = file.content_id AND c.volume <> file.volume_hint)
            UNION SELECT scope_id, content_id FROM coverage GROUP BY scope_id, content_id HAVING COUNT(*) > 1
        ), labels AS MATERIALIZED (
            SELECT scope_id, volume, chapter FROM coverage
            UNION SELECT work.scope_id, manifest.volume, chapter.value FROM batch_work_keys work
                JOIN edition_volume_manifest manifest USING (work_key), json_each(manifest.chapters) chapter
            UNION SELECT scope_id, volume, chapter FROM batch_volume_links
            UNION SELECT ref.scope_id, COALESCE(link.volume, ref.volume), ref.label
                FROM chapter_refs ref JOIN chapter_publication_declaration declaration ON declaration.reference_id = ref.id
                LEFT JOIN batch_volume_links link ON ref.scope_id = link.scope_id AND ref.volume = '' AND ref.source = '' AND ref.label = link.chapter
                WHERE declaration.active
        ), {{ChapterTupleQueries(batched: true)}}
        """;

    private static readonly string AvailabilityBatchSql = PublishedChapterBatchSql + $$"""
        , {{ChapterAssetQueries(batched: true)}},
        catalog AS MATERIALIZED (
            SELECT label.scope_id, label.volume, label.chapter, tuple.canonical_id,
                MIN(asset.content_id IS NULL) AS missing, MAX(readable.content_id IS NOT NULL) AS readable
            FROM labels label
            LEFT JOIN chapter_tuples tuple ON tuple.scope_id = label.scope_id AND tuple.volume = label.volume AND tuple.label = label.chapter
            LEFT JOIN chapter_assets asset ON asset.scope_id = tuple.scope_id AND asset.canonical_id = tuple.canonical_id
            LEFT JOIN readable ON readable.scope_id = asset.scope_id AND readable.content_id = asset.content_id
            GROUP BY label.scope_id, label.volume, label.chapter
        ), logical_chapters AS MATERIALIZED (
            SELECT scope_id, canonical_id, MIN(missing) AS missing, MAX(readable) AS readable
            FROM catalog WHERE canonical_id IS NOT NULL GROUP BY scope_id, canonical_id
        ), counts AS (
            SELECT scope_id, COUNT(*) AS identified, COUNT(*) FILTER (WHERE NOT missing) AS owned,
                COUNT(*) FILTER (WHERE readable) AS readable, COUNT(*) FILTER (WHERE missing) AS missing,
                COUNT(*) FILTER (WHERE NOT missing AND NOT readable) AS unavailable
            FROM logical_chapters GROUP BY scope_id
        ), unresolved AS (
            SELECT scope_id, COUNT(*) AS unresolved FROM (
                SELECT DISTINCT ref.scope_id, member.canonical_id AS identity
                FROM chapter_refs ref JOIN chapter_edition_member member ON member.reference_id = ref.id
                WHERE NOT EXISTS (SELECT 1 FROM logical_chapters active
                    WHERE active.scope_id = ref.scope_id AND active.canonical_id = member.canonical_id)
                UNION ALL
                SELECT chapter.scope_id, json_array(chapter.volume, chapter.chapter) FROM catalog chapter
                WHERE chapter.canonical_id IS NULL AND NOT EXISTS (
                    SELECT 1 FROM chapter_edition_member member JOIN chapter_refs ref ON ref.id = member.reference_id
                    WHERE ref.scope_id = chapter.scope_id AND member.volume = chapter.volume AND member.label = chapter.chapter)
            ) GROUP BY scope_id
        ), filter_chapters AS MATERIALIZED (
            SELECT DISTINCT scope_id, content_id, volume, chapter FROM indexed_chapters WHERE published
        ), filter_content AS MATERIALIZED (
            SELECT files.scope_id, files.content_id, MIN(files.volume_hint) AS volume,
                COUNT(DISTINCT files.volume_hint) = 1 AND COUNT(files.volume_hint) = COUNT(*) AS has_volume,
                EXISTS (SELECT 1 FROM filter_chapters chapter WHERE chapter.scope_id = files.scope_id AND chapter.content_id = files.content_id) AS mapped
            FROM filter_files files GROUP BY files.scope_id, files.content_id
        ), filter_volumes AS (
            SELECT DISTINCT file.scope_id, file.volume_hint AS volume
            FROM filter_files file WHERE file.volume_hint IS NOT NULL AND file.chapter_hint IS NULL
                AND NOT EXISTS (SELECT 1 FROM filter_chapters chapter WHERE chapter.scope_id = file.scope_id
                    AND chapter.content_id = file.content_id AND chapter.volume <> file.volume_hint)
        ), volume_slots AS (
            SELECT volume.scope_id, COUNT(*) AS slots FROM filter_volumes volume JOIN batch_scopes scope USING (scope_id)
            WHERE CAST(CAST(volume.volume AS INTEGER) AS TEXT) = volume.volume
                AND CAST(volume.volume AS INTEGER) BETWEEN 1 AND scope.reported_volumes
            GROUP BY volume.scope_id
        ), repeated_labels AS (
            SELECT scope_id FROM filter_chapters GROUP BY scope_id, chapter HAVING COUNT(DISTINCT content_id) > 1
        ), pages AS (
            SELECT content.scope_id,
                CASE WHEN COUNT(*) = COUNT(NULLIF(c.archive_page_count, 0)) AND (
                    COUNT(*) = 1 OR (MIN(content.mapped) AND content.scope_id NOT IN (SELECT scope_id FROM repeated_labels))
                    OR (NOT MAX(content.mapped) AND MIN(content.has_volume) AND COUNT(DISTINCT content.volume) = COUNT(*))
                ) THEN SUM(c.archive_page_count) END AS page_sum
            FROM filter_content content JOIN library_content c ON c.id = content.content_id GROUP BY content.scope_id
        )
        SELECT scope.root_id, scope.series_key, scope.reported_volumes, scope.member_keys, scope.member_works,
            COALESCE(counts.identified, 0), COALESCE(counts.owned, 0), COALESCE(counts.readable, 0), COALESCE(counts.missing, 0),
            COALESCE(counts.unavailable, 0), COALESCE(unresolved.unresolved, 0), NOT EXISTS (
                SELECT 1 FROM filter_content content WHERE content.scope_id = scope.scope_id AND NOT content.mapped),
            COALESCE(volume_slots.slots, 0), pages.page_sum, dependencies.work_keys
        FROM batch_scopes scope
        JOIN dependencies USING (scope_id)
        LEFT JOIN counts USING (scope_id)
        LEFT JOIN unresolved USING (scope_id)
        LEFT JOIN volume_slots USING (scope_id)
        LEFT JOIN pages USING (scope_id);
        """;

    private sealed class ChapterAvailabilityCache(SqliteConnection database)
    {
        private readonly long dataVersion = ReadListingDataVersion(database);
        private readonly List<AvailabilityRefresh> refreshed = [];
        public bool HasPending => refreshed.Count != 0;

        public void Bind(SqliteCommand listing, string seriesQuery, string selection)
        {
            listing.CommandText = seriesQuery + CoverageCandidates(selection) + """
                SELECT scope.root_id, scope.series_key, scope.reported_volumes, scope.member_keys, scope.member_works
                FROM coverage_candidates scope
                LEFT JOIN chapter_availability_summary cached ON
                """ + " " + AvailabilityCacheMatch + " WHERE cached.id IS NULL;";
            var missing = new List<AvailabilityScope>();
            using (var rows = listing.ExecuteReader())
                while (rows.Read()) missing.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2), rows.GetString(3), rows.GetString(4)));

            if (missing.Count > 0) ProjectMissing(listing.Transaction, missing);
            // Only misses are transferred as parameters. Warm filters join
            // indexed persistent rows directly; no chapter projection is executed.
            listing.Parameters.AddWithValue("$freshChapterMetrics", JsonSerializer.Serialize(refreshed.Select(value => new
            {
                root = value.Scope.Root, series = value.Scope.Series,
                owned = value.Metrics.Owned, identified = value.Metrics.Identified, missing = value.Metrics.Missing,
                unavailable = value.Metrics.Unavailable, unresolved = value.Metrics.Unresolved,
                volumeSlots = value.Metrics.VolumeSlots, allMapped = value.Metrics.AllMapped, pageSum = value.Metrics.PageSum,
            })));
        }

        private void ProjectMissing(SqliteTransaction? snapshot, List<AvailabilityScope> missing)
        {
            using var command = database.CreateCommand();
            command.Transaction = snapshot;
            command.CommandText = AvailabilityBatchSql;
            command.Parameters.AddWithValue("$missingScopes", JsonSerializer.Serialize(missing));
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                var scope = new AvailabilityScope(rows.GetString(0), rows.GetString(1), rows.GetInt32(2), rows.GetString(3), rows.GetString(4));
                var metrics = new AvailabilityMetrics(rows.GetInt32(5), rows.GetInt32(6), rows.GetInt32(7), rows.GetInt32(8),
                    rows.GetInt32(9), rows.GetInt32(10), rows.GetBoolean(11), rows.GetInt32(12),
                    rows.IsDBNull(13) ? null : rows.GetInt64(13));
                refreshed.Add(new(scope, metrics, rows.GetString(14)));
            }
        }

        public void Save()
        {
            if (!HasPending) return;
            var timeout = database.DefaultTimeout;
            database.DefaultTimeout = 1;
            try
            {
                using var transaction = database.BeginTransaction(deferred: false);
                // Never install a summary from a snapshot superseded by a writer.
                // The completed response itself still uses its consistent snapshot.
                if (dataVersion != ReadListingDataVersion(database, transaction)) return;
                using var command = database.CreateCommand();
                command.Transaction = transaction;
                command.Parameters.AddWithValue("$summaries", JsonSerializer.Serialize(refreshed));
                command.Parameters.AddWithValue("$refreshedAt", DateTimeOffset.UtcNow);
                command.CommandText = """
                    DELETE FROM chapter_availability_summary WHERE (root_id, series_key) IN (
                        SELECT value ->> '$.Scope.Root', value ->> '$.Scope.Series' FROM json_each($summaries)
                    );
                    INSERT INTO chapter_availability_summary(root_id, series_key, member_keys, member_works, reported_volumes,
                        identified_count, owned_count, readable_count, missing_count, unavailable_count, unresolved_count,
                        all_chapters_mapped, volume_slots, page_sum, refreshed_at)
                    SELECT value ->> '$.Scope.Root', value ->> '$.Scope.Series', value ->> '$.Scope.MemberKeys',
                        value ->> '$.Scope.MemberWorks', value ->> '$.Scope.ReportedVolumes', value ->> '$.Metrics.Identified',
                        value ->> '$.Metrics.Owned', value ->> '$.Metrics.Readable', value ->> '$.Metrics.Missing',
                        value ->> '$.Metrics.Unavailable', value ->> '$.Metrics.Unresolved', value ->> '$.Metrics.AllMapped',
                        value ->> '$.Metrics.VolumeSlots', value ->> '$.Metrics.PageSum', $refreshedAt
                    FROM json_each($summaries);
                    INSERT INTO chapter_availability_dependency(summary_id, work_key)
                    SELECT summary.id, work.value FROM json_each($summaries) item
                    JOIN chapter_availability_summary summary ON summary.root_id = item.value ->> '$.Scope.Root'
                        AND summary.series_key = item.value ->> '$.Scope.Series'
                    JOIN json_each(item.value ->> '$.WorkKeys') work;
                    """;
                command.ExecuteNonQuery();
                transaction.Commit();
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            {
                // A busy writer leaves the entry invalidated, not stale.
            }
            finally { database.DefaultTimeout = timeout; }
        }
    }
}
