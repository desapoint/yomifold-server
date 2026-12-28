using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record LibraryRoot(Guid Id, string Path);
internal sealed record LibraryRootScanStatus(Guid Id, string State, DateTimeOffset? LastScannedAt, ScanSnapshot? ScanProgress = null);
internal sealed record LibraryRootStatus(Guid Id, string Path, string State, long FileCount,
    DateTimeOffset? LastAttemptAt, DateTimeOffset? LastScannedAt, long SkippedLinks, string? Name, string Kind, bool HasCovers,
    bool Managed, bool AllowDeletion, ScanSnapshot? ScanProgress = null, Guid? IntakeTargetId = null, ScanSnapshot? LastScan = null,
    ScanLookupProgress? MetadataProgress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int IntakeRuleCount = 0, long ImportRevision = 0);
internal sealed record ScanLookupProgress(long Total, long Completed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Failed = 0);
internal sealed record CatalogEntry(string Id, string RelativePath, string Extension, long Size, DateTimeOffset ModifiedAt,
    string? ContentId, string? Sha256, long? IndexedLocations, string? Volume, string? Chapter, bool HasCover,
    string? SeriesCoverKey, string? SeriesTitle, bool HasSeriesMetadata, string SeriesKey, bool AssociationConfirmed, bool HasSeriesSuggestion,
    DoujinFilename? FilenameEvidence, string? IntakePath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LookupTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileCoverageState? Coverage = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? IntakeDestinationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PageCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IntakeRelease = null);
internal sealed record CatalogPage<T>(long Total, IReadOnlyList<T> Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LookupQueued = false);

internal sealed partial class LibraryStore
{
    private readonly string dataDirectory;
    private readonly IDataProtector? importReviewProtector;

    public LibraryStore(string dataDirectory, Func<IReadOnlyList<string>> initialPaths, IDataProtector? importReviewProtector = null)
    {
        this.dataDirectory = dataDirectory;
        this.importReviewProtector = importReviewProtector;
        using var database = OpenCoverDatabase();
        CoverCache.Initialize(database);
        using var transaction = database.BeginTransaction();
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE library_root SET state = CASE WHEN EXISTS (
                SELECT 1 FROM library_scan_checkpoint checkpoint WHERE checkpoint.root_id = library_root.id
                    AND checkpoint.file_plan IS NOT NULL) THEN 'paused' ELSE 'interrupted' END
            WHERE state IN ('queued', 'scanning');
            UPDATE file_operation SET state = 'review', message = 'The server stopped during this operation. Verify retained files before recovery.'
                WHERE state IN ('applying', 'restoring');
            """;
        command.ExecuteNonQuery();

        command.CommandText = "INSERT OR IGNORE INTO library_settings(singleton) VALUES (1);";
        if (command.ExecuteNonQuery() == 1)
        {
            foreach (var path in initialPaths())
            {
                SaveFolder(command, null, path, null, "library");
            }
        }
        transaction.Commit();
    }

    public bool TryGetRoot(Guid id, out LibraryRoot? root)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT path FROM library_folder WHERE root_id = $id;";
        command.Parameters.AddWithValue("$id", id);
        root = command.ExecuteScalar() is string path ? new LibraryRoot(id, path) : null;
        return root is not null;
    }

    public IReadOnlyList<LibraryRootScanStatus> ReadRootScanStatuses()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT r.id, r.state, r.last_scanned_at
            FROM library_folder f JOIN library_root r ON r.id = f.root_id
            ORDER BY f.rowid;
            """;
        var result = new List<LibraryRootScanStatus>();
        using var row = command.ExecuteReader();
        while (row.Read())
            result.Add(new(row.GetGuid(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetDateTimeOffset(2)));
        return result;
    }

    public IReadOnlyList<LibraryRootStatus> ReadRoots()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT r.id, f.path, r.state, r.file_count, r.last_attempt_at,
                r.last_scanned_at, r.skipped_links, f.name, f.kind,
                EXISTS(SELECT 1 FROM library_series_cover cover WHERE cover.root_id = r.id) OR (EXISTS(SELECT 1 FROM series_cover_preference) AND EXISTS(
                    SELECT 1 FROM library_file file
                    LEFT JOIN content_metadata cm ON cm.content_id = file.content_id
                    LEFT JOIN series_metadata m ON m.id = cm.metadata_id AND
            """ + " " + LinkedSeriesScope("file", "m") + """

                    JOIN series_cover_preference pref ON pref.series_id = m.id
                    WHERE file.root_id = r.id
                )), f.managed, route.target_root, r.last_scan, checkpoint.snapshot,
                (SELECT COUNT(*) FROM library_scan_metadata jobs WHERE jobs.root_id = r.id),
                (SELECT COUNT(*) FROM library_scan_metadata jobs LEFT JOIN metadata_suggestion s ON s.series_key = jobs.series_key
                    WHERE jobs.root_id = r.id AND (COALESCE(s.queued, 0) = 0 OR NOT EXISTS (
                        SELECT 1 FROM library_file candidate WHERE candidate.root_id = jobs.root_id
                            AND candidate.series_key = jobs.series_key AND candidate.content_id IS NOT NULL
                            AND NOT EXISTS (SELECT 1 FROM series_metadata_binding binding WHERE binding.root_id = jobs.root_id
                                AND binding.series_key = jobs.series_key)
                        GROUP BY candidate.series_key HAVING COUNT(DISTINCT (
                            SELECT link.metadata_id FROM content_metadata link WHERE link.content_id = candidate.content_id)) = 0))),
                (SELECT COUNT(*) FROM library_intake_rule rules WHERE rules.root_id = r.id), f.allow_deletion, f.import_revision,
                (SELECT COUNT(*) FROM library_scan_metadata jobs JOIN metadata_suggestion s ON s.series_key = jobs.series_key
                    WHERE jobs.root_id = r.id AND s.queued = 0 AND s.lookup_failed = 1 AND EXISTS (
                        SELECT 1 FROM library_file candidate WHERE candidate.root_id = jobs.root_id
                            AND candidate.series_key = jobs.series_key AND candidate.content_id IS NOT NULL
                            AND NOT EXISTS (SELECT 1 FROM series_metadata_binding binding WHERE binding.root_id = jobs.root_id
                                AND binding.series_key = jobs.series_key)
                        GROUP BY candidate.series_key HAVING COUNT(DISTINCT (
                            SELECT link.metadata_id FROM content_metadata link WHERE link.content_id = candidate.content_id)) = 0))
            FROM library_folder f JOIN library_root r ON r.id = f.root_id
            LEFT JOIN library_intake_target route ON route.source_root = f.root_id
            LEFT JOIN library_scan_checkpoint checkpoint ON checkpoint.root_id = r.id AND r.state IN ('paused', 'stopped')
            ORDER BY f.rowid;
            """;
        var result = new List<LibraryRootStatus>();
        using var row = command.ExecuteReader();
        while (row.Read())
        {
            result.Add(new(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetInt64(3),
                row.IsDBNull(4) ? null : row.GetDateTimeOffset(4),
                row.IsDBNull(5) ? null : row.GetDateTimeOffset(5), row.GetInt64(6),
                row.IsDBNull(7) ? null : row.GetString(7), row.GetString(8), row.GetBoolean(9), row.GetBoolean(10), row.GetBoolean(17),
                ScanProgress: row.IsDBNull(13) ? null : JsonSerializer.Deserialize<ScanSnapshot>(row.GetString(13)),
                IntakeTargetId: row.IsDBNull(11) ? null : row.GetGuid(11),
                LastScan: row.IsDBNull(12) ? null : JsonSerializer.Deserialize<ScanSnapshot>(row.GetString(12)),
                MetadataProgress: row.GetInt64(14) == 0 ? null : new(row.GetInt64(14), row.GetInt64(15), row.GetInt64(19)), IntakeRuleCount: row.GetInt32(16), ImportRevision: row.GetInt64(18)));
        }
        return result;
    }

    public CatalogPage<CatalogEntry> ReadFiles(Guid id, int offset, int limit, string? seriesKey, string search, string? volume, string? view,
        bool includeCoverage = false, bool suggestCoverage = false, string[]? fileIds = null, string? sort = null, SeriesFilters? relatedSeries = null,
        LibraryFilters? advanced = null, Guid? owner = null, bool includeCoverageReview = false, SqliteTransaction? snapshot = null)
    {
        includeCoverage |= suggestCoverage || includeCoverageReview;
        using var ownedDatabase = snapshot is null ? OpenCoverDatabase() : null;
        var database = snapshot?.Connection ?? ownedDatabase!;
        RegisterTitleSearch(database);
        var readingCache = relatedSeries is not null && advanced?.Reading is not null && owner is { } reader
            ? new CoverReadingCache(database, reader) : null;
        var availabilityCache = relatedSeries is not null && advanced is { NeedsCoverage: true }
            ? new ChapterAvailabilityCache(database) : null;
        using var ownedTransaction = snapshot is null ? database.BeginTransaction(deferred: true) : null;
        var transaction = snapshot ?? ownedTransaction!;
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", id);
        command.Parameters.AddWithValue("$search", search);
        if (seriesKey is not null)
        {
            BindSeriesGroup(command, seriesKey, view == "library");
        }
        var effectiveVolumes = includeCoverage && !suggestCoverage && seriesKey is not null
            ? ReadChapterVolumes(command, VolumeLinks).ToDictionary(entry => entry.Chapter, entry => entry.Volume, StringComparer.Ordinal)
            : null;
        if (view == "close") RegisterCloseMetadataSearch(database, ReadMetadataProviderConfiguration(database, transaction).Providers);
        var scope = " WHERE f.root_id = $root" + (seriesKey is null ? "" : " AND " + GroupSeriesKeys) + CatalogVisibility(view);
        if (fileIds is { Length: > 0 })
        {
            scope += " AND f.id IN (SELECT lower(value) FROM json_each($fileIds))";
            command.Parameters.AddWithValue("$fileIds", JsonSerializer.Serialize(fileIds));
        }
        var volumeCoverage = "";
        if (volume is not null && seriesKey is not null)
        {
            AddWorkKey(command, id);
            command.Parameters.AddWithValue("$volume", volume);
            volumeCoverage = "WITH covered AS (" + ScopedGroupCoverage(view == "library") + ") ";
            scope += " AND " + GroupVolumeMatch;
        }
        if (relatedSeries is not null)
        {
            RegisterTagMatch(database);
            BindTagFilter(command, relatedSeries);
            command.Parameters.AddWithValue("$id", id);
            if (!command.Parameters.Contains("$seriesKey")) command.Parameters.AddWithValue("$seriesKey", DBNull.Value);
            var candidate = SeriesFilterCandidates(advanced);
            var seriesQuery = SeriesQuery("library");
            var selection = " WHERE " + SeriesTagFilter;
            var query = seriesQuery + SeriesCoverageFilter(advanced, selection);
            var filter = " FROM " + candidate + " candidate" + (readingCache is null ? "" : CoverReadingJoin)
                + selection + BindAdvancedFilter(command, advanced, owner);
            availabilityCache?.Bind(command, seriesQuery, selection);
            if (readingCache is not null) filter = readingCache.BindStatusFilter(command, query, filter, advanced?.Reading);
            var filters = query + ", filtered_series AS (SELECT candidate.root_id, candidate.series_key" + filter + ") ";
            volumeCoverage = filters + (volumeCoverage.Length == 0 ? "" : ", " + volumeCoverage["WITH ".Length..]);
            scope += """
                 AND EXISTS (SELECT 1 FROM published_members member JOIN filtered_series matched
                    ON matched.root_id = member.root_id AND matched.series_key = member.library_key
                    WHERE member.root_id = f.root_id AND member.series_key = f.series_key)
                """;
        }
        var sources = """
            FROM library_file_numbered f LEFT JOIN library_content c ON c.id = f.content_id
            LEFT JOIN series_metadata_binding binding ON binding.root_id = f.root_id AND binding.series_key = f.series_key
            LEFT JOIN content_metadata cm ON cm.content_id = f.content_id
            LEFT JOIN series_metadata linked ON linked.id = cm.metadata_id AND
            """ + " " + LinkedSeriesScope("f", "linked") + """

            LEFT JOIN series_metadata m ON m.id = COALESCE(linked.id, binding.metadata_id)
            """;
        if (suggestCoverage) sources += " LEFT JOIN library_file scan_evidence ON scan_evidence.id = f.id";
        var namingBlocks = view == "library" ? null : IntakeNaming.ReadBlocks(ReadIntakeNaming(command) ?? IntakeNaming.DefaultPattern);
        var searchFilter = $"""
             AND ($search = '' OR title_contains(f.relative_path, $search) OR title_contains(COALESCE(f.series_title, ''), $search)
                OR title_contains(COALESCE(m.title, ''), $search) OR {AlternateTitleSearch("m")})
            """;
        if (search.Length > 0) scope += " " + searchFilter;
        command.CommandText = volumeCoverage + "SELECT COUNT(*) " + sources + scope;
        var total = (long)command.ExecuteScalar()!;
        const string indexedAt = "(SELECT arrival.indexed_at FROM library_file arrival WHERE arrival.id = f.id)";
        var ordering = sort switch
        {
            "path" => "f.relative_path COLLATE NOCASE, f.relative_path",
            "path-desc" => "f.relative_path COLLATE NOCASE DESC, f.relative_path DESC",
            "recent" => "f.modified_at DESC, f.relative_path",
            "oldest-modified" => "f.modified_at, f.relative_path",
            "added" => LibraryAddedAt + " DESC, f.relative_path",
            "oldest-added" => "(" + LibraryAddedAt + ") IS NULL, " + LibraryAddedAt + ", f.relative_path",
            "indexed" => indexedAt + " DESC, f.modified_at DESC, f.relative_path",
            "oldest-indexed" => indexedAt + " ASC NULLS LAST, f.modified_at, f.relative_path",
            _ => "f.relative_path",
        };
        command.CommandText = volumeCoverage + """
            SELECT f.id, f.relative_path, f.extension, f.size, f.modified_at, c.id, lower(hex(c.sha256)),
                CASE WHEN c.id IS NOT NULL THEN (
                    SELECT COUNT(*) FROM library_file location
                    JOIN library_folder folder ON folder.root_id = location.root_id
                    WHERE location.content_id = c.id
                ) END, f.volume_hint, f.chapter_hint,
                EXISTS(SELECT 1 FROM artwork.archive_cover cover WHERE cover.archive_sha = c.sha256),
                (SELECT cover.series_key FROM library_series_cover cover WHERE cover.root_id = f.root_id AND cover.series_key = f.series_key),
                COALESCE(m.title, f.series_title), NOT (
            """ + " " + MissingMetadata + "), f.series_key, " + ConfirmedSeries + ", f.series_title IS NOT NULL, "
            + IntakeNumbered
            + ", " + FinishedOneShot + ", json_extract(m.provider_details, '$.StartYear'), " + InferredFileVolume + ", " + AssignedFileChapters
            + (includeCoverage ? ", c.manual_volume, " + InferredFileChapters : "")
            + (suggestCoverage ? ", m.title, m.alternate_titles, f.series_title" : "")
            + (namingBlocks is null ? "" : """
                ,
                (SELECT json_array(tag.language, tag.color, tag.censorship, tag.edition_name, tag.group_name)
                    FROM release_tag tag WHERE tag.content_id = f.content_id) AS intake_release_tags,
                """ + IntakeDestination + " AS intake_destination, c.manual_volume AS naming_manual_volume, " +
                InferredFileChapters + " AS naming_inferred_chapters")
            + ", c.archive_page_count AS archive_page_count, draft.volume AS draft_volume, draft.chapters, draft.whole_volume "
            + (suggestCoverage ? ", scan_evidence.volume_hint AS local_scan_volume, scan_evidence.chapter_hint AS local_scan_chapter, scan_evidence.scan_chapters AS local_scan_chapters " : "")
            + (namingBlocks is null ? "" : ", " + IntakeReleaseLabel + " AS intake_publication_release ")
            + sources + " " + DraftCoverageJoin + scope + " ORDER BY " + ordering + ", f.id LIMIT $limit OFFSET $offset;";
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        var groupedChapters = suggestCoverage && view != "library" && seriesKey is not null
            ? ReadGroupedChapterSuggestions(database, transaction, id, seriesKey) : null;
        var items = new List<CatalogEntry>(limit);
        using var rows = command.ExecuteReader();
        var releaseTagsColumn = namingBlocks is null ? -1 : rows.GetOrdinal("intake_release_tags");
        var destinationColumn = namingBlocks is null ? -1 : rows.GetOrdinal("intake_destination");
        var namingManualColumn = namingBlocks is null ? -1 : rows.GetOrdinal("naming_manual_volume");
        var namingInferredColumn = namingBlocks is null ? -1 : rows.GetOrdinal("naming_inferred_chapters");
        var intakePublicationReleaseColumn = namingBlocks is null ? -1 : rows.GetOrdinal("intake_publication_release");
        var draftColumn = rows.GetOrdinal("draft_volume");
        var pageCountColumn = rows.GetOrdinal("archive_page_count");
        var scanVolumeColumn = suggestCoverage ? rows.GetOrdinal("local_scan_volume") : -1;
        var scanChapterColumn = suggestCoverage ? rows.GetOrdinal("local_scan_chapter") : -1;
        var scanChaptersColumn = suggestCoverage ? rows.GetOrdinal("local_scan_chapters") : -1;
        while (rows.Read())
        {
            var verified = !rows.IsDBNull(5);
            var path = rows.GetString(1);
            var title = ReadText(rows, 12);
            var confirmed = rows.GetBoolean(15);
            var assigned = JsonSerializer.Deserialize<string[][]>(rows.GetString(21)) ?? [];
            var volumeHint = ReadText(rows, 8);
            var chapterHint = ReadText(rows, 9);
            var coverage = includeCoverage && verified ? FileCoverage(volumeHint, chapterHint, rows.GetBoolean(18), ReadText(rows, 20),
                assigned, ReadText(rows, 22), ReadText(rows, 23)) : null;
            var draftCoverage = view != "library" ? DraftCoverage(rows, draftColumn, () => FileCoverage(volumeHint, chapterHint, rows.GetBoolean(18),
                ReadText(rows, 20), [], null, includeCoverage ? ReadText(rows, 23) :
                    namingInferredColumn >= 0 ? ReadText(rows, namingInferredColumn) : null)) : null;
            if (draftCoverage is not null)
            {
                if (includeCoverage) coverage = draftCoverage;
                volumeHint = draftCoverage.Volume;
                chapterHint = draftCoverage.Chapters is [var label] ? label : null;
            }
            if (suggestCoverage && coverage is not null)
            {
                var grouped = groupedChapters?.GetValueOrDefault(rows.GetString(0));
                var groupedChapter = grouped?.Chapter;
                var scannedChapters = ReadText(rows, scanChaptersColumn);
                var evidence = FileCoverage(ReadText(rows, scanVolumeColumn), ReadText(rows, scanChapterColumn), rows.GetBoolean(18),
                    scannedChapters is not null ? ReadText(rows, scanVolumeColumn) : ReadText(rows, 20),
                    [], null, scannedChapters ?? ReadText(rows, 23));
                var suggestedEvidence = SuggestFileCoverage(path, evidence,
                    ReadText(rows, 24), ReadAlternateTitles(rows, 25), ReadText(rows, 26), grouped?.Inferred == true ? null : groupedChapter);
                coverage = coverage with
                {
                    Evidence = suggestedEvidence ?? new(evidence.Volume, evidence.Chapters),
                    Suggestion = assigned.Length == 0 && rows.IsDBNull(22)
                        ? SuggestFileCoverage(path, coverage, ReadText(rows, 24), ReadAlternateTitles(rows, 25), ReadText(rows, 26), groupedChapter)
                        : null,
                };
            }
            if (!suggestCoverage && !includeCoverageReview && coverage is { Reviewed: true }) coverage = coverage with { Reviewed = false };
            if (coverage is not null && effectiveVolumes is not null) coverage = InheritFileVolumes(coverage, effectiveVolumes);
            string? intakePath = null;
            if (namingBlocks is not null && confirmed && !rows.GetBoolean(17))
                intakePath = path;
            else if (namingBlocks is not null && confirmed && title is not null)
            {
                var fields = ReadText(rows, releaseTagsColumn) is { } json ? JsonSerializer.Deserialize<string?[]>(json)! : new string?[5];
                var namingAssigned = assigned;
                var namingManual = ReadText(rows, namingManualColumn);
                var namingInferred = ReadText(rows, namingInferredColumn) is { } inferredJson
                    ? JsonSerializer.Deserialize<string[]>(inferredJson) : null;
                if (draftCoverage is not null)
                {
                    // A pending edit may replace or clear committed coverage.
                    // Use its structured rows, never the display-only colon
                    // labels or a stale committed assignment.
                    namingAssigned = (JsonSerializer.Deserialize<SeriesChapter[]>(rows.GetString(draftColumn + 1)) ?? [])
                        .Select(member => new[] { member.Volume ?? "", member.Chapter }).ToArray();
                    namingManual = rows.GetBoolean(draftColumn + 2) ? ReadText(rows, draftColumn) : null;
                    if (namingAssigned.Length > 0 || namingManual is not null) namingInferred = null;
                }
                intakePath = IntakeNaming.PathFor(path, title, ReadInt(rows, 19), volumeHint ?? ReadText(rows, 20),
                    chapterHint, namingAssigned, rows.GetBoolean(18), namingBlocks,
                    new(fields[0], fields[1] ?? "unknown", fields[2] ?? "unknown", fields[3], fields[4], 0),
                    namingInferred, namingManual);
            }

            // The stored assignment takes precedence over the scanned filename.
            if (view == "library" && assigned.Length != 0)
            {
                var assignedVolumes = assigned.Select(label => label[0]).Distinct().ToArray();
                volumeHint = assignedVolumes is [var assignedVolume] && assignedVolume.Length > 0 ? assignedVolume : null;
                chapterHint = assigned is [var only] ? only[1] : null;
            }
            var hasMetadata = rows.GetBoolean(13);
            var lookupTitle = view != "library" && !hasMetadata ? DoujinFilename.LookupOverride(title) : null;
            items.Add(new(rows.GetString(0), path, rows.GetString(2), rows.GetInt64(3), rows.GetDateTimeOffset(4),
                verified ? rows.GetString(5) : null, verified ? rows.GetString(6) : null, verified ? rows.GetInt64(7) : null,
                volumeHint, chapterHint, rows.GetBoolean(10), ReadText(rows, 11), title,
                hasMetadata, rows.GetString(14), confirmed, rows.GetBoolean(16),
                view == "library" ? null : DoujinFilename.Parse(Path.GetFileNameWithoutExtension(path)), intakePath, lookupTitle, coverage,
                destinationColumn < 0 || rows.IsDBNull(destinationColumn) ? null : rows.GetGuid(destinationColumn), ReadInt(rows, pageCountColumn),
                intakePublicationReleaseColumn < 0 ? null : ReadText(rows, intakePublicationReleaseColumn)));
        }
        rows.Close();
        if (snapshot is null) SaveListingCaches(transaction, readingCache, availabilityCache);
        return new(total, items);
    }

    public bool TryQueue(Guid id, bool resume = false)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            UPDATE library_root SET state = 'queued', last_attempt_at = $now
            WHERE id = $id AND (($resume AND state = 'paused') OR (NOT $resume AND state NOT IN ('queued', 'scanning', 'paused')))
                AND EXISTS (SELECT 1 FROM library_folder WHERE root_id = $id)
                AND NOT EXISTS (SELECT 1 FROM file_operation op WHERE op.state IN ('applying', 'restoring')
                    AND ($id IN (op.source_root, op.target_root) OR op.state = 'applying' AND $id = op.quarantine_keep_root));
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$resume", resume);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        return command.ExecuteNonQuery() == 1;
    }

    public void SetState(Guid id, string state)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "UPDATE library_root SET state = $state WHERE id = $id;";
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public void Refresh(LibraryRoot root, ScanProgress scan, bool resume, CancellationToken cancellationToken)
    {
        try
        {
            RefreshAttempt(root, scan, resume, retryReplacement: !resume, cancellationToken);
        }
        catch (ScanSourceChangedException)
        {
            scan.RestartDiscovery();
            RefreshAttempt(root, scan, resume: false, retryReplacement: false, cancellationToken);
        }
    }

    private void RefreshAttempt(LibraryRoot root, ScanProgress scan, bool resume, bool retryReplacement,
        CancellationToken cancellationToken)
    {
        using var database = OpenCoverDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            CREATE TEMP TABLE scan_file (
                relative_path TEXT PRIMARY KEY,
                extension TEXT NOT NULL,
                size INTEGER NOT NULL,
                modified_at TEXT NOT NULL,
                series_key TEXT NOT NULL,
                series_title TEXT,
                directory TEXT NOT NULL,
                volume_hint TEXT,
                chapter_hint TEXT,
                creator_series_key TEXT,
                creator_series_title TEXT,
                creator_chapter TEXT,
                folder_stem TEXT,
                folder_title TEXT,
                bare_chapter TEXT
            );
            CREATE TEMP TABLE scan_hash (
                relative_path TEXT PRIMARY KEY,
                sha256 BLOB,
                detected_chapters TEXT,
                chapter_source TEXT,
                stamp TEXT,
                observation_stamp TEXT,
                reused INTEGER NOT NULL
            );
            CREATE TEMP TABLE scan_archive_extraction (
                sha256 BLOB PRIMARY KEY,
                evidence TEXT,
                manifest_fingerprint TEXT,
                manifest_pages TEXT
            );
            CREATE TEMP TABLE scan_archive_pages (
                archive_sha BLOB PRIMARY KEY,
                page_count INTEGER NOT NULL
            );
            CREATE TEMP TABLE scan_cover (
                series_key TEXT PRIMARY KEY,
                relative_path TEXT NOT NULL,
                size INTEGER NOT NULL,
                modified_at TEXT NOT NULL,
                archive_entry TEXT,
                sha256 BLOB NOT NULL
            );
            CREATE TEMP TABLE scan_sidecar (
                series_key TEXT NOT NULL,
                relative_path TEXT PRIMARY KEY,
                image_sha BLOB NOT NULL,
                stamp TEXT
            );
            """;
        command.ExecuteNonQuery();

        // Retain trusted loose-page identities through both passes of this scan.
        using var loosePageDigests = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 * 1024 });
        long? completedDiscovery = null;
        try
        {
            scan.StartPhase("discovering");
            var plan = resume ? ReadScanPlan(database, root.Id) : null;
            var (count, skippedLinks) = StageFiles(database, root, scan, plan, cancellationToken);
            completedDiscovery = skippedLinks;
            if (count > 0)
            {
                StageHashes(database, root, scan, resume, loosePageDigests, cancellationToken);
                if (retryReplacement) SavePathGroups(database);
                StageScanGroups(database, root);
            }
            do
            {
                if (count > 0)
                {
                    using var artwork = OpenCoverDatabase();
                    StageCovers(database, artwork, root, scan, cancellationToken);
                }
                LibraryScanner.RequireRoot(root.Path);
                try
                {
                    VerifyStagedSources(database, root, loosePageDigests, cancellationToken);
                }
                catch (ScanSourceChangedException change) when (retryReplacement && change.RelativePath is not null)
                {
                    retryReplacement = false;
                    RetryChangedArchive(database, root, scan, change.RelativePath, loosePageDigests, cancellationToken);
                    using (var artwork = OpenCoverDatabase())
                        StageCovers(database, artwork, root, scan, cancellationToken, retryGroupsOnly: true);
                    VerifyScanMembership(database, root, skippedLinks, cancellationToken);
                    VerifyStagedSources(database, root, loosePageDigests, cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                scan.StartPhase("publishing");
            } while (!PublishScan(database, root.Id, count, skippedLinks, scan, cancellationToken));
        }
        catch (OperationCanceledException) when (scan.RequestedAction is { } action)
        {
            SaveScanCheckpoint(database, root.Id, scan.Snapshot() with { RequestedAction = null },
                action == "pause" ? "paused" : "stopped", completedDiscovery);
        }
    }

    private bool PublishScan(SqliteConnection database, Guid rootId, long count, long skippedLinks, ScanProgress scan,
        CancellationToken cancellationToken)
    {
        using var transaction = database.BeginTransaction();
        // A confirmation can change the series key while artwork is being extracted. Reuse the artwork with the updated grouping.
        if (count > 0 && StageKnownSeries(database, rootId, transaction) != 0)
        {
            transaction.Commit();
            return false;
        }

        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", rootId);
        command.CommandText = "SELECT root.file_count FROM library_root root JOIN library_folder folder ON folder.root_id = root.id WHERE root.id = $id;";
        if (command.ExecuteScalar() is not long previousCount) throw new IOException("The scan root is no longer configured.");
        var published = count != 0 || previousCount == 0;
        var intakeReviews = false;
        if (!published)
        {
            command.CommandText = "UPDATE library_root SET state = 'emptyReview' WHERE id = $id;";
        }
        else
        {
            if (count > 0) VerifyReusableArchiveEvidence(database, transaction);
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM intake_review_queue WHERE root_id = $id AND state = 'queued');";
            intakeReviews = (long)command.ExecuteScalar()! != 0;
            if (intakeReviews) StageIntakeReviewRenames(command);
            StageRenamedReviews(command);
            CarryRenamedWorkIdentities(command);
            command.CommandText = """
                INSERT INTO library_content(sha256)
                    SELECT DISTINCT sha256 FROM scan_hash WHERE sha256 IS NOT NULL
                    ON CONFLICT(sha256) DO NOTHING;
                UPDATE library_content AS content SET archive_page_count = counts.page_count
                    FROM scan_archive_pages counts WHERE content.sha256 = counts.archive_sha
                        AND content.archive_page_count IS NOT counts.page_count;
                INSERT INTO inferred_volume_chapters(content_id, volume, chapters, source)
                    SELECT c.id, MIN(s.volume_hint), MIN(h.detected_chapters), MIN(h.chapter_source)
                    FROM scan_hash h JOIN scan_file s ON s.relative_path = h.relative_path
                    JOIN library_content c ON c.sha256 = h.sha256
                    WHERE h.detected_chapters IS NOT NULL
                    GROUP BY c.id
                    HAVING COUNT(DISTINCT s.volume_hint) = 1 AND COUNT(DISTINCT h.detected_chapters) = 1
                    ON CONFLICT(content_id) DO NOTHING;
                INSERT INTO library_file(root_id, relative_path, extension, size, modified_at, content_id, series_key,
                    series_title, volume_hint, chapter_hint, scan_stamp, scan_chapters, scan_chapter_source, indexed_at)
                    SELECT $id, s.relative_path, s.extension, s.size, s.modified_at, c.id, s.series_key, s.series_title,
                        s.volume_hint, s.chapter_hint, h.stamp, h.detected_chapters, h.chapter_source, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
                    FROM scan_file s LEFT JOIN scan_hash h ON h.relative_path = s.relative_path
                    LEFT JOIN library_content c ON c.sha256 = h.sha256 WHERE 1
                    ON CONFLICT(root_id, relative_path) DO UPDATE SET
                        extension = excluded.extension, size = excluded.size, modified_at = excluded.modified_at,
                        content_id = excluded.content_id, series_key = excluded.series_key, series_title = excluded.series_title,
                        volume_hint = excluded.volume_hint, chapter_hint = excluded.chapter_hint, scan_stamp = excluded.scan_stamp,
                        scan_chapters = excluded.scan_chapters, scan_chapter_source = excluded.scan_chapter_source,
                        refresh_import_evidence = 0,
                        indexed_at = CASE WHEN library_file.content_id <> excluded.content_id
                            THEN excluded.indexed_at ELSE library_file.indexed_at END
                    WHERE library_file.refresh_import_evidence = 1 OR (library_file.extension, library_file.size, library_file.modified_at, library_file.content_id,
                           library_file.series_key, library_file.series_title, library_file.volume_hint, library_file.chapter_hint,
                           library_file.scan_stamp, library_file.scan_chapters, library_file.scan_chapter_source)
                        IS NOT (excluded.extension, excluded.size, excluded.modified_at, excluded.content_id, excluded.series_key,
                                excluded.series_title, excluded.volume_hint, excluded.chapter_hint, excluded.scan_stamp,
                                excluded.scan_chapters, excluded.scan_chapter_source);
                INSERT OR IGNORE INTO file_association_review(file_id, content_id)
                SELECT f.id, f.content_id FROM scan_renamed_file moved JOIN library_file f ON f.root_id = $id
                    AND f.relative_path = moved.relative_path AND f.content_id = moved.content_id WHERE moved.reviewed = 1;
                INSERT OR IGNORE INTO library_addition(file_id, content_id, added_at)
                SELECT f.id, f.content_id, moved.added_at FROM scan_renamed_file moved JOIN library_file f ON f.root_id = $id
                    AND f.relative_path = moved.relative_path AND f.content_id = moved.content_id WHERE moved.reviewed = 0;
                INSERT OR IGNORE INTO publication_release_assignment(file_id, content_id, work_id, release_id)
                SELECT target.id, saved.content_id, saved.work_id, saved.release_id FROM scan_renamed_file moved
                JOIN library_file target ON target.root_id = $id AND target.relative_path = moved.relative_path AND target.content_id = moved.content_id
                JOIN library_file previous ON previous.root_id = $id AND previous.content_id = moved.content_id AND previous.id <> target.id
                JOIN publication_release_assignment saved ON saved.file_id = previous.id AND saved.content_id = previous.content_id
                WHERE moved.reviewed = 2 AND NOT EXISTS (SELECT 1 FROM scan_file retained WHERE retained.relative_path = previous.relative_path);
                INSERT OR IGNORE INTO import_publication_release_draft(file_id, content_id, choice, release_id, new_name, intent, owner_id)
                SELECT target.id, saved.content_id, saved.choice, saved.release_id, saved.new_name, saved.intent, saved.owner_id FROM scan_renamed_file moved
                JOIN library_file target ON target.root_id = $id AND target.relative_path = moved.relative_path AND target.content_id = moved.content_id
                JOIN library_file previous ON previous.root_id = $id AND previous.content_id = moved.content_id AND previous.id <> target.id
                JOIN import_publication_release_draft saved ON saved.file_id = previous.id AND saved.content_id = previous.content_id
                WHERE moved.reviewed = 3 AND NOT EXISTS (SELECT 1 FROM scan_file retained WHERE retained.relative_path = previous.relative_path);
                DELETE FROM import_file_split WHERE EXISTS (
                    SELECT 1 FROM library_file f WHERE f.id = import_file_split.file_id AND f.root_id = $id
                        AND f.content_id IS NOT import_file_split.content_id);
                DELETE FROM library_file WHERE root_id = $id AND relative_path NOT IN (SELECT relative_path FROM scan_file);
                DELETE FROM library_series_cover WHERE root_id = $id AND series_key NOT IN (SELECT series_key FROM scan_cover);
                INSERT INTO library_series_cover(root_id, series_key, relative_path, size, modified_at, archive_entry, sha256)
                    SELECT $id, series_key, relative_path, size, modified_at, archive_entry, sha256 FROM scan_cover WHERE 1
                    ON CONFLICT(root_id, series_key) DO UPDATE SET relative_path = excluded.relative_path, size = excluded.size,
                        modified_at = excluded.modified_at, archive_entry = excluded.archive_entry, sha256 = excluded.sha256
                    WHERE (library_series_cover.relative_path, library_series_cover.size, library_series_cover.modified_at,
                           library_series_cover.archive_entry, library_series_cover.sha256)
                        IS NOT (excluded.relative_path, excluded.size, excluded.modified_at, excluded.archive_entry, excluded.sha256);
                DELETE FROM artwork.folder_cover WHERE (root_id = $id AND relative_path NOT IN (SELECT relative_path FROM scan_sidecar))
                    OR root_id NOT IN (SELECT root_id FROM library_folder);
                INSERT INTO artwork.folder_cover(root_id, series_key, relative_path, image_sha)
                    SELECT $id, series_key, relative_path, image_sha FROM scan_sidecar WHERE 1
                    ON CONFLICT(root_id, relative_path) DO UPDATE SET series_key = excluded.series_key, image_sha = excluded.image_sha
                    WHERE (folder_cover.series_key, folder_cover.image_sha) IS NOT (excluded.series_key, excluded.image_sha);
                DELETE FROM library_sidecar_stamp WHERE (root_id = $id AND relative_path NOT IN (
                    SELECT relative_path FROM scan_sidecar WHERE stamp IS NOT NULL)) OR root_id NOT IN (SELECT root_id FROM library_folder);
                INSERT INTO library_sidecar_stamp(root_id, relative_path, stamp)
                    SELECT $id, relative_path, stamp FROM scan_sidecar WHERE stamp IS NOT NULL
                    ON CONFLICT(root_id, relative_path) DO UPDATE SET stamp = excluded.stamp WHERE library_sidecar_stamp.stamp <> excluded.stamp;
                DELETE FROM artwork.archive_cover AS cover WHERE NOT EXISTS (
                    SELECT 1 FROM library_content c JOIN library_file f ON f.content_id = c.id JOIN library_folder folder ON folder.root_id = f.root_id
                    WHERE c.sha256 = cover.archive_sha
                );
                DELETE FROM artwork.archive_without_pages AS miss WHERE NOT EXISTS (
                    SELECT 1 FROM library_content c JOIN library_file f ON f.content_id = c.id JOIN library_folder folder ON folder.root_id = f.root_id
                    WHERE c.sha256 = miss.archive_sha
                );
                DELETE FROM artwork.image WHERE sha256 NOT IN (
                    SELECT image_sha FROM artwork.archive_cover
                    UNION SELECT image_sha FROM artwork.folder_cover
                    UNION SELECT cover.sha256 FROM library_series_cover cover JOIN library_folder folder ON folder.root_id = cover.root_id
                );
                PRAGMA artwork.incremental_vacuum(128);
                """;
        }
        command.ExecuteNonQuery();
        if (published)
        {
            command.CommandText = """
                UPDATE library_root SET state = 'complete', file_count = $count, last_scanned_at = $now,
                    skipped_links = $skipped, last_scan = $scan WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$count", count);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
            command.Parameters.AddWithValue("$skipped", skippedLinks);
            command.Parameters.AddWithValue("$scan", JsonSerializer.Serialize(scan.Snapshot() with { Phase = "complete" }));
            command.ExecuteNonQuery();
            ConfirmPublishedDuplicates(command);
            if (intakeReviews) CompleteIntakeReviews(database, transaction, rootId, cancellationToken);
            QueueMetadataSuggestions(database, transaction, rootId, trackScan: true);
            RecordLibraryAdditions(command, "f.root_id = $id");
            RecordChapterIdentities(database, command, """
                SELECT work_key FROM chapter_location_work WHERE root_id = $id
                UNION SELECT lower(root_id) || '/' || series_key FROM library_file WHERE root_id = $id AND series_key IS NOT NULL
                """);
            PublishArchiveEvidence(command);
        }
        command.CommandText = "DELETE FROM library_scan_checkpoint WHERE root_id = $id;";
        command.ExecuteNonQuery();
        cancellationToken.ThrowIfCancellationRequested();
        CommitCoverChanges(transaction);
        if (published) WakeMetadataSuggestions();
        return true;
    }

    private static void ConfirmPublishedDuplicates(SqliteCommand command)
    {
        command.CommandText = """
            CREATE TEMP TABLE scan_published_duplicates AS
            SELECT f.id AS file_id, f.content_id FROM library_file f
            JOIN library_folder folder ON folder.root_id = f.root_id
            JOIN content_metadata link ON link.content_id = f.content_id
            JOIN series_metadata metadata ON metadata.id = link.metadata_id
            WHERE f.root_id = $id AND folder.kind IN ('import', 'both')
                AND NOT EXISTS (SELECT 1 FROM file_association_review proof WHERE proof.file_id = f.id AND proof.content_id = f.content_id)
                AND NOT EXISTS (SELECT 1 FROM import_publication_release_draft draft WHERE draft.file_id = f.id AND draft.content_id = f.content_id)
                AND
            """ + " " + LinkedSeriesScope("f", "metadata") + " AND " + HasPublishedExactCopy + """
            ;
            INSERT OR IGNORE INTO file_association_review(file_id, content_id)
            SELECT file_id, content_id FROM scan_published_duplicates;
            DELETE FROM import_file_coverage WHERE file_id IN (SELECT file_id FROM scan_published_duplicates);
            DELETE FROM import_release_draft WHERE file_id IN (SELECT file_id FROM scan_published_duplicates);
            """;
        command.ExecuteNonQuery();
    }

    private static (long Count, long SkippedLinks) StageFiles(SqliteConnection database, LibraryRoot root, ScanProgress scan,
        (long SkippedLinks, LibraryFileFact[] Files)? savedPlan, CancellationToken cancellationToken)
    {
        var path = root.Path;
        // Build the inventory in a temporary table without holding the published catalog's write lock.
        using var transaction = database.BeginTransaction(deferred: true);
        using var insert = database.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO scan_file VALUES ($path, $extension, $size, $modified, $seriesKey, $seriesTitle, $directory, $volume, $chapter, $creatorKey, $creatorTitle, $creatorChapter, $folderStem, $folderTitle, $bareChapter);";
        var relativePath = insert.Parameters.Add("$path", SqliteType.Text);
        var extension = insert.Parameters.Add("$extension", SqliteType.Text);
        var size = insert.Parameters.Add("$size", SqliteType.Integer);
        var modified = insert.Parameters.Add("$modified", SqliteType.Text);
        var seriesKey = insert.Parameters.Add("$seriesKey", SqliteType.Text);
        var seriesTitle = insert.Parameters.Add("$seriesTitle", SqliteType.Text);
        var directory = insert.Parameters.Add("$directory", SqliteType.Text);
        var volume = insert.Parameters.Add("$volume", SqliteType.Text);
        var chapter = insert.Parameters.Add("$chapter", SqliteType.Text);
        var creatorKey = insert.Parameters.Add("$creatorKey", SqliteType.Text);
        var creatorTitle = insert.Parameters.Add("$creatorTitle", SqliteType.Text);
        var creatorChapter = insert.Parameters.Add("$creatorChapter", SqliteType.Text);
        var folderStem = insert.Parameters.Add("$folderStem", SqliteType.Text);
        var folderTitle = insert.Parameters.Add("$folderTitle", SqliteType.Text);
        var bareChapter = insert.Parameters.Add("$bareChapter", SqliteType.Text);
        insert.Prepare();

        long count = 0;
        void AddFile(LibraryFileFact file)
        {
            scan.BeginFile(file.RelativePath);
            relativePath.Value = file.RelativePath;
            extension.Value = file.Extension;
            size.Value = file.Size;
            modified.Value = file.ModifiedAt;
            var loose = file.Extension == LooseImagePages.Format;
            var namingPath = loose ? file.RelativePath + ".cbz" : file.RelativePath;
            var name = SeriesSuggestions.ScanName(namingPath, path);
            seriesKey.Value = name.Key;
            seriesTitle.Value = (object?)name.Title ?? DBNull.Value;
            directory.Value = loose ? file.RelativePath : namingPath[..Math.Max(namingPath.LastIndexOf('/'), 0)];
            volume.Value = (object?)name.Volume ?? DBNull.Value;
            chapter.Value = (object?)name.Chapter ?? DBNull.Value;
            creatorKey.Value = (object?)name.CreatorRelease?.Key ?? DBNull.Value;
            creatorTitle.Value = (object?)name.CreatorRelease?.Title ?? DBNull.Value;
            creatorChapter.Value = (object?)name.CreatorRelease?.Chapter ?? DBNull.Value;
            folderStem.Value = (object?)name.LocalName?.Stem ?? DBNull.Value;
            folderTitle.Value = (object?)name.LocalName?.Title ?? DBNull.Value;
            bareChapter.Value = (object?)name.LocalName?.BareChapter ?? DBNull.Value;
            insert.ExecuteNonQuery();
            count++;
            scan.Discovered(file.Size);
        }

        long skippedLinks;
        if (savedPlan is { } plan)
        {
            skippedLinks = plan.SkippedLinks;
            foreach (var planned in plan.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = MediaFiles.Resolve(path, planned.RelativePath);
                if (file is null) continue;
                if (planned.Extension == LooseImagePages.Format)
                {
                    if (LooseImagePages.Describe(file, planned.RelativePath) is { } refreshed) AddFile(refreshed);
                    continue;
                }
                if (file.Exists &&
                    (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                    AddFile(planned with { Size = file.Length, ModifiedAt = file.LastWriteTimeUtc });
            }
        }
        else
        {
            skippedLinks = LibraryScanner.Collect(path, AddFile, cancellationToken);
        }
        insert.CommandText = """
            WITH numbered AS (
                SELECT creator_series_key, MIN(creator_series_title) AS title FROM scan_file
                WHERE creator_series_key IS NOT NULL
                GROUP BY creator_series_key HAVING COUNT(DISTINCT creator_chapter) >= 2
            )
            UPDATE scan_file AS f SET series_key = numbered.creator_series_key, series_title = numbered.title,
                chapter_hint = f.creator_chapter
            FROM numbered WHERE f.creator_series_key = numbered.creator_series_key;
            """;
        insert.ExecuteNonQuery();
        StageFolderChapters(database, transaction, root.Id);
        transaction.Commit();
        return (count, skippedLinks);
    }

    private SqliteConnection OpenDatabase()
    {
        var database = ServerStore.CreateConnection(dataDirectory);
        try
        {
            database.Open();
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }
}
