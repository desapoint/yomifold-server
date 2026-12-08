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

    private static string SeriesCoverageFilter(LibraryFilters? filter, string selection)
    {
        if (filter is not { NeedsCoverage: true }) return "";

        return CoverageCandidates(selection) + """
            , chapter_metrics AS MATERIALIZED (
                SELECT scope.root_id, scope.series_key, cached.owned_count AS available_chapters,
                    cached.identified_count AS identified_chapters, cached.missing_count AS known_missing,
                    cached.unavailable_count AS unavailable_chapters, cached.unresolved_count AS unresolved_chapters,
                    cached.volume_slots, cached.all_chapters_mapped, cached.page_sum
                FROM coverage_candidates scope
                JOIN chapter_availability_summary cached ON
            """ + " " + AvailabilityCacheMatch + """
                UNION ALL
                SELECT json_extract(value, '$.root'), json_extract(value, '$.series'),
                    json_extract(value, '$.owned'), json_extract(value, '$.identified'), json_extract(value, '$.missing'),
                    json_extract(value, '$.unavailable'), json_extract(value, '$.unresolved'),
                    json_extract(value, '$.volumeSlots'), json_extract(value, '$.allMapped'), json_extract(value, '$.pageSum')
                FROM json_each($freshChapterMetrics)
            ), filter_coverage AS (
                SELECT candidate.*, metrics.available_chapters, metrics.identified_chapters, metrics.known_missing,
                    metrics.unavailable_chapters, metrics.unresolved_chapters, metrics.volume_slots,
                    metrics.all_chapters_mapped, metrics.page_sum
                FROM folder_series candidate JOIN chapter_metrics metrics
                    ON lower(metrics.root_id) = lower(candidate.root_id) AND metrics.series_key = candidate.series_key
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
                    ELSE 'unknown' END AS availability,
                    CASE WHEN total_chapters > 0 THEN 1.0 * page_sum / total_chapters END AS pages_per_chapter
                FROM filter_coverage candidate
            )
            """;
    }
}
