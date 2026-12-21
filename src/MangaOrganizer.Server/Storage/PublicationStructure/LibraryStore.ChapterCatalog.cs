using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ChapterCountSummary(int IdentifiedChapterCount, int OwnedChapterCount, int ReadableChapterCount,
    int KnownMissingChapterCount, int UnavailableChapterCount, int UnresolvedChapterCount, int ReadChapterCount,
    int OwnedReadChapterCount, int HistoricalReadCount, int DeclaredChapterCount, int? ReportedChapterCount,
    string? HighestObservedChapterLabel)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportedChapterSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ApproximateReadChapterCount { get; init; }
    public string CountScope => "identified-including-extras";
    public string ReportedCountScope => "unknown";
    public string CatalogCompleteness => "unknown";
    public string? VerifiedFinalChapterLabel => null;
    public string CoverageEvidence => "existing-indexed-and-reviewed";
}

internal sealed partial class LibraryStore
{
    private const string ManifestChapterLabels = """
        SELECT DISTINCT manifest.volume, chapter.value AS chapter
        FROM edition_volume_manifest manifest, json_each(manifest.chapters) chapter
        WHERE manifest.work_key IN (
        """ + " " + GroupWorkKeys + ")";

    private static string VerifiedChapterLabels => ManifestChapterLabels + " UNION SELECT volume, chapter FROM (" + VolumeLinks
        + ") UNION SELECT volume, chapter FROM (" + DeclaredChapterLabels + ")";

    private const string ChapterCompletionOverride = """
        CASE WHEN state.completion_conflict THEN 0 ELSE COALESCE(state.completed, volume_mark.completed) END
        """;

    private static string ReviewedChapterPages => $$"""
        joined_ranges AS MATERIALIZED (
            SELECT joined.value ->> '$.start.content' AS content_id, joined.value ->> '$.start.manifest' AS manifest,
                joined.value ->> '$.start.index' AS page_index, joined.value ->> 'visibleCount' AS visible_count
            FROM simple_chapter_mapping mapping, json_each(mapping.plan, '$.joins') joined
            WHERE mapping.root_id = $root AND mapping.series_key = $series AND NOT mapping.dirty
        ), reviewed_ranges AS MATERIALIZED (
            SELECT mark.content_id, mark.chapter, COALESCE(link.volume, mark.volume) AS volume,
                COALESCE(joined.visible_count, mark.visible_count) AS confirmed_count
            FROM active_reader_review_chapters mark JOIN readable USING(content_id)
            LEFT JOIN ({{VolumeLinks}}) link ON mark.volume = '' AND link.chapter = mark.chapter
            LEFT JOIN joined_ranges joined ON joined.content_id = mark.content_id AND joined.manifest = mark.manifest
                AND joined.page_index = mark.page_index
        ),
        """;

    private static string ChapterPageFields => $$"""
        MAX(CASE WHEN readable.content_id = state.preference THEN readable.content_id END) AS preferred,
        CASE WHEN chapter_title.chapter_id IS NOT NULL THEN chapter_title.title
            WHEN metadata.title_source IS NULL THEN metadata.title END AS title,
        EXISTS(SELECT 1 FROM chapter_refs ref WHERE ref.canonical_id = tuple.canonical_id AND (
            ref.id <> ref.canonical_id AND ref.resolution <> 'legacy alias')) AS mapped,
        CASE WHEN COUNT(readable.content_id) = 1 THEN MAX(
            CASE WHEN review.content_id IS NOT NULL THEN NULLIF(review.confirmed_count, 0)
                 WHEN volume_archives.content_id IS NULL THEN COALESCE(visibility.visible_count, p.page_count, content.archive_page_count)
            END) END AS page_count,
        COUNT(readable.content_id) = 1 AND MAX(volume_archives.content_id IS NOT NULL OR review.content_id IS NOT NULL) AS from_volume_archive,
        MAX(CASE WHEN visibility.visibility_revision IS NULL THEN p.page_index ELSE
            p.page_index - {{ReaderExcludedPageCount("p.content_id", "0", "p.page_index")}} END) AS page_index,
        """;

    private const string ChapterPageJoins = """
        LEFT JOIN canonical_chapter_title chapter_title ON chapter_title.chapter_id = tuple.canonical_id
        LEFT JOIN library_content content ON content.id = readable.content_id
        LEFT JOIN active_reader_review_projection visibility ON visibility.content_id = readable.content_id
        LEFT JOIN volume_archives ON volume_archives.content_id = readable.content_id
        LEFT JOIN reviewed_ranges review ON review.content_id = readable.content_id AND review.volume = label.volume
            AND review.chapter = label.chapter
        LEFT JOIN series_release_metadata metadata ON metadata.series_id = $work
            AND metadata.volume = label.volume AND metadata.chapter = label.chapter
        """;

    private static string ChapterCatalog(bool published, bool progressOnly = false, bool includeManualCompletion = false) =>
        "WITH RECURSIVE coverage AS MATERIALIZED (" + ScopedGroupCoverage(published)
        + "), readable_files AS (" + ReadableGroupFiles + SeriesVisibility(published) + $$"""
        ), readable AS (SELECT DISTINCT content_id FROM readable_files),
        volume_archives AS (
            SELECT DISTINCT content_id FROM (
                WITH covered AS (SELECT * FROM coverage)
                {{GroupVolumeArchives}}
            )
            UNION SELECT content_id FROM coverage GROUP BY content_id HAVING COUNT(*) > 1
        ),
        {{(progressOnly ? "" : ReviewedChapterPages)}}
        verified AS (
            {{VerifiedChapterLabels}}
        ), {{ChapterStateQueries}}, {{ChapterAssets}},
        identified AS MATERIALIZED (
            SELECT volume, chapter FROM coverage
            UNION
            SELECT volume, chapter FROM verified
        ), labels AS MATERIALIZED (
            SELECT volume, chapter FROM identified
        ), volume_marks AS ({{VolumeMarks}}),
        matching_assets AS MATERIALIZED (
            SELECT label.volume, label.chapter, asset.content_id FROM labels label
            JOIN chapter_tuples tuple ON tuple.volume = label.volume AND tuple.label = label.chapter
            JOIN chapter_assets asset ON asset.canonical_id = tuple.canonical_id
            UNION
            SELECT c.volume, c.chapter, c.content_id FROM coverage c
            WHERE NOT EXISTS (SELECT 1 FROM chapter_tuples tuple WHERE tuple.volume = c.volume AND tuple.label = c.chapter)
        ), catalog AS (
            SELECT label.volume, label.chapter, COUNT(readable.content_id) AS readable_count, MIN(readable.content_id) AS content_id,
                COUNT(asset.content_id) = 0 AS missing,
                COALESCE({{ChapterCompletionOverride}}, MAX(COALESCE(p.completed, 0))) AS completed,
                {{(includeManualCompletion ? ChapterCompletionOverride + " AS manual_completed," : "")}}
                {{(progressOnly ? "" : ChapterPageFields)}}
                tuple.canonical_id
            FROM labels label
            LEFT JOIN chapter_tuples tuple ON tuple.volume = label.volume AND tuple.label = label.chapter
            LEFT JOIN chapter_state state ON state.canonical_id = tuple.canonical_id
            LEFT JOIN matching_assets asset ON asset.volume = label.volume AND asset.chapter = label.chapter
            LEFT JOIN volume_marks volume_mark ON volume_mark.volume = label.volume
            LEFT JOIN readable ON readable.content_id = asset.content_id
            LEFT JOIN reading_progress p ON p.owner_id = $owner AND p.content_id = asset.content_id
            {{(progressOnly ? "" : ChapterPageJoins)}}
            GROUP BY label.volume, label.chapter
        ), catalog_logical AS MATERIALIZED (
            SELECT COALESCE(canonical_id, json_array(volume, chapter)) AS identity,
                canonical_id IS NOT NULL AS resolved, MIN(missing) AS missing,
                MAX(readable_count) AS readable_count, MIN(completed) AS completed
            FROM catalog GROUP BY COALESCE(canonical_id, json_array(volume, chapter))
        )
        """;

    private const string ChapterUnresolvedCount = """
                -- Edition claims without a resolved active identity are distinct
                -- review candidates, even if a different edition already owns
                -- the same (volume, label) tuple. Count them once by canonical
                -- ID, plus unmatched ambiguous tuples with no member reference.
                (SELECT COUNT(DISTINCT member.canonical_id)
                    FROM chapter_edition_member member JOIN chapter_refs ref ON ref.id = member.reference_id
                    WHERE NOT EXISTS (SELECT 1 FROM catalog_logical active
                        WHERE active.resolved AND active.identity = member.canonical_id))
                + COUNT(*) FILTER (WHERE NOT resolved AND NOT EXISTS (
                    SELECT 1 FROM catalog unresolved JOIN chapter_edition_member member
                        ON member.volume = unresolved.volume AND member.label = unresolved.chapter
                    JOIN chapter_refs ref ON ref.id = member.reference_id
                    WHERE unresolved.canonical_id IS NULL
                        AND json_array(unresolved.volume, unresolved.chapter) = catalog_logical.identity))
            """;

    private const string ChapterAvailabilityFields = """
            COUNT(*) FILTER (WHERE resolved),
                COUNT(*) FILTER (WHERE resolved AND NOT missing),
                COUNT(*) FILTER (WHERE resolved AND readable_count > 0),
                COUNT(*) FILTER (WHERE resolved AND missing),
                COUNT(*) FILTER (WHERE resolved AND NOT missing AND readable_count = 0),
            """ + " " + ChapterUnresolvedCount;

    private const string ChapterCountSummaryFields = ChapterAvailabilityFields + """
                , COUNT(*) FILTER (WHERE resolved AND completed),
                COUNT(*) FILTER (WHERE resolved AND completed AND NOT missing),
                (SELECT COUNT(*) FROM chapter_state state WHERE state.completed
                    AND NOT EXISTS (SELECT 1 FROM catalog_logical current WHERE current.identity = state.canonical_id)),
                (SELECT COUNT(DISTINCT ref.canonical_id) FROM chapter_refs ref
                    JOIN chapter_publication_declaration declaration ON declaration.reference_id = ref.id
                    WHERE declaration.active AND EXISTS (SELECT 1 FROM catalog_logical current
                        WHERE current.identity = ref.canonical_id)),
                (SELECT anchor.label FROM catalog_logical current JOIN canonical_chapter anchor ON anchor.id = current.identity
                    WHERE anchor.kind = 'chapter' AND anchor.source = '' AND anchor.volume = ''
                    ORDER BY chapter_sort(anchor.label) DESC, anchor.label DESC LIMIT 1)
            """;

    private static ChapterCountSummary ReadChapterCountSummaryRow(SqliteDataReader rows, int start, int? reported) =>
        new(rows.GetInt32(start), rows.GetInt32(start + 1), rows.GetInt32(start + 2), rows.GetInt32(start + 3), rows.GetInt32(start + 4),
            rows.GetInt32(start + 5), rows.GetInt32(start + 6), rows.GetInt32(start + 7), rows.GetInt32(start + 8),
            rows.GetInt32(start + 9), reported, ReadText(rows, start + 10));

    private static string ListedChapterCatalog(bool published, bool includeEstimates = false) =>
        ChapterCatalog(published, includeManualCompletion: includeEstimates) + (includeEstimates ? ProvisionalNumberingSql : "") + $$"""
        , volume_links AS ({{VolumeLinks}}),
        simple_numbers AS MATERIALIZED (
            SELECT COALESCE(start.value ->> 'volume', '') AS volume, start.value ->> 'chapter' AS chapter,
                MIN(start.value ->> 'absolute') AS absolute_chapter, MIN(start.value ->> 'relative') AS relative_chapter
            FROM simple_chapter_mapping mapping, json_each(mapping.plan, '$.starts') start
            WHERE mapping.root_id = $root AND mapping.series_key = $series AND NOT mapping.dirty AND {{(published ? "1" : "0")}}
            GROUP BY volume, chapter HAVING COUNT(DISTINCT start.value ->> 'absolute') = 1
        ), absolute_labels AS (
            SELECT COALESCE(numbers.absolute_chapter, labels.chapter) AS chapter FROM labels
            LEFT JOIN simple_numbers numbers USING(volume, chapter)
        ),
        ranked AS (
            SELECT catalog.*, volume_links.chapter IS NOT NULL AS volume_linked,
                NULLIF(simple_numbers.absolute_chapter, catalog.chapter) AS absolute_chapter, simple_numbers.relative_chapter,
                {{(includeEstimates ? "logical.completed OR (catalog.manual_completed IS NULL AND EXISTS(SELECT 1 FROM estimated_read e WHERE e.chapter = catalog.chapter))" : "logical.completed")}} AS logical_completed,
                ROW_NUMBER() OVER (
                    PARTITION BY COALESCE(catalog.canonical_id, json_array(catalog.volume, catalog.chapter))
                    ORDER BY catalog.chapter = anchor.label DESC, catalog.volume <> '' DESC,
                        chapter_sort(catalog.chapter), chapter_sort(catalog.volume), catalog.chapter, catalog.volume
                ) AS representative
            FROM catalog LEFT JOIN volume_links USING(volume, chapter)
            LEFT JOIN simple_numbers ON simple_numbers.volume = catalog.volume AND simple_numbers.chapter = catalog.chapter
            JOIN catalog_logical logical ON logical.identity = COALESCE(catalog.canonical_id, json_array(catalog.volume, catalog.chapter))
            LEFT JOIN canonical_chapter anchor ON anchor.id = catalog.canonical_id
            WHERE ($filterVolume IS NULL OR catalog.volume = $filterVolume)
                AND ($search = '' OR instr(catalog.chapter, $search) > 0 OR instr(simple_numbers.absolute_chapter, $search) > 0
                    OR instr(catalog.volume, $search) > 0
                    OR title_contains(COALESCE(catalog.title, ''), $search))
        ), listed AS (
            SELECT * FROM ranked WHERE representative = 1
        )
        """;

    private const string ChapterPageColumns = """
        volume, chapter, readable_count, content_id, missing, logical_completed, preferred, title,
        mapped, page_count, from_volume_archive, page_index, volume_linked, canonical_id, absolute_chapter, relative_chapter
        """;
    private const string ChapterPageOrder = """
         ORDER BY chapter_sort(COALESCE(absolute_chapter, chapter, '')), chapter_sort(COALESCE(volume, '')), chapter, volume
        """;

    public CatalogPage<LibraryChapter>? ReadChapterCatalog(Guid root, string series, Guid owner, bool published, string? volume,
        string search, int offset, int limit, string? availability = null, string? reading = null, bool includeProvisional = false)
    {
        using var database = OpenDatabase();
        RegisterTitleSearch(database);
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published) && !HasStoredSeriesMetadata(command)) return null;

        var metadata = ReadMetadata(command);
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$released", metadata?.TotalChapters ?? 0);
        command.Parameters.AddWithValue("$filterVolume", (object?)volume ?? DBNull.Value);
        command.Parameters.AddWithValue("$search", search);
        command.Parameters.AddWithValue("$availability", (object?)availability ?? DBNull.Value);
        command.Parameters.AddWithValue("$reading", (object?)reading ?? DBNull.Value);
        command.Parameters.AddWithValue("$offset", offset);
        command.Parameters.AddWithValue("$limit", limit);
        const string filter = """
             WHERE ($availability IS NULL OR $availability = 'owned' AND NOT missing
                    OR $availability = 'missing' AND missing AND canonical_id IS NOT NULL OR $availability = 'multiple' AND readable_count > 1)
                AND ($reading IS NULL OR logical_completed = ($reading = 'read'))
            """;
        var provisionalTotal = published && includeProvisional && volume is null && availability is null
            ? ProvisionalChapterLimit(command, metadata?.TotalChapters ?? 0) : 0;
        var estimates = provisionalTotal > 0;
        (long First, long Last)? range = null;
        if (estimates)
        {
            command.Parameters.AddWithValue("$provisionalTotal", provisionalTotal);
            if (search.Length == 0) range = (1, provisionalTotal);
            else if (ProvisionalSlot(ReadNumberingEdits(command), provisionalTotal, search) is { } slot)
                range = (slot, slot);
        }

        var catalog = ListedChapterCatalog(published, estimates);
        // Build the filtered catalog once. This connection is private to the request,
        // so the temporary rows and the read snapshot have the same lifetime.
        command.CommandText = "CREATE TEMP TABLE chapter_catalog_rows AS " + catalog + $$"""
            SELECT {{ChapterPageColumns}} FROM listed {{filter}};
            """;
        command.ExecuteNonQuery();

        string displayed;
        if (range is { } slots)
        {
            command.Parameters.AddWithValue("$rangeFirst", slots.First);
            command.Parameters.AddWithValue("$rangeLast", slots.Last);
            displayed = catalog + ProvisionalChapterPageSql(reading == "read");
        }
        else
            displayed = """
                WITH totals AS (SELECT COUNT(*) AS total, $offset AS page_offset FROM temp.chapter_catalog_rows)
                , displayed AS (SELECT chapter_catalog_rows.*, NULL AS estimate_slot FROM temp.chapter_catalog_rows)
                """;

        // Retain the total even if the requested page has no rows.
        command.CommandText = displayed + $$"""
            , page AS MATERIALIZED (
                SELECT * FROM displayed {{ChapterPageOrder}}
                LIMIT $limit OFFSET (SELECT page_offset FROM totals)
            )
            SELECT page.*, totals.total FROM totals LEFT JOIN page ON TRUE
            {{ChapterPageOrder}};
            """;
        var items = new List<LibraryChapter>(limit);
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return new(0, items);
        var total = rows.GetInt64(rows.GetOrdinal("total"));
        if (rows.IsDBNull(1)) return new(total, items);
        do
        {
            var label = rows.GetString(0);
            var readableCount = rows.GetInt32(2);
            var completed = rows.GetBoolean(5);
            var mapped = rows.GetBoolean(8);
            var pageCount = ReadInt(rows, 9);
            var fromVolumeArchive = rows.GetBoolean(10);
            var pagesRead = readableCount == 1 && !mapped && !fromVolumeArchive ? ReadPages(pageCount, ReadInt(rows, 11), completed) : null;
            items.Add(new(label.Length == 0 ? null : label, rows.GetString(1), readableCount == 1 && !rows.IsDBNull(3) ? rows.GetString(3) : null,
                readableCount, completed, ReadText(rows, 6), rows.GetBoolean(4), ReadText(rows, 7), mapped, pageCount, fromVolumeArchive,
                pagesRead, rows.GetBoolean(12), ReadText(rows, 13), !rows.IsDBNull(16), rows.IsDBNull(16) ? null : rows.GetInt64(16),
                ReadText(rows, 14), ReadText(rows, 15)));
        } while (rows.Read());
        return new(total, items);
    }

    private static string ProvisionalChapterPageSql(bool readOnly)
    {
        var estimates = IdentifiedProvisionalSlotsSql + """
            , special(slot, chapter, completed) AS MATERIALIZED (
                SELECT mark.slot, mark.chapter, 1 FROM estimated_read mark
                WHERE $reading = 'read' AND mark.slot BETWEEN $rangeFirst AND $rangeLast
                    AND NOT EXISTS(SELECT 1 FROM identified_slots known WHERE known.slot = mark.slot)
                UNION ALL
                SELECT edit.slot, edit.label, mark.slot IS NOT NULL
                FROM numbering_edits edit LEFT JOIN estimated_read mark USING(slot)
                WHERE edit.label IS NOT NULL AND ($reading IS NULL OR $reading = 'unread' AND mark.slot IS NULL)
                    AND edit.slot BETWEEN $rangeFirst AND $rangeLast
                    AND NOT EXISTS(SELECT 1 FROM identified_slots known WHERE known.slot = edit.slot)
            )
            """;
        var automatic = "";
        if (readOnly)
            estimates += """
                , totals AS (
                    SELECT (SELECT COUNT(*) FROM temp.chapter_catalog_rows) + (SELECT COUNT(*) FROM special) AS total,
                        $offset AS page_offset
                )
                """;
        else
        {
            // Exact and edited rows can sort ahead of this window. Count all of them when skipping the leading slots.
            estimates += """
                , excluded(slot) AS MATERIALIZED (
                    SELECT slot FROM identified_slots
                    UNION SELECT slot FROM numbering_edits WHERE label IS NOT NULL
                    UNION SELECT slot FROM estimated_read WHERE $reading = 'unread'
                ), starting_slot AS MATERIALIZED (
                    SELECT MIN($rangeLast + 1, $rangeFirst + MAX(0, $offset - known)) AS first, known
                    FROM (SELECT (SELECT COUNT(*) FROM temp.chapter_catalog_rows) + (SELECT COUNT(*) FROM special) AS known)
                ), exclusion_counts AS (
                    SELECT COUNT(*) AS suppressed, COUNT(*) FILTER (WHERE slot < starting_slot.first) AS skipped_exclusions
                    FROM excluded CROSS JOIN starting_slot WHERE slot BETWEEN $rangeFirst AND $rangeLast
                ), bounds AS MATERIALIZED (
                    SELECT first, MIN($rangeLast, $rangeFirst + $offset + $limit + suppressed - 1) AS last,
                        known + $rangeLast - $rangeFirst + 1 - suppressed AS total,
                        $offset - (first - $rangeFirst - skipped_exclusions) AS page_offset
                    FROM starting_slot CROSS JOIN exclusion_counts
                ), totals AS (SELECT total, page_offset FROM bounds)
                , numbers(slot) AS (
                    SELECT first FROM bounds WHERE first <= last
                    UNION ALL SELECT slot + 1 FROM numbers CROSS JOIN bounds WHERE slot < last
                )
                """;
            automatic = """
                UNION ALL SELECT numbers.slot, CAST(numbers.slot + span.shift AS TEXT), mark.slot IS NOT NULL
                FROM numbers JOIN number_spans span ON numbers.slot BETWEEN span.slot AND span.last_slot
                LEFT JOIN estimated_read mark ON mark.slot = numbers.slot
                LEFT JOIN excluded ON excluded.slot = numbers.slot
                WHERE excluded.slot IS NULL
                """;
        }

        return estimates + $$"""
            , estimates(slot, chapter, completed) AS (
                SELECT slot, chapter, completed FROM special {{automatic}}
            ), displayed AS (
                SELECT chapter_catalog_rows.*, NULL AS estimate_slot FROM temp.chapter_catalog_rows
                UNION ALL
                SELECT '', chapter, 0, NULL, 0, completed, NULL, NULL, 0, NULL, 0, NULL, 0, NULL, NULL, NULL, slot
                FROM estimates
            )
            """;
    }

    public string? AssignChapterVolumes(Guid root, string series, IReadOnlyList<SeriesChapter> chapters, string volume, Guid owner,
        bool includeProvisional = false, ProvisionalChapterPositions? positions = null)
    {
        const string stale = "A selected chapter or volume link changed. Refresh the chapter list and try again.";
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if ((!GroupExists(command, published: true) && !HasStoredSeriesMetadata(command)) || GroupHasActiveDeletion(command)) return stale;

        var metadata = ReadMetadata(command);
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$released", metadata?.TotalChapters ?? 0);
        command.Parameters.AddWithValue("$includeProvisional", includeProvisional);
        var provisionalTotal = includeProvisional ? ProvisionalChapterLimit(command, metadata?.TotalChapters ?? 0) : 0;
        command.Parameters.AddWithValue("$provisionalTotal", provisionalTotal);
        if (positions is { } range)
        {
            if (range.Last > provisionalTotal) return stale;
            var edits = ReadNumberingEdits(command);
            chapters = Enumerable.Range(range.First, range.Last - range.First + 1)
                .Select(slot => new SeriesChapter("", ProvisionalLabel(edits, slot))).ToArray();
        }
        command.Parameters.AddWithValue("$chapters", JsonSerializer.Serialize(chapters));
        command.Parameters.AddWithValue("$volume", volume);
        var indexed = IndexedChapterRows("library_file_numbered", "f.content_id", "f.root_id = $root AND " + GroupSeriesKeys + SeriesVisibility(true));
        command.CommandText = ChapterCatalog(true) + ProvisionalNumberingSql + $$"""
            , requested AS (
                SELECT json_extract(value, '$.Chapter') AS chapter, json_extract(value, '$.Volume') AS expected
                FROM json_each($chapters)
            ), volume_map AS ({{VolumeLinks}}), current_manual_links AS (
                SELECT f.chapter, MIN(f.volume) AS volume, COUNT(DISTINCT f.volume) AS alternatives
                FROM chapter_volume_link f JOIN requested ON requested.chapter = f.chapter
                WHERE f.root_id = $root AND {{GroupSeriesKeys}}
                GROUP BY f.chapter
            ), current_links AS (
                SELECT chapter, volume, alternatives, 1 AS manual FROM current_manual_links
                UNION ALL
                SELECT volume_map.chapter, volume_map.volume, 1, 0 FROM volume_map JOIN requested USING(chapter)
                WHERE NOT EXISTS (SELECT 1 FROM current_manual_links manual WHERE manual.chapter = volume_map.chapter)
            ), fixed_labels AS (
                SELECT volume, chapter FROM ({{indexed}})
                UNION {{ManifestChapterLabels}}
            )
            SELECT requested.chapter, requested.expected, COALESCE(current_links.volume, ''),
                COALESCE(current_links.alternatives, 0),
                CASE WHEN current_links.chapter IS NULL THEN
                    EXISTS(SELECT 1 FROM labels WHERE labels.volume = '' AND labels.chapter = requested.chapter)
                    OR ($includeProvisional AND requested.expected = ''
                        AND NOT EXISTS(SELECT 1 FROM labels WHERE labels.chapter = requested.chapter)
                        AND (EXISTS(SELECT 1 FROM numbering_edits WHERE label = requested.chapter)
                            OR EXISTS(SELECT 1 FROM number_spans span
                                WHERE requested.chapter = CAST(CAST(requested.chapter AS INTEGER) AS TEXT)
                                AND CAST(requested.chapter AS INTEGER) BETWEEN
                                    span.slot + (span.label IS NOT NULL) + span.shift AND span.last_slot + span.shift)))
                ELSE 1 END,
                EXISTS(SELECT 1 FROM labels WHERE labels.volume = $volume AND labels.chapter = requested.chapter),
                EXISTS(SELECT 1 FROM fixed_labels WHERE fixed_labels.volume = current_links.volume AND fixed_labels.chapter = requested.chapter),
                COALESCE(current_links.manual, 0)
            FROM requested LEFT JOIN current_links USING(chapter);
            """;
        var pending = new List<(string Chapter, string PreviousVolume, bool Manual)>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var current = rows.GetString(2);
                if (rows.GetInt32(3) > 1) return stale;
                if (current == volume) continue;
                if (current != rows.GetString(1) || !rows.GetBoolean(4)) return stale;
                var label = rows.GetString(0);
                if (rows.GetBoolean(5)) return $"Volume {volume} already has chapter {label}. Choose another volume or edit the file coverage directly.";
                if (rows.GetBoolean(6)) return $"Chapter {label} in volume {current} also has indexed or verified coverage. Edit the file coverage directly to separate it.";
                pending.Add((label, current, rows.GetBoolean(7)));
            }
        }

        if (pending.Count > 0) RecordChapterIdentities(database, command, GroupWorkKeys);
        var chapter = command.Parameters.Add("$chapter", SqliteType.Text);
        var previous = command.Parameters.Add("$previous", SqliteType.Text);
        foreach (var target in pending)
        {
            chapter.Value = target.Chapter;
            previous.Value = target.PreviousVolume;
            if (target.PreviousVolume.Length > 0)
            {
                // Preserve the reviewed prior tuple as an alias to the same chapter after its volume changes.
                command.CommandText = $$"""
                    INSERT OR IGNORE INTO canonical_chapter_mapping(source_id, target_id, updated_at)
                        SELECT ref.id, ref.canonical_id, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
                        FROM chapter_reference ref JOIN canonical_chapter anchor ON anchor.id = ref.canonical_id
                        WHERE ref.volume = $previous AND ref.label = $chapter AND ref.source = ''
                            AND ref.work_key IN ({{GroupWorkKeys}}) AND anchor.source = '' AND anchor.volume = ''
                            AND anchor.label = ref.label AND ref.id <> ref.canonical_id;
                    """;
                command.ExecuteNonQuery();
            }
            command.CommandText = !target.Manual ? """
                INSERT INTO chapter_volume_link(root_id, series_key, chapter, volume)
                VALUES($root, $series, $chapter, $volume);
                """ : """
                UPDATE chapter_volume_link AS f SET volume = $volume WHERE f.root_id = $root AND f.chapter = $chapter AND
                """ + " " + GroupSeriesKeys + ";";
            command.ExecuteNonQuery();
            command.CommandText = """
                DELETE FROM series_release_metadata WHERE volume = $volume AND chapter = $chapter AND series_id = $work;
                UPDATE series_release_metadata SET volume = $volume
                    WHERE volume = $previous AND chapter = $chapter AND series_id = $work;
                """;
            command.ExecuteNonQuery();
        }
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return null;
    }
}
