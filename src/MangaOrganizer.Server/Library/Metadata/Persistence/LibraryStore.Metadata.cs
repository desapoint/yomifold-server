using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record SeriesMetadata(string Title, string Kind, string? AlternateTitle, string? Summary, string? Status,
    int? TotalChapters, int? TotalVolumes, MetadataDetails? ProviderDetails,
    [property: JsonIgnore] SeriesTag[]? ManualTags = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MetadataTitleVariant[]? TitleVariants { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderTitle { get; init; }
    public string[] AlternateTitles { get; init; } = AlternateTitle is null ? [] : [AlternateTitle];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SummaryMarkup { get; init; }
    public string? ManualAuthor { get; init; }
    public string? ManualArtist { get; init; }
    [JsonIgnore]
    public IReadOnlyDictionary<string, MetadataSourceIdentity>? ProviderIdentities { get; init; }
    [JsonIgnore]
    public Dictionary<string, MetadataFieldOrigin>? FieldOrigins { get; init; }
    [JsonIgnore]
    public SeriesStaffCredit[]? SavedStaff { get; init; }
    [JsonIgnore]
    public StaffCreditChange[]? StaffEdits { get; init; }
    public SeriesStaffCredit[] Staff => SavedStaff ?? SeriesStaff.Legacy(this);
    public string? Author => SeriesStaff.Names(Staff, StaffGroup.Author);
    public string? Artist => SeriesStaff.Names(Staff, StaffGroup.Artist);
    public SeriesTag[] Tags => ManualTags ?? ProviderDetails?.Tags ?? [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasManualTags => ManualTags is not null;
}
internal sealed record SeriesChapter(string? Volume, string Chapter,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CanonicalId = null);
internal sealed record LibraryChapter(string? Volume, string Chapter, string? ContentId, int ReadableFiles, bool Completed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreferredContentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Missing = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Mapped = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PageCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool FromVolumeArchive = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PagesRead = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VolumeLinked = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ChapterId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Provisional = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ProvisionalSlot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AbsoluteChapter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VolumeChapter = null);
internal sealed record SeriesReading(string ContentId, string RelativePath, int? PageIndex, int? PageCount, bool HasFinishedFile,
    string? FileId = null, string? SeriesKey = null, bool AtEnding = false);
internal sealed record VolumeReading(string Volume, string ContentId, int ReleaseCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PageCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PagesRead = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Completed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OpenWholeFile = false);
internal sealed record VolumeCoverage(int ChapterCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PageCount, bool Owned, bool Completed);
internal sealed record SeriesFilesSnapshot(CatalogPage<CatalogEntry> Page, IReadOnlyList<ReleaseFolder> Folders,
    IReadOnlyList<ReleaseLayoutSummary>? ReleaseLayouts);
internal sealed record SeriesDetails(SeriesMetadata? Metadata, int AvailableChapters, int ReadChapters, IReadOnlyList<string> Volumes,
    IReadOnlyList<LibraryChapter> Chapters, SeriesReading? Reading, int IndexedVolumes, IReadOnlyList<string> ReadableVolumes,
    IReadOnlyList<VolumeReading> VolumeReading, IReadOnlyList<string> OwnedVolumes, int ReadCatalogChapters, IReadOnlyDictionary<string, string> VolumeTitles,
    IReadOnlyDictionary<string, VolumeCoverage> VolumeCoverage, IReadOnlyDictionary<string, bool> VolumeStatus,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DefaultInventoryView,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProviderIdentity[]? ProviderLinks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CanRefreshPublicationProgress = false,
    ChapterCountSummary? ChapterSummary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeriesFilesSnapshot? InitialFiles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasLinkedSources = false);

internal sealed partial class LibraryStore
{
    private static string MetadataIdForGroup => MetadataIdForSeries("$root", "$series");

    private static string MetadataIdForSeries(string root, string series) => $$"""
        COALESCE(
            (SELECT binding.metadata_id FROM series_metadata_binding binding
                WHERE binding.root_id = {{root}} AND binding.series_key = {{series}}),
            (SELECT CASE WHEN COUNT(DISTINCT cm.metadata_id) = 1 THEN MIN(cm.metadata_id) END
                FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id
                JOIN series_metadata confirmed ON confirmed.id = cm.metadata_id
                WHERE f.root_id = {{root}} AND f.series_key = {{series}} AND
        """ + " " + LinkedSeriesScope("f", "confirmed") + "))";

    private static string FinishedOneShot => """
        f.chapter_hint IS NULL AND EXISTS (
            SELECT 1 FROM content_metadata association JOIN series_metadata metadata ON metadata.id = association.metadata_id
            WHERE association.content_id = f.content_id AND EXISTS(SELECT 1 FROM series_metadata_provider provider
                WHERE provider.series_id = metadata.id)
                AND metadata.status = 'FINISHED' COLLATE NOCASE AND metadata.total_chapters = 1 AND
        """ + " " + LinkedSeriesScope("f", "metadata") + " AND " + ReviewedLocation("f", "association") + ")";

    private static string VolumeLinks => $$"""
        WITH reviewed AS (
            SELECT chapter, MIN(volume) AS volume, COUNT(DISTINCT volume) AS count
            FROM chapter_volume_link f WHERE f.root_id = $root AND {{GroupSeriesKeys}} GROUP BY chapter
        )
        SELECT chapter, volume FROM reviewed WHERE count = 1
        """;

    private static string GroupCoverage =>
        "SELECT DISTINCT raw.content_id, COALESCE(link.volume, raw.volume) AS volume, raw.chapter FROM (" +
        IndexedChapterRows("library_file_numbered", "f.content_id", "f.root_id = $root AND " + GroupSeriesKeys) +
        ") raw LEFT JOIN (" + VolumeLinks + ") link ON raw.volume = '' AND link.chapter = raw.chapter";

    private static string IndexedChapterRows(string source, string columns, string scope) => $$"""
        SELECT {{columns}}, c.volume, c.chapter FROM {{source}} f JOIN content_chapter c ON c.content_id = f.content_id
        WHERE {{scope}}
        UNION
        SELECT {{columns}}, mark.volume, mark.chapter FROM {{source}} f
        JOIN active_reader_page_review mark ON mark.content_id = f.content_id AND mark.chapter IS NOT NULL
        WHERE {{scope}}
        UNION
        SELECT {{columns}}, inferred.volume, chapter.value
        FROM {{source}} f JOIN active_inferred_volume_chapters inferred ON inferred.content_id = f.content_id, json_each(inferred.chapters) chapter
        WHERE {{scope}}
            AND NOT EXISTS (SELECT 1 FROM content_chapter c WHERE c.content_id = f.content_id)
        UNION
        SELECT {{columns}}, COALESCE(f.volume_hint, ''), f.chapter_hint FROM {{source}} f
        WHERE {{scope}} AND f.content_id IS NOT NULL AND f.chapter_hint IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM content_chapter c WHERE c.content_id = f.content_id)
            AND NOT EXISTS (SELECT 1 FROM active_inferred_volume_chapters inferred WHERE inferred.content_id = f.content_id)
        UNION
        SELECT {{columns}}, COALESCE(f.volume_hint, ''), '1' FROM {{source}} f
        WHERE {{scope}} AND f.content_id IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM content_chapter c WHERE c.content_id = f.content_id)
            AND NOT EXISTS (SELECT 1 FROM active_inferred_volume_chapters inferred WHERE inferred.content_id = f.content_id)
            AND {{FinishedOneShot}}
        """;

    internal static void BackfillBookNumbers(SqliteConnection database, SqliteCommand command)
    {
        database.CreateFunction<string, string?>("volume_hint_for", path => BookNumbers.FromPath(path).Volume, isDeterministic: true);
        database.CreateFunction<string, string?>("chapter_hint_for", path => BookNumbers.FromPath(path).Chapter, isDeterministic: true);
        command.CommandText = "UPDATE library_file SET volume_hint = volume_hint_for(relative_path), chapter_hint = chapter_hint_for(relative_path);";
        command.ExecuteNonQuery();
    }

    internal string? ReadLocalSeriesTitle(Guid root, string seriesKey, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        command.CommandText = """
            SELECT MIN(f.series_title), MIN(f.relative_path)
            FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND f.series_key = $series
            """ + SeriesVisibility(published);
        using var rows = command.ExecuteReader();
        if (!rows.Read() || ReadText(rows, 1) is not { } path) return null;

        var detected = ReadText(rows, 0);
        var filename = Path.GetFileNameWithoutExtension(path);
        var title = (detected is null ? DoujinFilename.Parse(filename)?.Title ?? filename :
            DoujinFilename.LookupOverride(detected) is { Length: > 0 } lookup ? lookup : detected).Trim();
        if (title.Length == 0) title = filename;
        if (title.Length <= 300) return title;
        return title[..(char.IsHighSurrogate(title[299]) ? 299 : 300)];
    }

    // A linked-only route has no filesystem root. Resolve both halves of its key
    // through the canonical work before exposing metadata or local cover bytes.
    private static string? LinkedMetadataId(SqliteCommand command, string key)
    {
        if (!LibraryEndpoints.IsSeriesKey(key)) return null;
        command.Parameters.AddWithValue("$linkedWork", key[..32]);
        command.Parameters.AddWithValue("$linkedMetadata", key[32..]);
        command.CommandText = $$"""
            SELECT m.id FROM series_metadata m JOIN catalog_work_alias a ON a.work_key=m.id
            WHERE m.id=$linkedMetadata AND m.series_key='extension/'||m.id AND a.work_id=$linkedWork
              AND NOT EXISTS (SELECT 1 FROM catalog_work_alias local
                JOIN content_metadata cm ON cm.metadata_id=local.work_key
                JOIN library_file f ON f.content_id=cm.content_id WHERE local.work_id=a.work_id {{LibraryVisibility}})
              AND EXISTS (SELECT 1 FROM extension_work_link l
                LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
                WHERE coalesce(r.work_id,l.work_id)=a.work_id)
            """;
        return command.ExecuteScalar() as string;
    }

    public SeriesDetails? ReadSeriesDetails(Guid root, string seriesKey, Guid owner, bool published, int? filesPageSize = null,
        bool openFiles = false, bool includeSources = false)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        if (root == Guid.Empty)
        {
            using var linked = database.CreateCommand();
            linked.Transaction = transaction;
            if (!published || LinkedMetadataId(linked, seriesKey) == null) return null;
            return new(ReadMetadataById(linked, "$linkedMetadata"), 0, 0, [], [], null, 0, [], [], [], 0,
                new Dictionary<string, string>(), new Dictionary<string, VolumeCoverage>(), new Dictionary<string, bool>(),
                "chapters", seriesKey[..32]);
        }
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        if (!GroupExists(command, published) && !HasStoredSeriesMetadata(command)) return null;

        var metadata = ReadMetadata(command);
        command.Parameters.AddWithValue("$owner", owner);
        AddWorkKey(command, root);
        var workId = command.Parameters["$workId"].Value as string;
        var visible = SeriesVisibility(published);
        var coverage = ScopedGroupCoverage(published);
        command.Parameters.AddWithValue("$released", metadata?.TotalChapters ?? 0);
        var (chapters, volumeCoverage, volumeStatus, chapterSummary, reading) =
            ReadSeriesChapterStructure(command, root, owner, published, metadata?.TotalChapters);
        chapterSummary = chapterSummary with
        {
            ReportedChapterSource = metadata?.TotalChapters is not null ? metadata.FieldOrigins?.GetValueOrDefault("chapters")?.Source : null,
        };

        command.CommandText = """
            SELECT DISTINCT volume_hint FROM library_file_numbered f WHERE root_id = $root AND
            """ + " " + GroupSeriesKeys + """
                 AND volume_hint IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM content_chapter c WHERE c.content_id = f.content_id)
                AND NOT EXISTS (SELECT 1 FROM active_inferred_volume_chapters inferred WHERE inferred.content_id = f.content_id)
            """ + visible;
        var volumes = chapters.Select(chapter => chapter.Volume).OfType<string>().ToHashSet(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read()) volumes.Add(rows.GetString(0));
        }

        command.CommandText = "WITH covered AS (" + coverage + "), volume_archive AS (" + GroupVolumeArchives
            + "), readable AS (" + ReadableGroupFiles + visible + $$"""
            )
            , volume_paths AS (
                SELECT a.volume, f.content_id, MIN(f.relative_path) AS relative_path
                FROM volume_archive a JOIN readable f ON f.content_id = a.content_id GROUP BY a.volume, f.content_id
            ), ranked AS (
                SELECT v.volume, v.content_id, COUNT(*) OVER (PARTITION BY v.volume) AS release_count,
                    ROW_NUMBER() OVER (PARTITION BY v.volume ORDER BY preference.content_id IS NOT NULL DESC,
                        p.updated_at DESC, v.relative_path, v.content_id) AS priority,
                    COUNT(*) OVER (PARTITION BY v.content_id) = 1 AS single_volume,
                    MAX(COALESCE(p.completed, 0)) OVER (PARTITION BY v.volume) AS completed_volume
                FROM volume_paths v LEFT JOIN reading_progress p ON p.owner_id = $owner AND p.content_id = v.content_id
                    AND {{ReadingActivity("p")}}
                LEFT JOIN volume_file_preference preference ON preference.owner_id = $owner AND preference.root_id = $root
                    AND preference.work_id = $workId AND preference.volume = v.volume AND preference.content_id = v.content_id
            )
            SELECT ranked.volume, ranked.content_id, ranked.release_count,
                CASE WHEN EXISTS (
                    SELECT 1 FROM library_file_numbered f WHERE f.root_id = $root AND {{GroupSeriesKeys}}
                        AND f.content_id = ranked.content_id AND f.volume_hint = ranked.volume AND f.chapter_hint IS NULL
                ) OR EXISTS (
                    SELECT 1 FROM edition_volume_release release JOIN edition_volume_manifest edition ON edition.id = release.manifest_id
                    WHERE release.content_id = ranked.content_id AND edition.volume = ranked.volume
                        AND edition.work_key IN ({{GroupWorkKeys}})
                ) THEN COALESCE(visibility.visible_count, progress.page_count, content.archive_page_count) END,
                CASE WHEN visibility.visibility_revision IS NULL THEN progress.page_index ELSE
                    progress.page_index - {{ReaderExcludedPageCount("ranked.content_id", "0", "progress.page_index")}} END, COALESCE(progress.completed, 0),
                ranked.release_count = 1 AND ranked.single_volume AND NOT EXISTS (
                    SELECT 1 FROM covered c WHERE c.content_id = ranked.content_id AND c.volume <> ranked.volume
                ) AS direct_archive, ranked.completed_volume,
                COALESCE(content.manual_volume = ranked.volume, 0)
            FROM ranked JOIN library_content content ON content.id = ranked.content_id
            LEFT JOIN active_reader_review_projection visibility ON visibility.content_id = ranked.content_id
            LEFT JOIN reading_progress progress ON progress.content_id = ranked.content_id AND progress.owner_id = $owner
                AND {{ReadingActivity("progress")}}
            WHERE priority = 1;
            """;
        var volumeReading = new List<VolumeReading>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var pageCount = ReadInt(rows, 3);
                var pagesRead = rows.GetBoolean(6) ? ReadPages(pageCount, ReadInt(rows, 4), rows.GetBoolean(5)) : null;
                volumeReading.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2), pageCount, pagesRead, rows.GetBoolean(7), rows.GetBoolean(8)));
            }
        }
        var indexedVolumes = volumes.Count;
        var ownedVolumes = volumes.OrderBy(Numeric).ToArray();
        command.CommandText = "SELECT DISTINCT volume FROM edition_volume_manifest WHERE work_key IN (" + GroupWorkKeys +
            ") UNION SELECT volume FROM (" + VolumeLinks + ");";
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read()) volumes.Add(rows.GetString(0));
        }
        var listedVolumes = volumes.OrderBy(Numeric).ToArray();
        volumeReading.Sort((first, second) => Numeric(first.Volume).CompareTo(Numeric(second.Volume)));
        var catalogRead = chapterSummary.ReadChapterCount + chapterSummary.ApproximateReadChapterCount;
        command.CommandText = "SELECT volume, title FROM series_release_metadata WHERE series_id = $work AND chapter = '' AND title IS NOT NULL;";
        var volumeTitles = new Dictionary<string, string>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read()) volumeTitles.Add(rows.GetString(0), rows.GetString(1));
        }
        var providerLinks = metadata is null ? null : ReadDetailsProviderLinks(command);
        var progressProviders = ReadMetadataProviderConfiguration(database, transaction).Providers.Where(item => item.AllowsManual).ToArray();
        var canRefreshProgress = providerLinks?.Any(link => progressProviders.Any(item => item.Id == link.Provider) &&
            MetadataProviderCapabilities.CanRefreshPublication(link.Provider)) == true;
        var defaultView = published ? ReadDefaultInventoryView(command, metadata?.TotalChapters ?? 0, metadata?.TotalVolumes ?? 0) : null;
        SeriesFilesSnapshot? initialFiles = null;
        if (published && filesPageSize is { } limit && (openFiles || defaultView == "files"))
        {
            CoverCache.Attach(database, dataDirectory);
            initialFiles = new(ReadFiles(root, 0, limit, seriesKey, "", null, "library", includeCoverage: true,
                    owner: owner, snapshot: transaction),
                ReadReleaseFolders(root, seriesKey, "library", null, transaction),
                ReadReleaseLayouts(root, seriesKey, transaction));
        }
        var hasLinkedSources = false;
        if (published && includeSources && workId != null)
        {
            command.Parameters.AddWithValue("$sourceWork", workId);
            command.CommandText = """
                SELECT 1 FROM extension_work_link WHERE work_id=$sourceWork
                UNION ALL
                SELECT 1 FROM catalog_work_redirect r JOIN extension_work_link l ON l.work_id=r.previous_id
                WHERE r.work_id=$sourceWork LIMIT 1
                """;
            hasLinkedSources = command.ExecuteScalar() != null;
        }
        return new(metadata, chapterSummary.OwnedChapterCount, chapterSummary.OwnedReadChapterCount, listedVolumes,
            chapters.OrderBy(chapter => Numeric(chapter.Volume)).ThenBy(chapter => Numeric(chapter.Chapter)).Take(500).ToArray(),
            reading,
            indexedVolumes, volumeReading.Select(volume => volume.Volume).ToArray(), volumeReading, ownedVolumes, catalogRead, volumeTitles, volumeCoverage, volumeStatus,
            defaultView, workId, providerLinks, canRefreshProgress, chapterSummary, initialFiles, hasLinkedSources);
    }

    private (List<LibraryChapter> Chapters, Dictionary<string, VolumeCoverage> Coverage, Dictionary<string, bool> Status,
        ChapterCountSummary Summary, SeriesReading? Reading) ReadSeriesChapterStructure(
        SqliteCommand command, Guid root, Guid owner, bool published, int? reported)
    {
        // Reuse the scoped catalog for the overview, counts and resume. Read resume rows last,
        // so we can return the first match after the summary and all volume statuses are available.
        command.CommandText = VolumeStatusCatalog(published) + FileCompletionStatus + $$"""
            SELECT 0 AS section, volume, chapter, completed, readable_count, content_id, preferred, canonical_id,
                NULL, NULL, NULL, NULL, NULL AS last_read, NULL AS file_path
            FROM catalog WHERE NOT missing AND NOT EXISTS (
                SELECT 1 FROM catalog alias WHERE alias.canonical_id = catalog.canonical_id AND alias.chapter = catalog.chapter
                    AND alias.volume <> '' AND catalog.volume = '')
            UNION ALL
            SELECT 1, status.volume, status.completed, c.chapter_count, c.page_count, c.owned, c.completed,
                NULL, NULL, NULL, NULL, NULL, NULL, NULL
            FROM volume_status status LEFT JOIN chapter_status c USING(volume)
            UNION ALL
            SELECT 2, {{ChapterCountSummaryFields}}, NULL, NULL FROM catalog_logical
            UNION ALL
            SELECT 3, f.content_id, f.relative_path, f.series_title, {{ReaderDisplayPageIndex("f.content_id", "p.page_index", "visibility")}},
                COALESCE(visibility.visible_count, p.page_count),
                COALESCE(p.completed, 0) OR COALESCE(c.completed, v.completed, 0), c.next_chapter, v.content_id IS NOT NULL,
                COALESCE(p.resume_at_ending AND p.completed, 0), f.id, f.series_key, p.updated_at, f.relative_path
            FROM library_file f JOIN readable_files r ON r.content_id = f.content_id AND r.relative_path = f.relative_path
            LEFT JOIN file_chapters c ON c.content_id = f.content_id
            LEFT JOIN file_volumes v ON v.content_id = f.content_id
            LEFT JOIN active_reader_review_projection visibility ON visibility.content_id = f.content_id
            LEFT JOIN reading_progress p ON p.owner_id = $owner AND p.content_id = f.content_id
                AND {{ReadingActivity("p")}}
            WHERE f.root_id = $root
            ORDER BY section, last_read DESC, file_path;
            """;
        var chapters = new List<LibraryChapter>();
        var coverage = new Dictionary<string, VolumeCoverage>();
        var status = new Dictionary<string, bool>();
        ChapterCountSummary? summary = null;
        SeriesReading? reading = null;

        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var section = rows.GetInt32(0);
                switch (section)
                {
                    case 0:
                        var volume = rows.GetString(1);
                        var count = rows.GetInt32(4);
                        chapters.Add(new(volume.Length == 0 ? null : volume, rows.GetString(2), count == 1 ? rows.GetString(5) : null,
                            count, rows.GetBoolean(3), ReadText(rows, 6), ChapterId: ReadText(rows, 7)));
                        break;
                    case 1:
                        var number = rows.GetString(1);
                        if (number.Length == 0) break;
                        status.Add(number, rows.GetBoolean(2));
                        if (!rows.IsDBNull(3))
                            coverage.Add(number, new(rows.GetInt32(3), rows.IsDBNull(4) ? null : rows.GetInt64(4),
                                rows.GetBoolean(5), rows.GetBoolean(6)));
                        break;
                    case 2:
                        summary = ReadChapterCountSummaryRow(rows, 1, reported);
                        break;
                    case 3:
                        reading = ReadSeriesReading(rows, root, owner, published,
                            summary!.ReadChapterCount > 0 || status.Values.Any(completed => completed));
                        break;
                }
                if (section == 3) break;
            }
        }
        // The aggregate supplies a row even for an empty catalog.
        var result = summary!;
        if (published && reported is > 0)
            result = result with { ApproximateReadChapterCount = ReadEstimatedChapterProgress(command, reported.Value) };
        return (chapters, coverage, status, result, reading);
    }

    private static ProviderIdentity[] ReadDetailsProviderLinks(SqliteCommand command)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        return command.ExecuteScalar() is string id ? ReadProviderLinks(command.Connection!, command.Transaction!, id) : [];
    }

    private static string ReadDefaultInventoryView(SqliteCommand command, int totalChapters, int totalVolumes)
    {
        command.Parameters.AddWithValue("$totalChapters", totalChapters);
        command.Parameters.AddWithValue("$totalVolumes", totalVolumes);
        command.CommandText = $$"""
            WITH scoped AS MATERIALIZED (
                SELECT f.* FROM library_file_numbered f
                WHERE f.root_id = $root AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}}
            ), covered AS MATERIALIZED (
                {{IndexedChapterRows("scoped", "f.content_id", "1")}}
            ), volume_archives AS MATERIALIZED (
                {{IndexedVolumeArchives("scoped", "1")}}
            ), chapter_releases AS MATERIALIZED (
                SELECT c.* FROM covered c WHERE NOT EXISTS (
                    SELECT 1 FROM volume_archives a WHERE a.content_id = c.content_id)
            )
            SELECT (SELECT COUNT(DISTINCT content_id) FROM volume_archives),
                (SELECT COUNT(DISTINCT content_id) FROM chapter_releases),
                (SELECT COUNT(DISTINCT volume) FROM volume_archives
                    WHERE CAST(CAST(volume AS INTEGER) AS TEXT) = volume AND CAST(volume AS INTEGER) BETWEEN 1 AND $totalVolumes),
                (SELECT COUNT(*) FROM (SELECT DISTINCT volume, chapter FROM chapter_releases));
            """;
        using var rows = command.ExecuteReader();
        rows.Read();
        var volumeFiles = rows.GetInt64(0);
        var chapterFiles = rows.GetInt64(1);
        if (volumeFiles == 0) return chapterFiles > 0 ? "chapters" : "files";
        if (chapterFiles == 0) return "volumes";

        if (totalVolumes > 0 && totalChapters > 0)
        {
            // Compare the fractions exactly by cross multiplication.
            var volumeCoverage = rows.GetInt64(2) * totalChapters;
            var chapterCoverage = rows.GetInt64(3) * totalVolumes;
            if (volumeCoverage != chapterCoverage) return volumeCoverage > chapterCoverage ? "volumes" : "chapters";
        }

        return volumeFiles > chapterFiles ? "volumes" : "chapters";
    }

    private const string FileCompletionStatus = """
            , completion_by_chapter AS (
                SELECT canonical_id, MIN(completed) AS completed FROM catalog WHERE canonical_id IS NOT NULL GROUP BY canonical_id
            ), file_chapter_rows AS (
                SELECT asset.content_id, anchor.label AS chapter,
                    CASE WHEN state.completion_conflict THEN 0 ELSE COALESCE(state.completed, catalog.completed, progress.completed, 0) END AS completed
                FROM chapter_assets asset JOIN canonical_chapter anchor ON anchor.id = asset.canonical_id
                LEFT JOIN chapter_state state ON state.canonical_id = asset.canonical_id
                LEFT JOIN completion_by_chapter catalog ON catalog.canonical_id = asset.canonical_id
                LEFT JOIN reading_progress progress ON progress.owner_id = $owner AND progress.content_id = asset.content_id
                UNION
                SELECT c.content_id, c.chapter, catalog.completed FROM coverage c JOIN catalog USING (volume, chapter)
                WHERE catalog.canonical_id IS NULL
            ), file_chapter_order AS (
                SELECT content_id, chapter, completed,
                    ROW_NUMBER() OVER (PARTITION BY content_id ORDER BY completed, chapter_sort(chapter), chapter) AS position
                FROM file_chapter_rows
            ), file_chapters AS (
                SELECT content_id, MIN(completed) AS completed,
                    MAX(CASE WHEN NOT completed AND position = 1 THEN chapter END) AS next_chapter
                FROM file_chapter_order GROUP BY content_id
            ), file_volumes AS (
                SELECT a.content_id, MIN(v.completed) AS completed
                FROM archives_by_volume a JOIN volume_status v USING(volume) GROUP BY a.content_id
            )
            """;

    private SeriesReading? ReadSeriesReading(SqliteDataReader rows, Guid root, Guid owner, bool published, bool finishedFile)
    {
        SeriesReading? first = null;
        CoverOrder firstOrder = default;
        var latest = true;
        do
        {
            var checkHandoff = latest && published && rows.GetBoolean(9);
            latest = false;
            if (checkHandoff && ReadResumeHandoff(root, rows.GetString(11), rows.GetString(10), rows.GetString(1), owner) is { } handoff)
                return new(handoff.ContentId, handoff.RelativePath, handoff.PageIndex, handoff.PageCount, true,
                    handoff.FileId, handoff.SeriesKey, handoff.AtEnding);
            if (rows.GetBoolean(6))
            {
                finishedFile = true;
                continue;
            }
            var path = rows.GetString(2);
            if (!rows.IsDBNull(4)) return new(rows.GetString(1), path, rows.GetInt32(4), rows.GetInt32(5), finishedFile);
            var nextChapter = ReadText(rows, 7);
            var order = nextChapter is null ? CoverOrder.ForFile(path, ReadText(rows, 3))
                : new CoverOrder(CoverOrder.ParseChapter(nextChapter) ?? decimal.MaxValue,
                    rows.GetBoolean(8) ? 0 : -1, BookNumbers.SortKey(nextChapter));
            if (first is not null && order.CompareTo(firstOrder) >= 0) continue;
            firstOrder = order;
            first = new(rows.GetString(1), path, null, null, false);
        }
        while (rows.Read());

        return first is null ? null : first with { HasFinishedFile = finishedFile };
    }

    public SeriesMetadata? SaveMetadata(Guid root, string seriesKey, SeriesMetadata metadata, bool published, bool useProviderTags,
        SeriesFileReview[]? reviewFiles, PreparedSeriesCover? cover, long? importRevision = null, string? draftRevision = null,
        bool composedReview = false, bool clearMetadata = false, ProviderLinkEdit[]? linkEdits = null,
        IReadOnlyDictionary<string, SeriesMetadata[]>? fieldReviews = null, string[]? genres = null, EditablePublicationFacts? publicationFacts = null,
        string? suggestionRevision = null, string[]? suggestionProviders = null, bool attachExisting = false,
        Action<string>? reportFailure = null, string? releaseBatch = null, string? savedDraftReview = null)
    {
        using var database = OpenCoverDatabase();
        if (suggestionRevision is not null) database.DefaultTimeout = 2;
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        SeriesMetadata? Reject(string message)
        {
            reportFailure?.Invoke(message);
            return null;
        }
        if (!MatchesImportRevision(command, importRevision))
            return Reject("IMPORT_REVISION_CHANGED: Import inventory changed after this review. Refresh Import, reopen this series and review the current files.");
        if (!MatchesDraftRevision(command, draftRevision))
            return Reject("DRAFT_REVISION_CHANGED: The metadata draft changed after it was opened. Reload the draft and reapply your edits.");
        if (!GroupExists(command, published))
            return Reject("SERIES_NOT_FOUND: The selected series is no longer in this inventory view. Refresh the list and select the current group.");
        if (GroupHasActiveIntakeTransfer(command))
            return Reject("TRANSFER_IN_PROGRESS: This series has an active file transfer. Wait for it to finish, then refresh and review again.");
        var usesSavedDraft = !published && IsSavedDraftReview(command, draftRevision, savedDraftReview);
        if (suggestionRevision is not null && (published || !usesSavedDraft &&
                !MatchesSuggestionRevision(command, suggestionRevision, suggestionProviders)))
            return Reject("SUGGESTION_REVISION_CHANGED: The selected cached metadata suggestion is no longer valid. Search or review the latest suggestions again.");
        if (!published && !BindReviewedFiles(command, reviewFiles))
            return Reject("REVIEWED_FILES_CHANGED: None of the reviewed file/content identities still match this group. Refresh Import and review the files again.");

        command.CommandText = "SELECT " + MetadataIdForGroup;
        var currentWork = command.ExecuteScalar() as string;
        var compatibleWork = !published && attachExisting && linkEdits is null
            ? FindCompatibleSuggestionWork(database, transaction, metadata.ProviderIdentities) : null;
        var existingSuggestionWork = currentWork is null || currentWork == compatibleWork ? compatibleWork : null;
        if (linkEdits is not null && !CanEditProviderLinks(command, linkEdits, reportFailure) ||
            composedReview && existingSuggestionWork is null && !CanWriteReviewedProviderLinks(command, metadata.ProviderIdentities, reportFailure)) return null;

        if (existingSuggestionWork is { } existingWork)
        {
            if (usesSavedDraft)
                return Reject("EXISTING_WORK_REQUIRES_REVIEW: A Library series already uses this provider listing. Review the attachment before using its saved metadata.");
            if (GroupHasActiveDeletion(command))
                return Reject("DELETION_IN_PROGRESS: Wait for the deletion to finish, then refresh Import.");
            if (!MatchesAttachmentDraftRevision(command, draftRevision))
                return Reject("DRAFT_REVISION_CHANGED: The import draft changed. Reload and review it before attaching files.");
            if (reviewFiles is { Length: 0 })
                return Reject("NO_REVIEWED_FILES: Select files to review before confirming the existing work.");
            if (ValidateAttachmentFiles(command, existingWork, reviewFiles) is { } error) return Reject(error);
            if (AttachExistingWork(command, root, existingWork, currentWork is null, scoped: reviewFiles is not null,
                clearDraft: true, releaseBatch) is { } problem)
                return Reject(problem);
            var attached = ReadMetadataById(command, "$id");
            CommitCoverChanges(transaction);
            return attached;
        }

        var picture = cover?.Picture;
        if (cover?.CandidateId is { } candidate && (picture = ReadCoverCandidate(command, candidate, published)) is null)
            return Reject($"COVER_CANDIDATE_CHANGED: Cover candidate {candidate} is no longer available. Refresh the cover picker and choose a current cover.");

        var saved = WriteMetadata(command, metadata, attachFiles: !published, useProviderTags: useProviderTags,
            scoped: !published && reviewFiles is not null,
            clearMetadata: clearMetadata, fieldReviews: fieldReviews, genres: genres, publicationFacts: publicationFacts);
        WriteReviewedCover(command, root, cover, picture);
        if (linkEdits is { Length: > 0 })
        {
            ApplyProviderLinkEdits(command, (string)command.Parameters["$id"].Value!, linkEdits);
        }
        if (!published)
        {
            PublishImportDecisions(command);
            ClearImportDraft(command);
        }
        AddWorkKey(command, root);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        if (!published && PublishIntakeReleaseAssignments(command, root, reviewedOnly: reviewFiles is not null, releaseBatch: releaseBatch) is { } releaseProblem)
            return Reject(releaseProblem);
        CommitCoverChanges(transaction);
        return saved;
    }

    public bool ConfirmFileAssociation(Guid root, string seriesKey, string fileId, string contentId)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, seriesKey);
        command.Parameters.AddWithValue("$file", fileId);
        command.Parameters.AddWithValue("$content", contentId);
        command.CommandText = """
            INSERT INTO content_metadata(content_id, metadata_id, reviewed_locations_only)
            SELECT f.content_id, metadata.id, 1 FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            JOIN series_metadata metadata ON metadata.id = (
            """ + " " + MetadataIdForGroup + """
            )
            WHERE f.root_id = $root AND f.series_key = $series AND f.id = $file AND f.content_id = $content
            ON CONFLICT(content_id) DO NOTHING;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT OR IGNORE INTO file_association_review(file_id, content_id)
            SELECT f.id, f.content_id FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            JOIN content_metadata link ON link.content_id = f.content_id
            JOIN series_metadata metadata ON metadata.id = link.metadata_id
            WHERE f.root_id = $root AND f.series_key = $series AND f.id = $file AND f.content_id = $content AND
            """ + " " + LinkedSeriesScope("f", "metadata") + ";";
        command.ExecuteNonQuery();
        command.CommandText = """
            SELECT 1 FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND f.series_key = $series AND f.id = $file AND f.content_id = $content AND
            """ + " " + ConfirmedSeries;
        var linked = command.ExecuteScalar() is not null;
        if (linked) RecordLibraryAdditions(command, "f.content_id = $content");
        if (linked)
        {
            PublishImportDecisions(command, fileId);
            AddWorkKey(command, root);
            RecordChapterIdentities(database, command, GroupWorkKeys);
            if (PublishIntakeReleaseAssignments(command, root, onlyFile: fileId) is not null) return false;
        }
        CommitCoverChanges(transaction);
        return linked;
    }

    private static SeriesMetadata WriteMetadata(SqliteCommand command, SeriesMetadata metadata, bool attachFiles = true, bool useProviderTags = false,
        bool scoped = false, bool clearMetadata = false,
        IReadOnlyDictionary<string, SeriesMetadata[]>? fieldReviews = null, string[]? genres = null, EditablePublicationFacts? publicationFacts = null)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var previousId = command.ExecuteScalar() as string;
        var existing = ReadMetadata(command);
        metadata = PrepareMetadataWrite(metadata, existing, useProviderTags, clearMetadata, fieldReviews, genres, publicationFacts);
        var now = DateTimeOffset.UtcNow;
        var id = previousId ?? Guid.NewGuid().ToString("N");
        WriteMetadataRow(command, metadata, id, now);
        SaveDiscoveredProviderLinks(command, id, metadata.ProviderIdentities);
        BindMetadataToGroup(command, previousId, attachFiles, scoped);
        return metadata;
    }

    private static SeriesMetadata PrepareMetadataWrite(SeriesMetadata metadata, SeriesMetadata? existing,
        bool useProviderTags, bool clearMetadata, IReadOnlyDictionary<string, SeriesMetadata[]>? fieldReviews,
        string[]? genres, EditablePublicationFacts? publicationFacts)
    {
        if (metadata.ProviderDetails is null && existing is not null)
            metadata = metadata with { ProviderDetails = existing.ProviderDetails };
        if (clearMetadata)
        {
            var cleared = MetadataRefreshPlan.ClearEditable(metadata);
            metadata = metadata with { ProviderDetails = cleared.ProviderDetails, FieldOrigins = null,
                ManualTags = metadata.ManualTags ?? [], ManualAuthor = "", ManualArtist = "",
                StaffEdits = metadata.StaffEdits ?? [] };
        }
        if (genres is not null || publicationFacts is not null)
            metadata = MetadataRefreshPlan.WithEditableDetails(metadata, genres, publicationFacts);
        if (metadata.SummaryMarkup is null && metadata.Summary is { } summary && summary == existing?.Summary)
            metadata = metadata with { SummaryMarkup = existing.SummaryMarkup };
        metadata = metadata with
        {
            ManualTags = useProviderTags ? null : metadata.ManualTags ?? existing?.ManualTags,
            ManualAuthor = metadata.ManualAuthor is { } author ? author.Length == 0 ? null : author : existing?.ManualAuthor,
            ManualArtist = metadata.ManualArtist is { } artist ? artist.Length == 0 ? null : artist : existing?.ManualArtist,
        };

        metadata = MetadataRefreshPlan.NormalizeAlternateTitles(metadata with
        {
            ProviderTitle = null,
            TitleVariants = metadata.TitleVariants ?? (clearMetadata ? null : existing?.TitleVariants),
        });
        metadata = SeriesStaff.PrepareWrite(clearMetadata ? null : existing, metadata);
        if (fieldReviews is { Count: > 0 })
            metadata = MetadataRefreshPlan.AttributeReviewedFields(metadata, clearMetadata ? null : existing, fieldReviews);
        metadata = metadata with { FieldOrigins = metadata.FieldOrigins ??
            MetadataRefreshPlan.TrackWrite(clearMetadata ? null : existing, metadata) };
        if (metadata.FieldOrigins.GetValueOrDefault("volumes")?.Source == MangaBakaProvider.Definition.Id)
            metadata = MangaBakaMetadataProvider.RemoveLegacyVolumeCount(metadata);
        return metadata;
    }

    internal SeriesMetadata? SaveLinkedMetadata(string key, SeriesMetadata metadata, bool useProviderTags,
        string[]? genres, EditablePublicationFacts? facts)
    {
        using var db = OpenDatabase();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        if (LinkedMetadataId(command, key) is not { } id ||
            ReadMetadataById(command, "$linkedMetadata") is not { } previous) return null;
        command.CommandText = "SELECT 1 FROM content_metadata WHERE metadata_id=$linkedMetadata LIMIT 1";
        if (command.ExecuteScalar() != null) return null;
        metadata = PrepareMetadataWrite(metadata, previous, useProviderTags, false, null, genres, facts);
        command.Parameters.AddWithValue("$series", "extension/" + id);
        WriteMetadataRow(command, metadata, id, DateTimeOffset.UtcNow);
        tx.Commit();
        return metadata;
    }

    internal static void WriteMetadataRow(SqliteCommand command, SeriesMetadata metadata, string id, DateTimeOffset now)
    {
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$title", metadata.Title);
        command.Parameters.AddWithValue("$kind", metadata.Kind);
        command.Parameters.AddWithValue("$alternate", (object?)metadata.AlternateTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("$alternates", JsonSerializer.Serialize(metadata.AlternateTitles));
        command.Parameters.AddWithValue("$summary", (object?)metadata.Summary ?? DBNull.Value);
        command.Parameters.AddWithValue("$markup", (object?)metadata.SummaryMarkup ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", (object?)metadata.Status ?? DBNull.Value);
        command.Parameters.AddWithValue("$chapters", (object?)metadata.TotalChapters ?? DBNull.Value);
        command.Parameters.AddWithValue("$volumes", (object?)metadata.TotalVolumes ?? DBNull.Value);
        var providerDetails = metadata.ProviderDetails is { } details ? JsonSerializer.Serialize(details) : null;
        command.Parameters.AddWithValue("$providerDetails", (object?)providerDetails ?? DBNull.Value);
        var manualTags = metadata.ManualTags is { } tags ? JsonSerializer.Serialize(tags) : null;
        command.Parameters.AddWithValue("$manualTags", (object?)manualTags ?? DBNull.Value);
        command.Parameters.AddWithValue("$author", (object?)metadata.ManualAuthor ?? DBNull.Value);
        command.Parameters.AddWithValue("$artist", (object?)metadata.ManualArtist ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$origins", JsonSerializer.Serialize(metadata.FieldOrigins));
        command.Parameters.AddWithValue("$titleVariants", metadata.TitleVariants is { } titles ? JsonSerializer.Serialize(titles) : DBNull.Value);
        command.Parameters.AddWithValue("$staff", metadata.SavedStaff is { } staff ? JsonSerializer.Serialize(staff) : DBNull.Value);
        command.CommandText = """
            INSERT INTO series_metadata(id, series_key, title, alternate_title, kind, summary, status, total_chapters, total_volumes,
                provider_details, manual_tags, updated_at, alternate_titles, summary_markup, manual_author, manual_artist, field_origins, staff_credits, title_variants)
                VALUES ($id, $series, $title, $alternate, $kind, $summary, $status, $chapters, $volumes, $providerDetails, $manualTags, $now,
                    $alternates, $markup, $author, $artist, $origins, $staff, $titleVariants)
            ON CONFLICT(id) DO UPDATE SET title = excluded.title, kind = excluded.kind, alternate_title = excluded.alternate_title,
                summary = excluded.summary, status = excluded.status, total_chapters = excluded.total_chapters,
                total_volumes = excluded.total_volumes,
                provider_details = excluded.provider_details, manual_tags = excluded.manual_tags, updated_at = excluded.updated_at,
                alternate_titles = excluded.alternate_titles, summary_markup = excluded.summary_markup,
                manual_author = excluded.manual_author, manual_artist = excluded.manual_artist, field_origins = excluded.field_origins,
                staff_credits = excluded.staff_credits, title_variants = excluded.title_variants;
            """;
        command.ExecuteNonQuery();
    }

    private static void BindMetadataToGroup(SqliteCommand command, string? previousId, bool attachFiles, bool scoped)
    {
        command.CommandText = """
            INSERT INTO series_metadata_binding(root_id, series_key, metadata_id) VALUES ($root, $series, $id)
            ON CONFLICT(root_id, series_key) DO UPDATE SET metadata_id = excluded.metadata_id;
            """;
        command.ExecuteNonQuery();
        if (attachFiles && !scoped || previousId is not null && previousId != (string)command.Parameters["$id"].Value!)
            AttachSeriesMetadata(command, previousId, attachFiles && !scoped);
        if (scoped)
            AttachReviewedFiles(command);
        RecordGroupAdditions(command);
    }

    private static void AttachSeriesMetadata(SqliteCommand command, string? previousId = null, bool attachNew = true)
    {
        command.Parameters.AddWithValue("$previousMetadata", (object?)previousId ?? DBNull.Value);
        command.Parameters.AddWithValue("$attachNew", attachNew);
        command.CommandText = """
            INSERT INTO content_metadata(content_id, metadata_id)
                SELECT DISTINCT f.content_id,
            """ + " " + MetadataIdForGroup + """
             FROM library_file f
            WHERE f.root_id = $root AND f.series_key = $series AND f.content_id IS NOT NULL
                AND ($attachNew OR EXISTS (SELECT 1 FROM content_metadata link WHERE link.content_id = f.content_id
                    AND link.metadata_id = $previousMetadata))
            ON CONFLICT(content_id) DO UPDATE SET metadata_id = excluded.metadata_id
            WHERE content_metadata.metadata_id = $previousMetadata;
            """;
        command.ExecuteNonQuery();
        if (attachNew)
        {
            command.CommandText = """
                INSERT OR IGNORE INTO file_association_review(file_id, content_id)
                SELECT f.id, f.content_id FROM library_file f JOIN content_metadata link ON link.content_id = f.content_id
                WHERE f.root_id = $root AND f.series_key = $series AND link.reviewed_locations_only = 1 AND link.metadata_id =
                """ + MetadataIdForGroup + ";";
            command.ExecuteNonQuery();
        }
    }

    private const string MetadataColumns = """
        m.title, m.kind, m.alternate_title, m.summary, m.status, m.total_chapters, m.total_volumes,
        EXISTS(SELECT 1 FROM series_metadata_provider WHERE series_id = m.id),
        m.provider_details, m.manual_tags, m.alternate_titles, m.summary_markup, m.manual_author, m.manual_artist, m.field_origins, m.staff_credits, m.title_variants
        """;

    private static SeriesMetadata? ReadMetadata(SqliteCommand command) => ReadMetadataById(command, MetadataIdForGroup);

    private static SeriesMetadata? ReadMetadataById(SqliteCommand command, string id)
    {
        command.CommandText = "SELECT " + MetadataColumns + " FROM series_metadata m WHERE m.id = " + id;
        return ReadMetadataRow(command);
    }

    private static SeriesMetadata? ReadMetadataRow(SqliteCommand command)
    {
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;

        var details = ReadText(rows, 8) is { } stored ? JsonSerializer.Deserialize<MetadataDetails>(stored) : null;
        var hasProviderLinks = rows.GetBoolean(7);
        var summary = ReadText(rows, 3);
        var summaryMarkup = ReadText(rows, 11);
        return new(rows.GetString(0), rows.GetString(1), ReadText(rows, 2),
            hasProviderLinks && summaryMarkup is null ? MetadataDescriptions.ToPlainText(summary) : summary, ReadText(rows, 4),
            ReadInt(rows, 5), ReadInt(rows, 6), details, ReadManualTags(rows, 9))
        {
            AlternateTitles = ReadAlternateTitles(rows, 10),
            SummaryMarkup = summaryMarkup,
            ManualAuthor = ReadText(rows, 12),
            ManualArtist = ReadText(rows, 13),
            FieldOrigins = ReadText(rows, 14) is { } origins ? JsonSerializer.Deserialize<Dictionary<string, MetadataFieldOrigin>>(origins) : null,
            TitleVariants = ReadText(rows, 16) is { } variants ? JsonSerializer.Deserialize<MetadataTitleVariant[]>(variants) : null,
            SavedStaff = ReadText(rows, 15) is { } staff ? JsonSerializer.Deserialize<SeriesStaffCredit[]>(staff) : null,
        };
    }

    private static string[] ReadAlternateTitles(SqliteDataReader rows, int column) =>
        ReadText(rows, column) is { } titles ? JsonSerializer.Deserialize<string[]>(titles) ?? [] : [];

    private static SeriesTag[]? ReadManualTags(SqliteDataReader rows, int index) =>
        ReadText(rows, index) is { } json ? JsonSerializer.Deserialize<SeriesTag[]>(json) : null;

    public bool SaveCoverage(Guid root, string seriesKey, string contentId, string volume, IReadOnlyList<SeriesChapter> chapters, bool wholeVolume, bool published)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        command.Parameters.AddWithValue("$content", contentId);
        if (!ContentInGroup(command, published)) return false;

        command.CommandText = """
            SELECT 1 FROM file_operation WHERE content_id = $content AND state IN ('applying', 'restoring') LIMIT 1;
            """;
        if (command.ExecuteScalar() is not null) return false;

        if (!published && StageImportCoverage(command, null, volume, chapters, wholeVolume))
        {
            transaction.Commit();
            return true;
        }
        WriteCoverage(command, volume, chapters, wholeVolume);
        RefreshCoversForCoverage(database, transaction, [contentId]);
        AddWorkKey(command, root);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        CommitCoverChanges(transaction);
        return true;
    }

    private static void WriteCoverage(SqliteCommand command, string volume, IReadOnlyList<SeriesChapter> chapters, bool wholeVolume)
    {
        command.Parameters.AddWithValue("$wholeVolume", wholeVolume ? volume : DBNull.Value);
        command.CommandText = """
            DELETE FROM content_chapter WHERE content_id = $content;
            UPDATE library_content SET manual_volume = $wholeVolume WHERE id = $content;
            """;
        command.ExecuteNonQuery();
        if (wholeVolume) MoveReviewedPageChaptersToVolume(command);
        command.CommandText = "INSERT INTO content_chapter(content_id, volume, chapter) VALUES ($content, $volume, $chapter);";
        var volumeParameter = command.Parameters.Add("$volume", SqliteType.Text);
        var chapterParameter = command.Parameters.Add("$chapter", SqliteType.Text);
        foreach (var chapter in chapters)
        {
            volumeParameter.Value = chapter.Volume ?? "";
            chapterParameter.Value = chapter.Chapter;
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<SeriesChapter>? ReadCoverage(Guid root, string seriesKey, string contentId, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        command.Parameters.AddWithValue("$content", contentId);
        if (!ContentInGroup(command, published)) return null;

        var clearDraft = false;
        if (!published)
        {
            command.CommandText = """
                SELECT draft.chapters, draft.whole_volume FROM import_file_coverage draft JOIN library_file f ON f.id = draft.file_id
                WHERE f.root_id = $root AND f.series_key = $series AND f.content_id = $content
                    AND f.content_id = draft.content_id ORDER BY f.id LIMIT 1;
                """;
            using var draft = command.ExecuteReader();
            if (draft.Read())
            {
                var chapters = JsonSerializer.Deserialize<SeriesChapter[]>(draft.GetString(0)) ?? [];
                if (chapters.Length != 0 || draft.GetBoolean(1))
                    return chapters.OrderBy(chapter => Numeric(chapter.Chapter)).ToArray();
                clearDraft = true;
            }
        }

        command.Parameters.AddWithValue("$clearDraft", clearDraft);
        command.CommandText = """
            SELECT volume, chapter, NULL FROM content_chapter WHERE content_id = $content AND NOT $clearDraft
            UNION ALL
            SELECT inferred.volume, chapter.value, inferred.source
            FROM active_inferred_volume_chapters inferred, json_each(inferred.chapters) chapter
            WHERE inferred.content_id = $content AND ($clearDraft OR NOT EXISTS (SELECT 1 FROM content_chapter c WHERE c.content_id = $content));
            """;
        var result = new List<SeriesChapter>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var volume = rows.GetString(0);
            result.Add(new(volume.Length == 0 ? null : volume, rows.GetString(1), ReadText(rows, 2)));
        }
        return result.OrderBy(chapter => Numeric(chapter.Chapter)).ToArray();
    }

    private static SqliteCommand GroupCommand(SqliteConnection database, SqliteTransaction transaction, Guid root, string seriesKey, bool published = false)
    {
        var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        BindSeriesGroup(command, seriesKey, published);
        return command;
    }

    private static bool GroupExists(SqliteCommand command, bool published = false)
    {
        command.CommandText = """
            SELECT 1 FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND f.series_key = $series
            """ + SeriesVisibility(published) + " LIMIT 1;";
        return command.ExecuteScalar() is not null;
    }

    private static bool ContentInGroup(SqliteCommand command, bool published = false)
    {
        command.CommandText = """
            SELECT 1 FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND f.content_id = $content AND
            """ + " " + GroupSeriesKeys + SeriesVisibility(published) + " LIMIT 1;";
        return command.ExecuteScalar() is not null;
    }

    private static decimal Numeric(string? value) => decimal.TryParse(value, NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
    private static string? ReadText(SqliteDataReader rows, int index) => rows.IsDBNull(index) ? null : rows.GetString(index);
    private static int? ReadInt(SqliteDataReader rows, int index) => rows.IsDBNull(index) ? null : rows.GetInt32(index);

    private static int StageKnownSeries(SqliteConnection database, Guid root, SqliteTransaction? transaction = null)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE scan_file AS f SET series_key = m.series_key
            FROM scan_hash h JOIN library_content c ON c.sha256 = h.sha256
            JOIN content_metadata cm ON cm.content_id = c.id JOIN series_metadata m ON m.id = cm.metadata_id
            WHERE f.relative_path = h.relative_path AND f.series_key <> m.series_key AND NOT EXISTS (
                SELECT 1 FROM series_metadata_binding alias
                WHERE alias.root_id = $root AND alias.series_key = f.series_key AND alias.metadata_id = m.id)
            AND NOT EXISTS (
                SELECT 1 FROM library_file previous JOIN import_file_split split ON split.file_id = previous.id
                WHERE previous.root_id = $root AND previous.relative_path = f.relative_path AND split.content_id = c.id);
            """;
        command.Parameters.AddWithValue("$root", root);
        return command.ExecuteNonQuery();
    }
}
