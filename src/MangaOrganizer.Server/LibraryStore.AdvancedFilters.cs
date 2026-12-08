using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record LibraryFilters(int? MinTotalChapters, int? MaxTotalChapters, int? MinAvailableChapters, int? MaxAvailableChapters,
    double? MinPagesPerChapter, double? MaxPagesPerChapter, string? Availability, string? PublicationStatus, string? Reading)
{
    public bool Active => MinTotalChapters.HasValue || MaxTotalChapters.HasValue || MinAvailableChapters.HasValue ||
        MaxAvailableChapters.HasValue || MinPagesPerChapter.HasValue || MaxPagesPerChapter.HasValue ||
        Availability is not null || PublicationStatus is not null || Reading is not null;
    public bool NeedsCoverage => MinAvailableChapters.HasValue || MaxAvailableChapters.HasValue || Availability is not null || NeedsPages;
    public bool NeedsPages => MinPagesPerChapter.HasValue || MaxPagesPerChapter.HasValue;

    public static bool TryParse(IQueryCollection query, out LibraryFilters filter)
    {
        var valid = true;
        int? Integer(string name)
        {
            if (!query.TryGetValue(name, out var value)) return null;
            if (value.Count == 1 && int.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out var result)
                && result is >= 0 and <= 100_000)
                return result;
            valid = false;
            return null;
        }
        double? Number(string name)
        {
            if (!query.TryGetValue(name, out var value)) return null;
            if (value.Count == 1 && double.TryParse(value[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var result)
                && result is >= 0 and <= 100_000)
                return result;
            valid = false;
            return null;
        }

        string? Value(string name) => query.TryGetValue(name, out var value) ? value.ToString() : null;
        var availability = Value("availability");
        var publicationStatus = Value("publicationStatus")?.ToUpperInvariant();
        var reading = Value("reading");
        filter = new(Integer("minTotalChapters"), Integer("maxTotalChapters"), Integer("minAvailableChapters"),
            Integer("maxAvailableChapters"), Number("minPagesPerChapter"), Number("maxPagesPerChapter"), availability, publicationStatus, reading);
        return valid && (availability is null or "complete" or "missing" or "unknown")
            && (publicationStatus is null or "FINISHED" or "RELEASING" or "NOT_YET_RELEASED" or "CANCELLED" or "HIATUS")
            && (reading is null or "started" or "not-started" or "reading" or "waiting" or "completed")
            && !(filter.MinTotalChapters > filter.MaxTotalChapters || filter.MinAvailableChapters > filter.MaxAvailableChapters ||
                filter.MinPagesPerChapter > filter.MaxPagesPerChapter);
    }
}

internal sealed partial class LibraryStore
{
    private const string SeriesTagFilter = """
        ($coverOnly = 0 OR candidate.has_cover)
        AND NOT EXISTS (SELECT 1 FROM json_each($includeTags) wanted
            WHERE NOT EXISTS (SELECT 1 FROM json_each(candidate.tags) tag
                WHERE tag_equals(json_extract(tag.value, '$.Name'), wanted.value)))
        AND NOT EXISTS (SELECT 1 FROM json_each(candidate.tags) tag
            JOIN json_each($excludeTags) excluded ON tag_equals(json_extract(tag.value, '$.Name'), excluded.value))
        """;

    private static void BindTagFilter(SqliteCommand command, SeriesFilters filters)
    {
        command.Parameters.AddWithValue("$coverOnly", filters.CoverOnly);
        command.Parameters.AddWithValue("$includeTags", JsonSerializer.Serialize(filters.IncludeTags));
        command.Parameters.AddWithValue("$excludeTags", JsonSerializer.Serialize(filters.ExcludeTags));
    }

    private static void RegisterTagMatch(SqliteConnection database) => database.CreateFunction<string?, string, bool>("tag_equals",
        (left, right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase), isDeterministic: true);

    // Keep the cheap metadata predicates identical in preselection and in the
    // final filter. They do not depend on chapter or reader-state projection.
    private const string ReportedSeriesFilter = """
         AND ($minTotalChapters IS NULL OR candidate.total_chapters >= $minTotalChapters)
         AND ($maxTotalChapters IS NULL OR candidate.total_chapters <= $maxTotalChapters)
         AND ($publicationStatus IS NULL OR replace(trim(candidate.status), ' ', '_') = $publicationStatus COLLATE NOCASE)
        """;

    private static string BindAdvancedFilter(SqliteCommand command, LibraryFilters? filter, Guid? owner)
    {
        if (filter is not { Active: true }) return "";
        void Add(string key, object? value) => command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        Add("$minTotalChapters", filter.MinTotalChapters);
        Add("$maxTotalChapters", filter.MaxTotalChapters);
        Add("$minAvailableChapters", filter.MinAvailableChapters);
        Add("$maxAvailableChapters", filter.MaxAvailableChapters);
        Add("$minPagesPerChapter", filter.MinPagesPerChapter);
        Add("$maxPagesPerChapter", filter.MaxPagesPerChapter);
        Add("$availability", filter.Availability);
        Add("$publicationStatus", filter.PublicationStatus);
        return ReportedSeriesFilter + (filter.NeedsCoverage ? """
             AND ($minAvailableChapters IS NULL OR candidate.available_chapters >= $minAvailableChapters)
             AND ($maxAvailableChapters IS NULL OR candidate.available_chapters <= $maxAvailableChapters)
             AND ($availability IS NULL OR candidate.availability = $availability)
            """ : "") + (filter.NeedsPages ? """
             AND ($minPagesPerChapter IS NULL OR candidate.pages_per_chapter >= $minPagesPerChapter)
             AND ($maxPagesPerChapter IS NULL OR candidate.pages_per_chapter <= $maxPagesPerChapter)
            """ : "") + BindReadingFilter(command, filter.Reading, owner);
    }

    private static string BindReadingFilter(SqliteCommand command, string? reading, Guid? owner)
    {
        if (reading is null) return "";
        command.Parameters.AddWithValue("$readingOwner", owner ?? throw new ArgumentNullException(nameof(owner)));
        command.Parameters.AddWithValue("$started", reading != "not-started");
        return " AND COALESCE(reading.status <> 'unstarted', " + SeriesStarted + ") = $started";
    }

    private static string SeriesStarted => """
             EXISTS (
                SELECT 1 FROM published_members member
                WHERE member.root_id = candidate.root_id AND member.library_key = candidate.series_key
                    AND (EXISTS (
                        SELECT 1 FROM library_file f JOIN reading_progress progress ON progress.content_id = f.content_id
                        WHERE f.root_id = member.root_id AND f.series_key = member.series_key AND progress.owner_id = $readingOwner
            """ + " AND " + ReadingActivity("progress") + LibraryVisibility + """
                    ) OR EXISTS (
                        SELECT 1 FROM chapter_reference ref
                        LEFT JOIN canonical_chapter_state state ON state.chapter_id = ref.canonical_id AND state.owner_id = $readingOwner
                        LEFT JOIN canonical_chapter_state evidence ON evidence.chapter_id = ref.id AND evidence.owner_id = $readingOwner
                        WHERE ref.work_key IN (member.work_key, lower(member.root_id) || '/' || member.series_key)
                            AND COALESCE(state.completed, evidence.imported_completed, 0)
                    ) OR EXISTS (
                        SELECT 1 FROM volume_completion volume
                        WHERE volume.owner_id = $readingOwner AND volume.completed AND volume.work_key IN (
                            SELECT member.work_key
                            UNION ALL SELECT lower(member.root_id) || '/' || member.series_key
                            UNION ALL SELECT alias.previous_id FROM series_identity_alias alias WHERE alias.series_id = member.work_key
                        )
                        AND NOT EXISTS (
                            SELECT 1 FROM volume_completion current
                            WHERE current.owner_id = volume.owner_id AND current.work_key = member.work_key
                                AND current.volume = volume.volume AND NOT current.completed
                        )
                    ))
             )
            """;

    private static string SeriesFilterCandidates(LibraryFilters? filter) => filter is not { NeedsCoverage: true } ? "folder_series" : "filter_metrics";

    // Use the same per-work projection as details, without recalculating work
    // membership for every candidate. Preselect using only predicates shared
    // with the final query; never page or filter by coverage before computing it.
    // Both phases stay in the listing transaction, with no additional cache.
    private static void BindChapterCoverageMetrics(SqliteCommand listing, string seriesQuery, LibraryFilters? filter, Guid? owner,
        string selection)
    {
        if (filter is not { NeedsCoverage: true }) return;
        listing.CommandText = seriesQuery + """
            , coverage_members AS MATERIALIZED (
                SELECT root_id, library_key, json_group_array(series_key ORDER BY series_key) AS member_keys
                FROM published_members GROUP BY root_id, library_key
            )
            SELECT candidate.root_id, candidate.series_key, candidate.total_chapters, members.member_keys
            FROM folder_series candidate JOIN coverage_members members
                ON members.root_id = candidate.root_id AND members.library_key = candidate.series_key
            """ + selection + ReportedSeriesFilter;
        var groups = new List<(Guid Root, string Series, int? Reported, string MemberKeys)>();
        using (var rows = listing.ExecuteReader())
            while (rows.Read()) groups.Add((rows.GetGuid(0), rows.GetString(1), ReadInt(rows, 2), rows.GetString(3)));

        var metrics = new List<object>(groups.Count);
        // Keep the canonical summary SQL identical to the detail projection, but
        // prepare its expensive query plan only once per listing transaction.
        using var projection = listing.Connection!.CreateCommand();
        projection.Transaction = listing.Transaction;
        projection.CommandText = ChapterCountSummarySql(true);
        foreach (var group in groups)
        {
            // The published cohort is already available from SeriesQuery, as
            // it is in CoverReadingCache. Reuse it rather than scan all groups
            // again through BindSeriesGroup for each candidate.
            using var command = listing.Connection!.CreateCommand();
            command.Transaction = listing.Transaction;
            command.Parameters.AddWithValue("$root", group.Root);
            command.Parameters.AddWithValue("$series", group.Series);
            command.Parameters.AddWithValue("$seriesKeys", group.MemberKeys);
            AddWorkKey(command, group.Root);
            command.Parameters.AddWithValue("$owner", owner ?? Guid.Empty);
            command.Parameters.AddWithValue("$released", group.Reported ?? 0);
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
            var summary = ExecuteChapterCountSummary(projection, group.Reported);
            metrics.Add(new { key = $"{group.Root:D}/{group.Series}", owned = summary.OwnedChapterCount,
                identified = summary.IdentifiedChapterCount, missing = summary.KnownMissingChapterCount,
                unavailable = summary.UnavailableChapterCount, unresolved = summary.UnresolvedChapterCount });
        }
        listing.Parameters.AddWithValue("$chapterMetrics", JsonSerializer.Serialize(metrics));
    }

    private static string SeriesCoverageFilter(LibraryFilters? filter)
    {
        if (filter is not { NeedsCoverage: true }) return "";

        return """
            , chapter_metrics AS MATERIALIZED (
                SELECT json_extract(value, '$.key') AS work_group,
                    json_extract(value, '$.owned') AS available_chapters,
                    json_extract(value, '$.identified') AS identified_chapters,
                    json_extract(value, '$.missing') AS known_missing,
                    json_extract(value, '$.unavailable') AS unavailable_chapters,
                    json_extract(value, '$.unresolved') AS unresolved_chapters
                FROM json_each($chapterMetrics)
            ), filter_files AS MATERIALIZED (
                SELECT f.id, f.root_id, f.series_key, f.content_id, f.volume_hint, f.chapter_hint, member.library_key
                FROM published_members member JOIN library_file_numbered f ON f.root_id = member.root_id AND f.series_key = member.series_key
                JOIN chapter_metrics metrics ON metrics.work_group = lower(member.root_id) || '/' || member.library_key
                WHERE f.content_id IS NOT NULL
            """ + LibraryVisibility + """
            ), filter_chapters AS MATERIALIZED (
            """ + IndexedChapterRows("filter_files", "f.root_id, f.library_key, f.content_id", "1") + """
            ), filter_content AS MATERIALIZED (
                SELECT files.root_id, files.library_key, files.content_id,
                    MIN(files.volume_hint) AS volume, COUNT(DISTINCT files.volume_hint) = 1
                        AND COUNT(files.volume_hint) = COUNT(*) AS has_volume,
                    EXISTS (SELECT 1 FROM filter_chapters chapter WHERE chapter.root_id = files.root_id
                        AND chapter.library_key = files.library_key AND chapter.content_id = files.content_id) AS mapped
                FROM filter_files files GROUP BY files.root_id, files.library_key, files.content_id
            ), filter_volumes AS (
                SELECT DISTINCT file.root_id, file.library_key, file.volume_hint AS volume
                FROM filter_files file WHERE file.volume_hint IS NOT NULL AND file.chapter_hint IS NULL
                    AND NOT EXISTS (SELECT 1 FROM filter_chapters chapter WHERE chapter.root_id = file.root_id
                        AND chapter.library_key = file.library_key AND chapter.content_id = file.content_id
                        AND chapter.volume <> file.volume_hint)
            ), filter_coverage AS (
                SELECT candidate.*,
                    metrics.available_chapters, metrics.identified_chapters, metrics.known_missing,
                    metrics.unavailable_chapters, metrics.unresolved_chapters,
                    (SELECT COUNT(*) FROM filter_volumes volume WHERE volume.root_id = candidate.root_id
                        AND volume.library_key = candidate.series_key
                        AND CAST(CAST(volume.volume AS INTEGER) AS TEXT) = volume.volume
                        AND CAST(volume.volume AS INTEGER) BETWEEN 1 AND candidate.total_volumes) AS volume_slots,
                    NOT EXISTS (SELECT 1 FROM filter_content content WHERE content.root_id = candidate.root_id
                        AND content.library_key = candidate.series_key AND NOT content.mapped) AS all_chapters_mapped
                FROM folder_series candidate
                JOIN chapter_metrics metrics
                    ON metrics.work_group = lower(candidate.root_id) || '/' || candidate.series_key
            ), filter_metrics AS (
                SELECT candidate.*, CASE
                    WHEN known_missing > 0 THEN 'missing'
                    WHEN unavailable_chapters > 0 OR unresolved_chapters > 0 THEN 'unknown'
                    WHEN identified_chapters > 0 THEN CASE
                        WHEN available_chapters = identified_chapters AND all_chapters_mapped
                            AND (total_chapters IS NULL OR total_chapters <= identified_chapters) THEN 'complete'
                        ELSE 'unknown' END
                    WHEN total_volumes > 0 AND volume_slots = total_volumes THEN 'complete'
                    WHEN total_volumes > 0 AND volume_slots > 0 THEN 'missing'
                    ELSE 'unknown' END AS availability
            """ + (filter.NeedsPages ? """
                , CASE WHEN total_chapters > 0 THEN (
                    SELECT CASE WHEN COUNT(*) = COUNT(NULLIF(c.archive_page_count, 0)) AND (
                        COUNT(*) = 1 OR (
                            MIN(content.mapped) AND NOT EXISTS (
                                SELECT 1 FROM filter_chapters label WHERE label.root_id = candidate.root_id
                                    AND label.library_key = candidate.series_key
                                GROUP BY label.chapter HAVING COUNT(DISTINCT label.content_id) > 1
                            )
                        ) OR (NOT MAX(content.mapped) AND MIN(content.has_volume) AND COUNT(DISTINCT content.volume) = COUNT(*))
                    ) THEN 1.0 * SUM(c.archive_page_count) / total_chapters END
                    FROM filter_content content JOIN library_content c ON c.id = content.content_id
                    WHERE content.root_id = candidate.root_id AND content.library_key = candidate.series_key
                ) END AS pages_per_chapter
            """ : "") + """
                FROM filter_coverage candidate
            )
            """;
    }
}
