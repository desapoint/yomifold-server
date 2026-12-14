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

    // Retain the existing volume/page fallback semantics, calculated at refresh
    // time rather than on every query. The numerator remains independent of the
    // reported chapter count. Use the same published files and IndexedChapterRows
    // as the previous grouped filter implementation.
    private static string AvailabilityProjectionSql => ChapterCatalog(true, progressOnly: true) + $$"""
        , filter_files AS MATERIALIZED (
            SELECT f.id, f.root_id, f.series_key, f.content_id, f.volume_hint, f.chapter_hint
            FROM library_file_numbered f
            WHERE f.root_id = $root AND {{GroupSeriesKeys}} AND f.content_id IS NOT NULL
                {{LibraryVisibility}}
        ), filter_chapters AS MATERIALIZED (
            {{IndexedChapterRows("filter_files", "f.content_id", "1")}}
        ), filter_content AS MATERIALIZED (
            SELECT files.content_id, MIN(files.volume_hint) AS volume,
                COUNT(DISTINCT files.volume_hint) = 1 AND COUNT(files.volume_hint) = COUNT(*) AS has_volume,
                EXISTS (SELECT 1 FROM filter_chapters chapter WHERE chapter.content_id = files.content_id) AS mapped
            FROM filter_files files GROUP BY files.content_id
        ), filter_volumes AS (
            SELECT DISTINCT file.volume_hint AS volume
            FROM filter_files file WHERE file.volume_hint IS NOT NULL AND file.chapter_hint IS NULL
                AND NOT EXISTS (SELECT 1 FROM filter_chapters chapter WHERE chapter.content_id = file.content_id
                    AND chapter.volume <> file.volume_hint)
        )
        SELECT {{ChapterAvailabilityFields}},
            NOT EXISTS (SELECT 1 FROM filter_content content WHERE NOT content.mapped),
            (SELECT COUNT(*) FROM filter_volumes volume
                WHERE CAST(CAST(volume.volume AS INTEGER) AS TEXT) = volume.volume
                    AND CAST(volume.volume AS INTEGER) BETWEEN 1 AND $reportedVolumes),
            (SELECT CASE WHEN COUNT(*) = COUNT(NULLIF(c.archive_page_count, 0)) AND (
                COUNT(*) = 1 OR (
                    MIN(content.mapped) AND NOT EXISTS (
                        SELECT 1 FROM filter_chapters label GROUP BY label.chapter HAVING COUNT(DISTINCT label.content_id) > 1
                    )
                ) OR (NOT MAX(content.mapped) AND MIN(content.has_volume) AND COUNT(DISTINCT content.volume) = COUNT(*))
            ) THEN SUM(c.archive_page_count) END
            FROM filter_content content JOIN library_content c ON c.id = content.content_id)
        FROM catalog_logical;
        """;

    private sealed class ChapterAvailabilityCache(SqliteConnection database)
    {
        private readonly long dataVersion = ReadListingDataVersion(database);
        private readonly List<(AvailabilityScope Scope, AvailabilityMetrics Metrics, string[] WorkKeys)> refreshed = [];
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

            // The six availability aggregates are shared with the live detail
            // summary. No completion/preference/history data is written here.
            using var projection = database.CreateCommand();
            projection.Transaction = listing.Transaction;
            projection.CommandText = AvailabilityProjectionSql;
            foreach (var scope in missing)
            {
                using var command = database.CreateCommand();
                command.Transaction = listing.Transaction;
                command.Parameters.AddWithValue("$root", scope.Root);
                command.Parameters.AddWithValue("$series", scope.Series);
                command.Parameters.AddWithValue("$seriesKeys", scope.MemberKeys);
                AddWorkKey(command, Guid.Parse(scope.Root));
                command.Parameters.AddWithValue("$owner", Guid.Empty);
                command.Parameters.AddWithValue("$reportedVolumes", scope.ReportedVolumes);
                if (projection.Parameters.Count == 0)
                {
                    foreach (SqliteParameter parameter in command.Parameters)
                        projection.Parameters.AddWithValue(parameter.ParameterName, parameter.Value ?? DBNull.Value);
                    projection.Prepare();
                }
                else
                {
                    foreach (SqliteParameter parameter in projection.Parameters)
                        parameter.Value = command.Parameters.Contains(parameter.ParameterName)
                            ? command.Parameters[parameter.ParameterName].Value ?? DBNull.Value : DBNull.Value;
                }
                AvailabilityMetrics metrics;
                using (var rows = projection.ExecuteReader())
                {
                    rows.Read();
                    metrics = new(rows.GetInt32(0), rows.GetInt32(1), rows.GetInt32(2), rows.GetInt32(3),
                        rows.GetInt32(4), rows.GetInt32(5), rows.GetBoolean(6), rows.GetInt32(7),
                        rows.IsDBNull(8) ? null : rows.GetInt64(8));
                }
                var works = JsonSerializer.Deserialize<string[]>((string)command.Parameters["$workKeys"].Value!)!
                    .Concat(JsonSerializer.Deserialize<string[]>(scope.MemberWorks)!).Distinct(StringComparer.Ordinal).ToArray();
                refreshed.Add((scope, metrics, works));
            }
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
                foreach (var (scope, metrics, works) in refreshed)
                {
                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("$root", scope.Root);
                    command.Parameters.AddWithValue("$series", scope.Series);
                    command.CommandText = "DELETE FROM chapter_availability_summary WHERE root_id = $root AND series_key = $series;";
                    command.ExecuteNonQuery();
                    command.CommandText = """
                        INSERT INTO chapter_availability_summary(root_id, series_key, member_keys, member_works, reported_volumes,
                            identified_count, owned_count, readable_count, missing_count, unavailable_count, unresolved_count,
                            all_chapters_mapped, volume_slots, page_sum, refreshed_at)
                        VALUES ($root, $series, $members, $memberWorks, $volumes, $identified, $owned, $readable, $missing,
                            $unavailable, $unresolved, $mapped, $slots, $pages, $refreshedAt) RETURNING id;
                        """;
                    command.Parameters.AddWithValue("$members", scope.MemberKeys);
                    command.Parameters.AddWithValue("$memberWorks", scope.MemberWorks);
                    command.Parameters.AddWithValue("$volumes", scope.ReportedVolumes);
                    command.Parameters.AddWithValue("$identified", metrics.Identified);
                    command.Parameters.AddWithValue("$owned", metrics.Owned);
                    command.Parameters.AddWithValue("$readable", metrics.Readable);
                    command.Parameters.AddWithValue("$missing", metrics.Missing);
                    command.Parameters.AddWithValue("$unavailable", metrics.Unavailable);
                    command.Parameters.AddWithValue("$unresolved", metrics.Unresolved);
                    command.Parameters.AddWithValue("$mapped", metrics.AllMapped);
                    command.Parameters.AddWithValue("$slots", metrics.VolumeSlots);
                    command.Parameters.AddWithValue("$pages", (object?)metrics.PageSum ?? DBNull.Value);
                    command.Parameters.AddWithValue("$refreshedAt", DateTimeOffset.UtcNow);
                    var summary = (long)command.ExecuteScalar()!;
                    command.Parameters.AddWithValue("$summary", summary);
                    command.Parameters.AddWithValue("$works", JsonSerializer.Serialize(works));
                    command.CommandText = """
                        INSERT INTO chapter_availability_dependency(summary_id, work_key)
                        SELECT $summary, value FROM json_each($works);
                        """;
                    command.ExecuteNonQuery();
                }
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
