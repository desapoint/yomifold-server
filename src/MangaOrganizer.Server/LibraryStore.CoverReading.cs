using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private readonly record struct CoverReadingGroup(Guid RootId, string RootKey, string SeriesKey, int Chapters, int Volumes, bool Started,
        string MemberKeys, string? PublicationStatus, string MemberWorks);

    private const string CoverReadingJoin = """
         LEFT JOIN cover_reading_summary reading ON reading.root_id = candidate.root_id
            AND reading.series_key = candidate.series_key AND reading.owner_id = $readingOwner
        """;

    private static string CoverReadingFields => $$"""
        candidate.total_chapters, candidate.total_volumes, CASE WHEN reading.id IS NULL THEN {{SeriesStarted}} END,
        CASE WHEN reading.id IS NULL THEN (SELECT json_group_array(member.series_key ORDER BY member.series_key)
            FROM published_members member
            WHERE member.root_id = candidate.root_id AND member.library_key = candidate.series_key) END, candidate.status,
        CASE WHEN reading.id IS NULL THEN (
            WITH works AS (
                SELECT DISTINCT member.work_key FROM published_members member
                WHERE member.root_id = candidate.root_id AND member.library_key = candidate.series_key AND member.work_key IS NOT NULL
            )
            SELECT json_group_array(work_key) FROM (
                SELECT work_key FROM works
                UNION SELECT alias.previous_id FROM works JOIN series_identity_alias alias ON alias.series_id = works.work_key
            )
        ) END
        """;

    private static string CoverReadingResultFields => """
        reading.status, reading.unit, reading.read_count, reading.total_count,
        """ + " " + CoverReadingFields;

    private static CoverReadingProgress? ReadCoverReadingSummary(SqliteDataReader rows, int field) =>
        rows.IsDBNull(field) ? null : new(rows.GetString(field), ReadText(rows, field + 1), rows.GetInt64(field + 2), rows.GetInt64(field + 3));

    private static CoverReadingGroup ReadCoverReadingGroup(SqliteDataReader rows, int field) =>
        new(rows.GetGuid(0), rows.GetString(0), rows.GetString(1), ReadInt(rows, field) ?? 0, ReadInt(rows, field + 1) ?? 0,
            rows.GetBoolean(field + 2), rows.GetString(field + 3), ReadText(rows, field + 4), rows.GetString(field + 5));

    private const string CoverReadingStatusFilter = """
         AND (reading.status = $readingStatus OR reading.id IS NULL AND
              lower(candidate.root_id) || '/' || candidate.series_key IN (SELECT value FROM json_each($readingMatches)))
        """;

    // An untouched, chapter-only cohort needs the exact resolved denominator,
    // not the full owner completion/asset projection. Use the same batched
    // published labels and canonical tuple resolution as availability. The
    // guards deliberately leave anything with possible owner evidence, volume
    // archives, or edition/reader alignment to ReadCoverProgress unchanged.
    private static string UnstartedCoverReadingBatchSql => PublishedChapterBatchSql + """
        , denominators AS (
            SELECT label.scope_id, COUNT(DISTINCT tuple.canonical_id) AS total
            FROM labels label JOIN chapter_tuples tuple ON tuple.scope_id = label.scope_id
                AND tuple.volume = label.volume AND tuple.label = label.chapter
            GROUP BY label.scope_id
        )
        SELECT scope.root_id, scope.series_key, COALESCE(denominators.total, 0), dependencies.work_keys
        FROM batch_scopes scope JOIN dependencies USING(scope_id)
        LEFT JOIN denominators USING(scope_id)
        WHERE EXISTS (SELECT 1 FROM indexed_chapters chapter WHERE chapter.scope_id = scope.scope_id AND chapter.published)
            AND NOT EXISTS (SELECT 1 FROM filter_files file WHERE file.scope_id = scope.scope_id AND file.volume_hint IS NOT NULL)
            AND NOT EXISTS (SELECT 1 FROM indexed_chapters chapter WHERE chapter.scope_id = scope.scope_id AND chapter.published AND chapter.volume <> '')
            AND NOT EXISTS (SELECT 1 FROM batch_volume_links link WHERE link.scope_id = scope.scope_id)
            AND NOT EXISTS (SELECT 1 FROM batch_work_keys work JOIN edition_volume_manifest manifest USING(work_key)
                WHERE work.scope_id = scope.scope_id)
            AND NOT EXISTS (SELECT 1 FROM chapter_refs ref JOIN chapter_edition_member member ON member.reference_id = ref.id
                WHERE ref.scope_id = scope.scope_id)
            AND NOT EXISTS (SELECT 1 FROM chapter_refs ref JOIN reader_chapter_alignment alignment ON alignment.chapter_id = ref.id
                WHERE ref.scope_id = scope.scope_id)
            AND NOT EXISTS (SELECT 1 FROM filter_files file JOIN reading_progress progress ON progress.content_id = file.content_id
                WHERE file.scope_id = scope.scope_id AND progress.owner_id = $owner)
            AND NOT EXISTS (SELECT 1 FROM chapter_refs ref JOIN canonical_chapter_state state
                ON state.chapter_id IN (ref.id, ref.canonical_id)
                WHERE ref.scope_id = scope.scope_id AND state.owner_id = $owner)
            AND NOT EXISTS (SELECT 1 FROM batch_work_keys work JOIN volume_completion volume USING(work_key)
                WHERE work.scope_id = scope.scope_id AND volume.owner_id = $owner);
        """;

    private sealed class CoverReadingCache(SqliteConnection database, Guid owner)
    {
        private readonly long dataVersion = ReadListingDataVersion(database);
        private readonly Dictionary<(Guid Root, string Series), (CoverReadingProgress Progress, string[] WorkKeys)> calculated = [];

        public void ProjectUnstarted(SqliteCommand listing, IEnumerable<CoverReadingGroup> groups)
        {
            var scopes = groups.Where(group => !group.Started
                    && !calculated.ContainsKey((group.RootId, group.SeriesKey)))
                .Select(group => new AvailabilityScope(group.RootKey, group.SeriesKey,
                    group.Volumes, group.MemberKeys, group.MemberWorks)).Distinct().ToArray();
            if (scopes.Length == 0) return;
            using var command = database.CreateCommand();
            command.Transaction = listing.Transaction;
            command.CommandText = UnstartedCoverReadingBatchSql;
            command.Parameters.AddWithValue("$missingScopes", JsonSerializer.Serialize(scopes));
            command.Parameters.AddWithValue("$owner", owner);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                var key = (rows.GetGuid(0), rows.GetString(1));
                var workKeys = JsonSerializer.Deserialize<string[]>(rows.GetString(3))!;
                calculated.Add(key, (new("unstarted", "chapters", 0, rows.GetInt64(2)), workKeys));
            }
        }

        public string BindStatusFilter(SqliteCommand command, string query, string filter, string? status)
        {
            if (status is not ("reading" or "waiting" or "completed")) return filter;

            command.CommandText = query + " SELECT candidate.root_id, candidate.series_key, " + CoverReadingFields + filter
                + " AND reading.id IS NULL";
            var groups = new List<CoverReadingGroup>();
            using (var rows = command.ExecuteReader())
                while (rows.Read()) groups.Add(ReadCoverReadingGroup(rows, 2));

            ProjectUnstarted(command, groups);
            var matches = new List<string>();
            foreach (var group in groups)
                if (Get(command, group).Status == status) matches.Add($"{group.RootId:D}/{group.SeriesKey}");

            command.Parameters.AddWithValue("$readingStatus", status);
            command.Parameters.AddWithValue("$readingMatches", JsonSerializer.Serialize(matches));
            return filter + CoverReadingStatusFilter;
        }

        public CoverReadingProgress Get(SqliteCommand listing, CoverReadingGroup group)
        {
            var key = (group.RootId, group.SeriesKey);
            if (calculated.TryGetValue(key, out var previous)) return previous.Progress;

            using var command = database.CreateCommand();
            command.Transaction = listing.Transaction;
            command.Parameters.AddWithValue("$root", group.RootId);
            command.Parameters.AddWithValue("$series", group.SeriesKey);
            command.Parameters.AddWithValue("$seriesKeys", group.MemberKeys);
            command.Parameters.AddWithValue("$owner", owner);
            AddWorkKey(command, group.RootId);
            var progress = ReadCoverProgress(command, group.Chapters, group.Volumes, group.Started, group.PublicationStatus);
            var workKeys = JsonSerializer.Deserialize<string[]>((string)command.Parameters["$workKeys"].Value!)!
                .Concat(JsonSerializer.Deserialize<string[]>(group.MemberWorks)!).Distinct(StringComparer.Ordinal).ToArray();
            calculated.Add(key, (progress, workKeys));
            return progress;
        }

        public bool HasPending => calculated.Count != 0;

        public void Save()
        {
            if (!HasPending) return;

            // Persist only if no writer committed after we started reading this snapshot.
            var timeout = database.DefaultTimeout;
            database.DefaultTimeout = 1;
            try
            {
                using var transaction = database.BeginTransaction(deferred: false);
                if (dataVersion != ReadListingDataVersion(database, transaction)) return;

                using var command = database.CreateCommand();
                command.Transaction = transaction;
                command.Parameters.AddWithValue("$owner", owner);
                foreach (var (key, value) in calculated)
                {
                    command.CommandText = """
                        INSERT INTO cover_reading_summary(root_id, series_key, owner_id, status, unit, read_count, total_count)
                        VALUES ($root, $series, $owner, $status, $unit, $read, $total)
                        RETURNING id;
                        """;
                    command.Parameters.AddWithValue("$root", key.Root);
                    command.Parameters.AddWithValue("$series", key.Series);
                    command.Parameters.AddWithValue("$status", value.Progress.Status);
                    command.Parameters.AddWithValue("$unit", (object?)value.Progress.Unit ?? DBNull.Value);
                    command.Parameters.AddWithValue("$read", value.Progress.Read);
                    command.Parameters.AddWithValue("$total", value.Progress.Total);
                    var summary = (long)command.ExecuteScalar()!;
                    command.CommandText = """
                        INSERT INTO cover_reading_dependency(summary_id, work_key)
                        SELECT $summary, value FROM json_each($works);
                        """;
                    command.Parameters.AddWithValue("$summary", summary);
                    command.Parameters.AddWithValue("$works", JsonSerializer.Serialize(value.WorkKeys));
                    command.ExecuteNonQuery();
                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("$owner", owner);
                }
                transaction.Commit();
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            {
                // The response already has a consistent snapshot. A later request can fill the cache.
            }
            finally
            {
                database.DefaultTimeout = timeout;
            }
        }

    }

    private static long ReadListingDataVersion(SqliteConnection database, SqliteTransaction? transaction = null)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA main.data_version;";
        return (long)command.ExecuteScalar()!;
    }

    private static void SaveListingCaches(SqliteTransaction snapshot, CoverReadingCache? reading, ChapterAvailabilityCache? availability)
    {
        if (reading?.HasPending != true && availability?.HasPending != true) return;
        snapshot.Commit();
        reading?.Save();
        availability?.Save();
    }

    private static CoverReadingProgress ReadCoverProgress(SqliteCommand command, int totalChapters,
        int totalVolumes, bool started, string? publicationStatus)
    {
        var view = ReadDefaultInventoryView(command, totalChapters, totalVolumes);
        string? unit = view == "files" ? null : view;
        BindCoverChapterCatalog(command, totalChapters);
        if (!started)
        {
            // Cold listings can contain many untouched works. They only need their own
            // progress denominator and never need a local completion check.
            if (view == "volumes")
            {
                var (read, total) = totalVolumes > 0 ? (0L, (long)totalVolumes) : ReadVolumeProgress(command, totalChapters, totalVolumes);
                return new("unstarted", unit, read, total);
            }
            if (view != "chapters") return new("unstarted", unit, 0, 0);
            var unread = ReadCoverChapterProgress(command, checkUnresolved: false);
            return new("unstarted", unit, unread.Read, unread.Total);
        }
        var chapters = ReadCoverChapterProgress(command, checkUnresolved: true);
        (long Read, long Total) counts = view switch
        {
            "chapters" => (chapters.Read, chapters.Total),
            "volumes" => ReadVolumeProgress(command, totalChapters, totalVolumes),
            _ => ReadFileProgress(command),
        };
        if (view != "chapters" && chapters.Total > 0 &&
            (totalChapters > 0 && chapters.Total == totalChapters && chapters.Read == chapters.Total || counts.Read == 0 && chapters.Read > 0))
        {
            unit = "chapters";
            counts = (chapters.Read, chapters.Total);
        }

        var continuing = publicationStatus?.Trim().Replace(' ', '_').ToUpperInvariant()
            is "RELEASING" or "CURRENTLY_RELEASING" or "ONGOING" or "CONTINUING" or "HIATUS";
        // The reported count is not a denominator or proof of publication completeness.
        // A larger report is a conservative reason not to announce caught-up progress;
        // a smaller report never clips observed reading records.
        var knownRead = chapters.Total == 0 || chapters.Read == chapters.Total;
        var possibleShortfall = chapters.Total > 0 && totalChapters > chapters.Total;
        var readAll = counts.Total > 0 && counts.Read == counts.Total && knownRead && !possibleShortfall
            && !chapters.HasUnresolved && (unit == "chapters" && chapters.Total > 0
                || ReadLocalReleasesComplete(command, totalChapters));
        var status = readAll
            ? continuing ? "waiting" : "completed"
            : "reading";
        return new(status, unit, counts.Read, counts.Total);
    }

    private static (long Read, long Total, bool HasUnresolved) ReadCoverChapterProgress(SqliteCommand command, bool checkUnresolved)
    {
        command.CommandText = ChapterCatalog(true, progressOnly: true) + $$"""
            SELECT COUNT(*) FILTER (WHERE resolved AND completed), COUNT(*) FILTER (WHERE resolved),
                {{(checkUnresolved ? ChapterUnresolvedCount : "0")}}
            FROM catalog_logical;
            """;
        using var rows = command.ExecuteReader();
        rows.Read();
        return (rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2) != 0);
    }

    private static void BindCoverChapterCatalog(SqliteCommand command, int released)
    {
        if (!command.Parameters.Contains("$released"))
            command.Parameters.AddWithValue("$released", released);
    }

    private static bool ReadLocalReleasesComplete(SqliteCommand command, int released)
    {
        BindCoverChapterCatalog(command, released);
        command.CommandText = ChapterCatalog(true, progressOnly: true, includeManualCompletion: true) + $$"""
            , covered AS (SELECT * FROM coverage),
            archives_by_volume AS ({{GroupVolumeArchives}}), local_files AS (
                SELECT DISTINCT f.content_id FROM library_file f
                WHERE f.root_id = $root AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}}
            )
            SELECT EXISTS (SELECT 1 FROM local_files) AND NOT EXISTS (
                SELECT 1 FROM local_files file
                LEFT JOIN reading_progress progress ON progress.content_id = file.content_id AND progress.owner_id = $owner
                WHERE (NOT COALESCE((
                    SELECT MIN(COALESCE(mark.completed, progress.completed, 0))
                    FROM archives_by_volume archive LEFT JOIN volume_marks mark USING(volume)
                    WHERE archive.content_id = file.content_id
                ), progress.completed, 0) AND NOT EXISTS(SELECT 1 FROM coverage c WHERE c.content_id = file.content_id))
                    OR EXISTS (
                        SELECT 1 FROM coverage c JOIN catalog chapter ON chapter.volume = c.volume AND chapter.chapter = c.chapter
                        WHERE c.content_id = file.content_id AND NOT COALESCE(chapter.manual_completed, progress.completed, 0))
            );
            """;
        return (long)command.ExecuteScalar()! != 0;
    }

    private static (long, long) ReadVolumeProgress(SqliteCommand command, int totalChapters, int totalVolumes)
    {
        BindCoverChapterCatalog(command, totalChapters);
        command.CommandText = VolumeStatusCatalog(true, progressOnly: true) + """
            SELECT COALESCE(SUM(completed), 0), COUNT(*)
            FROM volume_status WHERE $totalVolumes = 0 OR CAST(CAST(volume AS INTEGER) AS TEXT) = volume
                AND CAST(volume AS INTEGER) BETWEEN 1 AND $totalVolumes;
            """;
        using var rows = command.ExecuteReader();
        rows.Read();
        return (rows.GetInt64(0), totalVolumes > 0 ? totalVolumes : rows.GetInt64(1));
    }

    private static (long, long) ReadFileProgress(SqliteCommand command)
    {
        command.CommandText = "WITH readable AS (" + ReadableGroupFiles + SeriesVisibility(true) + """
            )
            SELECT COUNT(DISTINCT CASE WHEN progress.completed THEN readable.content_id END), COUNT(DISTINCT readable.content_id)
            FROM readable LEFT JOIN reading_progress progress ON progress.content_id = readable.content_id AND progress.owner_id = $owner;
            """;
        using var rows = command.ExecuteReader();
        rows.Read();
        return (rows.GetInt64(0), rows.GetInt64(1));
    }
}
