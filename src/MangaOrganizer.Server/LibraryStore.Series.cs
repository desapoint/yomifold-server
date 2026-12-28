using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record CoverReadingProgress(string Status, string? Unit, long Read, long Total)
{
    public string Scope => Unit switch { "chapters" => "identified-chapters", "volumes" => "volume-progress", _ => "local-files" };
}
internal sealed record RecentlyAddedSeries(Guid RootId, string SeriesKey, string Title, bool HasCover,
    string? CoverSeriesKey, DateTimeOffset AddedAt, string? CoverRevision);
internal sealed record LibrarySeriesLocation(Guid RootId, string SeriesKey);
internal sealed record CatalogSeries(Guid RootId, string Key, string Title, long FileCount, bool Suggested, bool HasCover, bool HasMetadata,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LookupQueued = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoverSeriesKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LookupTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SeriesFileReview>? ReviewFiles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasLocalCover = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LocalCoverCandidateId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoverReadingProgress? ReadingProgress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoverRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetadataCandidateGroup[]? MetadataSuggestions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MetadataSuggestionRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetadataCandidateGroup? AutomaticSuggestion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeriesMetadata? SavedMetadata = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProviderIdentity[]? SavedProviderLinks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExistingMatchId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeriesFileReview[]? PendingMatchFiles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LibraryMatchCandidate[]? LibraryMatches = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? SourceFolders = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceWork = null);

internal sealed partial class LibraryStore
{
    public LibrarySeriesLocation? FindPublishedSeries(Guid root, string seriesKey)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, seriesKey);
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (command.ExecuteScalar() is not string metadataId) return null;
        command.Parameters.AddWithValue("$metadataId", metadataId);
        command.CommandText = """
            SELECT f.root_id, f.series_key FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id
            WHERE cm.metadata_id = $metadataId
            """ + " " + LibraryVisibility + """

            ORDER BY (f.root_id = $root) DESC, (f.series_key = $series) DESC, f.root_id, f.series_key LIMIT 1;
            """;
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetGuid(0), reader.GetString(1)) : null;
    }
    internal static void InitializeSeries(SqliteConnection database, SqliteCommand command)
    {
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('library_file') WHERE name = 'series_key';";
        if ((long)command.ExecuteScalar()! == 0)
        {
            database.CreateFunction<string, string, string?>("series_candidate", SeriesSuggestions.CandidateTitle, isDeterministic: true);
            database.CreateFunction<string, string?, string>("series_key_for", SeriesSuggestions.Key, isDeterministic: true);
            command.CommandText = """
                ALTER TABLE library_file ADD COLUMN series_key TEXT;
                ALTER TABLE library_file ADD COLUMN series_title TEXT;
                WITH candidates AS MATERIALIZED (
                    SELECT f.id, series_candidate(f.relative_path, COALESCE(folder.path, root.path_key)) AS title
                    FROM library_file f JOIN library_root root ON root.id = f.root_id
                    LEFT JOIN library_folder folder ON folder.root_id = root.id
                )
                UPDATE library_file AS f SET series_title = candidates.title,
                    series_key = series_key_for(f.relative_path, candidates.title)
                FROM candidates WHERE f.id = candidates.id;
                """;
            command.ExecuteNonQuery();
        }

        command.CommandText = "CREATE INDEX IF NOT EXISTS library_file_series ON library_file(root_id, series_key, relative_path);";
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<RecentlyAddedSeries> ReadRecentlyAddedSeries()
    {
        using var database = OpenCoverDatabase();
        using var command = database.CreateCommand();
        command.CommandText = SeriesQuery("library", sort: "first-added") + $$"""
            SELECT root_id, series_key, title, has_cover, cover_key, addition_date, {{PublishedCoverRevision}}
            FROM folder_series candidate WHERE addition_date IS NOT NULL
            ORDER BY addition_date DESC, title COLLATE NOCASE, series_key, root_id LIMIT 12;
            """;
        command.Parameters.AddWithValue("$id", DBNull.Value);
        command.Parameters.AddWithValue("$seriesKey", DBNull.Value);
        using var rows = command.ExecuteReader();
        var items = new List<RecentlyAddedSeries>();
        while (rows.Read())
            items.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetBoolean(3),
                ReadText(rows, 4), rows.GetDateTimeOffset(5), ReadText(rows, 6)));
        return items;
    }

    private const string PublishedCoverRevision = """
        COALESCE((SELECT COALESCE(pref.etag, pref.revision) FROM series_cover_preference pref
                  WHERE pref.series_id = candidate.work_key),
            (SELECT COALESCE(image.etag, lower(hex(cover.sha256))) FROM published_series_cover cover
             LEFT JOIN artwork.image image ON image.sha256 = cover.sha256
             WHERE cover.root_id = candidate.root_id AND cover.series_key = candidate.series_key))
        """;

    private static string SeriesFileMetadataJoins => """
        LEFT JOIN content_metadata cm ON cm.content_id = f.content_id
        LEFT JOIN series_metadata linked ON linked.id = cm.metadata_id AND
        """ + " " + LinkedSeriesScope("f", "linked");

    private static string SeriesQuery(string? view = null, string? sort = null, bool scopeToFolder = false, bool withSources = false)
    {
        var published = view == "library";
        var firstAdded = sort == "first-added";
        var additionDate = sort switch
        {
            "first-added" => $"CASE WHEN COUNT({LibraryAddedAt}) = COUNT(*) THEN MIN({LibraryAddedAt}) END",
            "added" or "oldest-added" => "MAX(" + LibraryAddedAt + ")",
            "indexed" or "oldest-indexed" => "MAX(f.indexed_at)",
            _ => "NULL",
        };
        var cohortAddition = firstAdded
            ? "CASE WHEN COUNT(addition_date) OVER cohort = COUNT(*) OVER cohort THEN MIN(addition_date) OVER cohort END"
            : "MAX(addition_date) OVER cohort";
        var localCoverId = published ? """
            (SELECT lower(hex(winner.sha256)) FROM published_series_cover member JOIN published_series_cover winner
                ON winner.root_id = member.root_id AND winner.series_key = member.canonical_key
                WHERE member.root_id = f.root_id AND member.series_key = f.series_key)
            """ : """
            (SELECT lower(hex(cover.sha256)) FROM library_series_cover cover
                WHERE cover.root_id = f.root_id AND cover.series_key = f.series_key)
            """;
        // Give a folder-specific Import request a root index lookup.
        var folderFilter = scopeToFolder ? "f.root_id = $id" : "(f.root_id = $id OR $id IS NULL AND folder.kind IN ('library', 'both'))";
        // Project reviewed metadata only for the owner WebUI. No file, folder or reading identity is created.
        // A matching local binding supersedes the remote row, regardless of title or language count.
        var remote = withSources ? $$"""

            UNION ALL
            SELECT '00000000-0000-0000-0000-000000000000', a.work_id || min(m.id), min(m.title), 0, 0, max(m.updated_at), NULL, min(m.id), min(m.updated_at)
            FROM (SELECT DISTINCT coalesce(r.work_id,l.work_id) AS id FROM extension_work_link l
                  LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id) links
            JOIN catalog_work_alias a ON a.work_id=links.id
            JOIN series_metadata m ON m.id=a.work_key AND m.series_key='extension/'||m.id
            WHERE NOT EXISTS (
                SELECT 1 FROM catalog_work_alias other
                JOIN content_metadata cm ON cm.metadata_id=other.work_key
                JOIN library_file f ON f.content_id=cm.content_id
                WHERE other.work_id=links.id {{LibraryVisibility}}
            )
            GROUP BY a.work_id
            """ : "";
        var groups = $$"""
        WITH file_groups AS (
            SELECT f.root_id, f.series_key, MIN(COALESCE(f.series_title, f.relative_path)) AS path_title, COUNT(*) AS file_count,
                MAX(f.series_title IS NOT NULL) AS suggested, MAX(f.modified_at) AS latest,
                {{localCoverId}} AS local_cover_id,
        """ + " " + SharedSeriesId + " AS linked_metadata"
            + ", " + additionDate + " AS addition_date" + """

            FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
        """ + " " + SeriesFileMetadataJoins + $$"""

            WHERE {{folderFilter}}
        """ + (published ? "" : " AND ($seriesKey IS NULL OR f.series_key = $seriesKey)") + CatalogVisibility(view) + """

            GROUP BY f.root_id, f.series_key
        """ + remote + """

        ), local_series AS (
            SELECT g.root_id, g.series_key, m.provider_details, m.manual_tags, COALESCE(m.manual_tags, m.provider_details -> '$.Tags') AS tags, COALESCE(m.title, g.path_title) AS title, g.path_title, m.alternate_title, m.alternate_titles, g.file_count,
                g.suggested AND m.id IS NULL AS suggested, g.latest, g.addition_date, g.local_cover_id,
                g.local_cover_id IS NOT NULL AS has_local_cover, g.local_cover_id IS NOT NULL OR EXISTS(
                    SELECT 1 FROM series_cover_preference pref
                    WHERE pref.series_id = m.id
                ) AS has_cover, m.id IS NOT NULL AS has_metadata,
                m.kind, m.summary, m.summary_markup, m.status, m.total_chapters, m.total_volumes,
                g.linked_metadata AS shared_work,
                m.id AS work_key
            FROM file_groups g LEFT JOIN series_metadata_binding binding ON binding.root_id = g.root_id AND binding.series_key = g.series_key
            LEFT JOIN series_metadata m ON m.id = COALESCE(binding.metadata_id, g.linked_metadata)
        )
        """;

        return groups + (published ? $$"""
            , published_members AS (
                SELECT s.*, MIN(series_key) OVER cohort AS library_key,
                    SUM(file_count) OVER cohort AS library_count, MAX(latest) OVER cohort AS library_latest,
                    {{cohortAddition}} AS library_addition_date,
                    MIN(CASE WHEN has_cover THEN series_key END) OVER cohort AS cover_key
                FROM local_series s
                WINDOW cohort AS (PARTITION BY root_id, shared_work, CASE WHEN shared_work IS NULL THEN series_key END)
            ), folder_series AS (
                SELECT root_id, series_key, tags, title, library_count AS file_count,
                    suggested, library_latest AS latest, library_addition_date AS addition_date,
                    cover_key IS NOT NULL AS has_cover, has_metadata, cover_key, total_chapters, total_volumes, status, work_key
                FROM published_members WHERE series_key = library_key AND ($seriesKey IS NULL OR EXISTS(
                    SELECT 1 FROM published_members member WHERE member.root_id = published_members.root_id
                        AND member.library_key = published_members.library_key AND member.series_key = $seriesKey))
            )
            """ : ", folder_series AS (SELECT *, NULL AS cover_key FROM local_series)");
    }

    private static string IntakePageReview(string? view) => $$"""
        , page_review AS (
            SELECT f.root_id, f.series_key,
                json_group_array(DISTINCT release_directory(f.relative_path) ORDER BY release_directory(f.relative_path)) AS source_folders,
                json_group_array(json_object('FileId', f.id, 'ContentId', f.content_id) ORDER BY f.id)
                    FILTER (WHERE f.content_id IS NOT NULL) AS review_files,
                json_group_array(json_object('FileId', f.id, 'ContentId', f.content_id) ORDER BY f.id)
                    FILTER (WHERE f.content_id IS NOT NULL AND (cm.metadata_id IS NULL OR linked.id IS NOT NULL)
                        AND NOT ({{ConfirmedSeries}})) AS pending_match_files
            FROM series_page page CROSS JOIN library_file f ON f.root_id = page.root_id AND f.series_key = page.series_key
            {{SeriesFileMetadataJoins}}
            WHERE 1 {{CatalogVisibility(view)}}
            GROUP BY f.root_id, f.series_key
        )
        """;

    public CatalogPage<CatalogSeries> ReadSeries(Guid? id, int offset, int limit, SeriesFilters filters, string? sort = null,
        string? seriesKey = null, Guid? manualCollection = null, string? view = null, LibraryFilters? advanced = null, Guid? owner = null,
        bool includeReading = false, bool includeCoverRevision = false, YomiCatalogFilters? readerFilters = null, bool withSources = false)
    {
        var published = view == "library";
        var searchPublished = published && filters.Search.Length > 0;
        includeCoverRevision = includeCoverRevision && published;
        using var database = includeCoverRevision || view is "cover" or "attention" ? OpenCoverDatabase() : OpenDatabase();
        if (published) ConfigureCatalogScan(database);
        RegisterTitleSearch(database);
        RegisterTagMatch(database);
        includeReading = includeReading && published && owner.HasValue;
        var readingCache = owner is { } reader && (includeReading || advanced?.Reading is not null)
            ? new CoverReadingCache(database, reader) : null;
        var availabilityCache = advanced is { NeedsCoverage: true } ? new ChapterAvailabilityCache(database) : null;
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        static string TitleMatch(string alias) => $"""
            ($search = '' OR title_contains({alias}.title, $search) OR title_contains({alias}.path_title, $search)
                OR {AlternateTitleSearch(alias)})
            """;
        const string collectionMatch = """
            ($collection IS NULL OR EXISTS (SELECT 1 FROM series_collection_item i
                WHERE i.collection_id = $collection AND i.root_id = candidate.root_id AND i.series_key = candidate.series_key))
            """;
        var selection = " WHERE " + SeriesTagFilter + (published ? """
                 AND ($collection IS NULL OR EXISTS (SELECT 1 FROM series_collection_item i JOIN published_members member
                    ON member.root_id = i.root_id AND member.series_key = i.series_key
                    WHERE i.collection_id = $collection AND member.root_id = candidate.root_id AND member.library_key = candidate.series_key))
                """ : " AND " + TitleMatch("candidate") + " AND " + collectionMatch);
        if (searchPublished)
            selection += """
                 AND (candidate.root_id, candidate.series_key) IN (SELECT root_id, library_key FROM matching_title_groups)
                """;
        var filter = " FROM " + SeriesFilterCandidates(advanced) + " candidate" + (readingCache is null ? "" : CoverReadingJoin)
            + selection + BindAdvancedFilter(command, advanced, owner);
        var includeMatches = IsIntakeView(view);
        var shareSeriesPage = published || includeMatches;
        if (includeMatches) database.CreateFunction<string, string>("release_directory", ReleaseDirectory, isDeterministic: true);
        var configuration = includeMatches ? ReadMetadataProviderConfiguration(database, transaction) : new([]);
        var preferences = configuration.Providers;
        if (view == "close") RegisterCloseMetadataSearch(database, preferences);
        filter += BindYomiCatalogFilters(command, readerFilters);
        var seriesQuery = SeriesQuery(view,
            sort: readerFilters?.NeedsDate == true && sort is not ("added" or "oldest-added") ? "added" : sort,
            scopeToFolder: includeMatches && id.HasValue, withSources: withSources && published);
        if (searchPublished)
        {
            // Any member can match the published group. Build the set once instead of probing the root for each result.
            seriesQuery += """
                , matching_title_groups AS (
                    SELECT member.root_id, member.library_key FROM published_members member WHERE
                """ + " " + TitleMatch("member") + ")";
        }
        var query = seriesQuery + SeriesCoverageFilter(advanced, selection);
        command.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        command.Parameters.AddWithValue("$seriesKey", (object?)seriesKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$search", filters.Search);
        BindTagFilter(command, filters);
        command.Parameters.AddWithValue("$collection", (object?)manualCollection ?? DBNull.Value);
        availabilityCache?.Bind(command, seriesQuery, selection);
        if (readingCache is not null)
        {
            if (!command.Parameters.Contains("$readingOwner")) command.Parameters.AddWithValue("$readingOwner", owner!.Value);
            if (withSources && advanced?.Reading is "reading" or "waiting" or "completed")
                filter += " AND candidate.file_count > 0";
            filter = readingCache.BindStatusFilter(command, query, filter, advanced?.Reading);
        }
        long total = 0;
        if (!shareSeriesPage)
        {
            command.CommandText = query + " SELECT COUNT(*)" + filter;
            total = (long)command.ExecuteScalar()!;
        }
        var lookupQueued = false;
        if (view == "close")
        {
            command.CommandText = """
                SELECT EXISTS (SELECT 1 FROM metadata_suggestion s JOIN library_file f ON f.series_key = s.series_key
                    WHERE s.queued = 1 AND f.root_id = $id);
                """;
            lookupQueued = (long)command.ExecuteScalar()! != 0;
        }
        var order = sort switch
        {
            "recent" => "latest DESC, ",
            "oldest-modified" => "latest, ",
            "files" => "file_count DESC, ",
            "fewest" => "file_count, ",
            "added" => "addition_date DESC, ",
            "oldest-added" => "addition_date IS NULL, addition_date, ",
            "indexed" => "addition_date DESC, latest DESC, ",
            "oldest-indexed" => "addition_date IS NULL, addition_date, latest, ",
            _ => ""
        };
        var ordered = order + "title COLLATE NOCASE" + (sort == "title-desc" ? " DESC" : "") +
            ", candidate.series_key, candidate.root_id";
        var matchFields = includeMatches ? $$"""
            , (SELECT revision FROM metadata_suggestion s WHERE s.series_key = candidate.series_key),
                (SELECT candidates FROM metadata_suggestion s WHERE s.series_key = candidate.series_key),
                COALESCE((SELECT queued FROM metadata_suggestion s WHERE s.series_key = candidate.series_key), 0),
                {{CanConfirmIntakeProposal("candidate")}},
                review.review_files, has_local_cover, local_cover_id, candidate.work_key,
                COALESCE((SELECT lookup_failed FROM metadata_suggestion s WHERE s.series_key = candidate.series_key), 0),
                review.pending_match_files,
                (SELECT lookup_state FROM metadata_suggestion s WHERE s.series_key = candidate.series_key),
                {{SuggestionArchiveEvidence.Replace("groups.", "candidate.", StringComparison.Ordinal)}}, review.source_folders
            """ : "";
        var readingFields = includeReading ? ", " + CoverReadingResultFields : "";
        var coverRevision = includeCoverRevision ? ", " + PublishedCoverRevision : "";
        const string seriesFields = "candidate.root_id, candidate.series_key, title, file_count, suggested, has_cover, has_metadata, cover_key";
        const string selectRows = " SELECT " + seriesFields;
        if (shareSeriesPage)
        {
            // A left join keeps the count visible even when the requested page has no rows.
            var filteredFields = includeMatches ? seriesFields + ", latest, addition_date, has_local_cover, local_cover_id, work_key" : "candidate.*";
            var pageQuery = $$"""
                , filtered_series AS MATERIALIZED (SELECT {{filteredFields}} {{filter}}),
                series_page AS (SELECT * FROM filtered_series candidate ORDER BY {{ordered}} LIMIT $limit OFFSET $offset),
                series_total AS (SELECT COUNT(*) AS total FROM filtered_series)
                """;
            command.CommandText = query + pageQuery + (includeMatches ? IntakePageReview(view) : "") +
                selectRows + matchFields + readingFields + coverRevision +
                ", series_total.total FROM series_total LEFT JOIN series_page candidate ON 1 " +
                (includeMatches ? " LEFT JOIN page_review review ON review.root_id = candidate.root_id AND review.series_key = candidate.series_key" : "") +
                (includeReading ? CoverReadingJoin : "") + " ORDER BY " + ordered + ";";
        }
        else
        {
            command.CommandText = query + selectRows + filter +
                " ORDER BY " + ordered + " LIMIT $limit OFFSET $offset;";
        }
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        var items = new List<CatalogSeries>(limit);
        var missingProgress = new List<(int Index, CoverReadingGroup Group)>();
        var savedWorks = new List<(int Index, string Work)>();
        var libraryCandidates = new List<(int Index, MetadataProposal[]? Proposals, Dictionary<string, MetadataLookupState> State, string Evidence)>();
        using var rows = command.ExecuteReader();
        var sourceFolders = includeMatches ? rows.GetOrdinal("source_folders") : -1;
        while (rows.Read())
        {
            if (shareSeriesPage) total = rows.GetInt64(rows.FieldCount - 1);
            if (rows.IsDBNull(0)) break;
            var title = rows.GetString(2);
            var proposals = includeMatches && rows.GetBoolean(11) ? ReadMetadataProposals(ReadText(rows, 9)) : null;
            var suggested = rows.GetBoolean(4);
            var hasMetadata = rows.GetBoolean(6);
            string? lookupTitle = null;
            if (includeMatches && !hasMetadata)
            {
                lookupTitle = suggested ? DoujinFilename.LookupOverride(title)
                    : DoujinFilename.Parse(Path.GetFileNameWithoutExtension(title))?.Title ?? "";
            }
            var displayTitle = lookupTitle switch { null => title, "" => "Unidentified series", _ => lookupTitle };
            var readingOffset = includeMatches ? 20 : 8;
            var remoteWork = withSources && rows.GetInt64(3) == 0 && rows.GetGuid(0) == Guid.Empty && rows.GetString(1).Length == 64
                ? rows.GetString(1)[..32] : null;
            var progress = includeReading && remoteWork == null ? ReadCoverReadingSummary(rows, readingOffset) : null;
            if (includeReading && remoteWork == null && progress is null) missingProgress.Add((items.Count, ReadCoverReadingGroup(rows, readingOffset + 4)));
            var existingMatch = includeMatches && hasMetadata ? ReadText(rows, 15) : null;
            var pending = existingMatch is null ? null : JsonSerializer.Deserialize<SeriesFileReview[]>(rows.GetString(17));
            if (existingMatch is not null) savedWorks.Add((items.Count, existingMatch));
            else if (includeMatches && !hasMetadata && rows.GetBoolean(11))
                libraryCandidates.Add((items.Count, proposals, ReadLookupState(ReadText(rows, 18)), rows.GetString(19)));
            items.Add(new(rows.GetGuid(0), rows.GetString(1), displayTitle, rows.GetInt64(3), suggested, rows.GetBoolean(5),
                hasMetadata, includeMatches && rows.GetBoolean(11) && rows.GetBoolean(10),
                published ? ReadText(rows, 7) : null, lookupTitle,
                includeMatches ? JsonSerializer.Deserialize<SeriesFileReview[]>(rows.GetString(12)) ?? [] : null,
                includeMatches && rows.GetBoolean(13), includeMatches ? ReadText(rows, 14) : null,
                SourceWork: remoteWork, ReadingProgress: progress, CoverRevision: includeCoverRevision ? ReadText(rows, rows.FieldCount - 2) : null,
                MetadataSuggestions: proposals is null ? null : RankedSuggestions(proposals, configuration, rows.GetGuid(0), rows.GetString(1), title, settled: !rows.GetBoolean(10) && !rows.GetBoolean(16)),
                MetadataSuggestionRevision: proposals is null ? null : ReadText(rows, 8),
                AutomaticSuggestion: proposals is null ? null : RankedSuggestions(proposals, configuration, rows.GetGuid(0), rows.GetString(1), title, automaticOnly: true, settled: !rows.GetBoolean(10) && !rows.GetBoolean(16))?.FirstOrDefault(),
                ExistingMatchId: pending is { Length: > 0 } ? existingMatch : null,
                PendingMatchFiles: pending is { Length: > 0 } ? pending : null,
                SourceFolders: includeMatches ? JsonSerializer.Deserialize<string[]>(rows.GetString(sourceFolders)) : null));
        }
        rows.Close();

        if (savedWorks.Count > 0)
        {
            using var saved = database.CreateCommand();
            saved.Transaction = transaction;
            var idParameter = saved.Parameters.Add("$savedWork", SqliteType.Text);
            foreach (var (index, work) in savedWorks)
            {
                idParameter.Value = work;
                items[index] = items[index] with { SavedMetadata = ReadMetadataById(saved, "$savedWork"),
                    SavedProviderLinks = ReadProviderLinks(database, transaction, work) };
            }
        }

        if (libraryCandidates.Count > 0)
        {
            var providers = SuggestionProviders(configuration.Providers, false);
            var pageMatches = new List<(int Position, LibraryMatchInput Input, IReadOnlyList<SeriesFileReview> Files)>(libraryCandidates.Count);
            foreach (var (position, proposals, state, archiveEvidence) in libraryCandidates)
            {
                var item = items[position];
                if (item.ReviewFiles is not { Count: > 0 } files) continue;
                pageMatches.Add((position, new(LibraryMatchLocalKey(item.RootId, item.Key), item.LookupTitle ?? item.Title,
                    RankedCandidates(proposals, configuration.Providers, item.RootId, automaticOnly: true),
                    LocalEvidencePending(providers, item.RootId, archiveEvidence, state)), files));
            }

            var index = ReadPageLibraryMatchIndex(database, transaction, pageMatches.Select(entry => entry.Input).ToArray());
            foreach (var (position, input, files) in pageMatches)
            {
                var item = items[position];
                var matches = ResolveLibraryMatches(index, index.LocalCanonical.GetValueOrDefault(input.LocalKey),
                    input.Title, input.Evidence, input.LocalEvidencePending);
                if (matches.Length == 0) continue;
                item = item with { LibraryMatches = matches };
                if (matches.FirstOrDefault(candidate => candidate.Preferred) is { } match)
                {
                    using var saved = database.CreateCommand();
                    saved.Transaction = transaction;
                    saved.Parameters.AddWithValue("$savedWork", match.Id);
                    item = item with { ExistingMatchId = match.Id, PendingMatchFiles = files.ToArray(),
                        SavedMetadata = ReadMetadataById(saved, "$savedWork"), SavedProviderLinks = match.ProviderLinks };
                }
                items[position] = item;
            }
        }

        readingCache?.ProjectUnstarted(command, missingProgress.Select(item => item.Group));
        foreach (var (index, group) in missingProgress)
            items[index] = items[index] with { ReadingProgress = readingCache!.Get(command, group) };

        SaveListingCaches(transaction, readingCache, availabilityCache);
        return new(total, items, lookupQueued);
    }

    public IReadOnlyList<string> ReadSeriesTags(Guid? root, bool withSources = false)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = SeriesQuery(withSources: withSources) + """
             SELECT DISTINCT json_extract(tag.value, '$.Name') COLLATE NOCASE AS name
             FROM folder_series, json_each(tags) tag
             WHERE COALESCE(json_extract(tag.value, '$.Spoiler'), 0) = 0 AND name IS NOT NULL
             ORDER BY name;
            """;
        command.Parameters.AddWithValue("$id", (object?)root ?? DBNull.Value);
        command.Parameters.AddWithValue("$seriesKey", DBNull.Value);
        var tags = new List<string>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) tags.Add(rows.GetString(0));
        return tags;
    }

    private static string AlternateTitleSearch(string alias) => $"""
        EXISTS(SELECT 1 FROM json_each({alias}.alternate_titles) alternate WHERE title_contains(alternate.value, $search))
        """;

    // A page and its exact total visit the entire published catalog. A larger
    // on-demand page cache reduces repeated reads of binding and content indexes.
    // This is a KiB target on this unpooled connection only, not a persistent pragma.
    private static void ConfigureCatalogScan(SqliteConnection database)
    {
        using var command = database.CreateCommand();
        command.CommandText = "PRAGMA main.cache_size = -16384";
        command.ExecuteNonQuery();
    }

    private static void RegisterTitleSearch(SqliteConnection database) =>
        database.CreateFunction<string, string, bool>("title_contains", (title, query) =>
            CultureInfo.InvariantCulture.CompareInfo.IndexOf(title, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0,
            isDeterministic: true);
}
