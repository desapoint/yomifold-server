using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record ReaderSource(string FileId, Guid RootId, string SeriesKey, string RootPath, string RelativePath, long Size,
    DateTimeOffset ModifiedAt, byte[] Hash, string? ScanStamp, string Format);
internal sealed record ReaderSeries(string? Title, string? ReleaseTitle, string? Volume, string[] Chapters, SeriesMetadata? Metadata, bool VolumeArchive);
internal sealed record ReaderReleaseChoice(string ContentId, string FileId, string RelativePath, string Format, int? PageCount,
    bool HasCover, string? CoverSeriesKey, ReleaseTags Tags);
internal sealed record ReaderReleases(Guid RootId, string SeriesKey, string? Volume, string? Chapter, IReadOnlyList<ReaderReleaseChoice> Items)
{
    public ReaderLayoutChoice[] Layouts { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReaderReleasePolicy? Policy { get; init; }
}
internal sealed record ReaderLayoutChoice(string Id, string Name, int Pages);
internal sealed record ReadingProgress(int PageIndex, int Revision, bool Completed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ScrollOffset = null);
internal sealed record ReadingChange(Guid UpdateId, int BaseRevision, int PageIndex, bool? Completed, int? ScrollOffset,
    bool FinishBoundary = false, string? ExpectedManifest = null);
internal sealed record ReadingResult(ReadingProgress Progress, bool Conflict);
internal sealed record ResumeReading(string ContentId, string Title, Guid RootId, string SeriesKey, bool HasCover,
    DateTimeOffset? LastScannedAt, int PageIndex, int PageCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AtEnding = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReaderWindowRequest? Mapping { get; init; }
}

internal sealed partial class LibraryStore
{
    private static int? ReadPages(int? pageCount, int? pageIndex, bool completed) =>
        pageCount is { } count ? completed ? count : pageIndex is > 0 ? Math.Min(pageIndex.Value + 1, count) : 0 : null;

    // Old readers recorded a first revision on the cover. Later revisions can represent a return after reading.
    private static string ReadingActivity(string alias) =>
        $"({alias}.completed OR {alias}.page_index > 0 OR ({alias}.page_count > 1 AND {alias}.revision > 1))";

    public IReadOnlyList<ReaderSource> ReadSources(string contentId, Guid? publishedRoot = null)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT f.id, r.id, f.series_key, folder.path, f.relative_path, f.size, f.modified_at, c.sha256, f.scan_stamp, f.extension
            FROM library_file f JOIN library_content c ON c.id = f.content_id
            JOIN library_folder folder ON folder.root_id = f.root_id JOIN library_root r ON r.id = f.root_id
            WHERE c.id = $id AND f.extension IN ('cbz', 'zip', 'cbr', 'rar', 'cb7', '7z', 'pdf', 'epub', 'images')
            """ + (publishedRoot is null ? "" : " AND f.root_id = $publishedRoot " + LibraryVisibility)
            + " ORDER BY r.state = 'complete' DESC, r.last_scanned_at DESC, f.relative_path;";
        command.Parameters.AddWithValue("$id", contentId);
        if (publishedRoot is { } root) command.Parameters.AddWithValue("$publishedRoot", root);
        var sources = new List<ReaderSource>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            sources.Add(new(rows.GetString(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetInt64(5),
                rows.GetDateTimeOffset(6), rows.GetFieldValue<byte[]>(7), ReadText(rows, 8), rows.GetString(9)));
        }
        return sources;
    }

    public bool WasReaderPageDelivered(string contentId, int revision, int index)
    {
        using var database = OpenDatabase();
        using var command = ReaderPageDeliveryCommand(database, contentId, revision, index);
        command.CommandText = """
            SELECT 1 FROM reader_page_delivery
            WHERE content_id = $content AND revision = $revision AND page_index = $index;
            """;
        return command.ExecuteScalar() is not null;
    }

    public void RecordReaderPageDelivery(string contentId, int revision, int index)
    {
        using var database = OpenDatabase();
        using var command = ReaderPageDeliveryCommand(database, contentId, revision, index);
        command.CommandText = """
            INSERT OR IGNORE INTO reader_page_delivery (content_id, revision, page_index)
            SELECT id, $revision, $index FROM library_content WHERE id = $content;
            """;
        command.ExecuteNonQuery();
    }

    private static SqliteCommand ReaderPageDeliveryCommand(SqliteConnection database, string contentId, int revision, int index)
    {
        var command = database.CreateCommand();
        command.Parameters.AddWithValue("$content", contentId);
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$index", index);
        return command;
    }

    public ReaderSeries? ReadReaderSeries(ReaderSource source, string contentId, Guid owner)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, source.RootId, source.SeriesKey, published: true);
        command.Parameters.AddWithValue("$file", source.FileId);
        command.Parameters.AddWithValue("$content", contentId);
        command.CommandText = $$"""
            SELECT f.series_title, f.volume_hint, f.chapter_hint, {{FinishedOneShot}}, {{InferredFileVolume}}, {{AssignedFileChapters}},
                c.manual_volume, {{InferredFileChapters}}
            FROM library_file_numbered f JOIN library_content c ON c.id = f.content_id
            WHERE f.root_id = $root AND f.id = $file AND f.content_id = $content;
            """;
        FileCoverageState coverage;
        string? title;
        bool volumeArchive;
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read()) return null;
            title = ReadText(rows, 0);
            volumeArchive = !rows.IsDBNull(1) && rows.IsDBNull(2);
            coverage = FileCoverage(ReadText(rows, 1), ReadText(rows, 2), rows.GetBoolean(3), ReadText(rows, 4),
                JsonSerializer.Deserialize<string[][]>(rows.GetString(5)) ?? [], ReadText(rows, 6), ReadText(rows, 7));
        }
        if (coverage.Volume is null && coverage.Chapters.Length > 0)
            coverage = InheritFileVolumes(coverage, ReadChapterVolumes(command, VolumeLinks)
                .ToDictionary(entry => entry.Chapter, entry => entry.Volume, StringComparer.Ordinal));
        var metadata = ReadMetadata(command);
        string? releaseTitle = null;
        if (metadata is not null && !coverage.MultipleVolumes && (coverage.Volume is not null || coverage.Chapters.Length == 1))
        {
            command.Parameters.AddWithValue("$volume", coverage.Volume ?? "");
            var chapter = coverage.Chapters is [var single] ? single : "";
            command.Parameters.AddWithValue("$chapter", chapter);
            var chapterId = ResolveReleaseChapter(command, source.RootId, owner, chapter);
            command.Parameters.AddWithValue("$chapterIdentity", (object?)chapterId ?? DBNull.Value);
            command.CommandText = """
                WITH chosen AS (SELECT title FROM canonical_chapter_title WHERE chapter_id = $chapterIdentity),
                candidates AS (
                    SELECT title, 2 AS priority FROM chosen
                    UNION ALL
                    SELECT title, chapter <> '' FROM series_release_metadata
                    WHERE volume = $volume AND (chapter = '' AND $volume <> '' OR chapter = $chapter AND NOT EXISTS (SELECT 1 FROM chosen))
                        AND title_source IS NULL AND series_id =
                """ + " " + MetadataIdForGroup + " ) SELECT title FROM candidates WHERE title IS NOT NULL ORDER BY priority DESC LIMIT 1;";
            releaseTitle = command.ExecuteScalar() as string;
        }
        return new(metadata?.Title ?? title, releaseTitle, coverage.Volume, coverage.Chapters, metadata, volumeArchive || coverage.Chapters.Length > 1);
    }

    public ReaderReleases ReadReaderReleases(ReaderSource source, string contentId, Guid owner, string? volume, string? chapter, bool published)
    {
        if (volume is null && chapter is null && ReadReaderSeries(source, contentId, owner) is { } reading)
        {
            volume = reading.Volume;
            if (!reading.VolumeArchive && reading.Chapters is [var single]) chapter = single;
        }
        var releases = chapter is not null
            ? ReadChapterReleases(source.RootId, source.SeriesKey, volume ?? "", chapter, owner, published)
            : volume is not null ? ReadVolumeReleases(source.RootId, source.SeriesKey, volume, owner, published) : null;
        var empty = new ReaderReleases(source.RootId, source.SeriesKey, volume, chapter, []);
        if (releases is not { Count: > 1 } || !releases.Any(item => item.ContentId == contentId)) return empty;

        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, source.RootId, source.SeriesKey, published);
        command.Parameters.AddWithValue("$contentIds", JsonSerializer.Serialize(releases.Select(item => item.ContentId)));
        command.Parameters.AddWithValue("$file", source.FileId);
        command.Parameters.AddWithValue("$owner", owner);
        command.CommandText = $$"""
            WITH candidates AS (
                SELECT f.id, f.content_id, f.relative_path, f.extension, f.series_key,
                    ROW_NUMBER() OVER (PARTITION BY f.content_id ORDER BY f.id = $file DESC, f.relative_path, f.id) AS representative
                FROM library_file f WHERE f.root_id = $root AND {{GroupSeriesKeys}} AND
                    f.extension IN ('cbz', 'zip', 'cbr', 'rar', 'cb7', '7z', 'pdf', 'epub', 'images') AND f.content_id IN (SELECT value FROM json_each($contentIds))
                {{SeriesVisibility(published)}}
            )
            SELECT f.content_id, f.id, f.relative_path, f.extension, COALESCE(progress.page_count, content.archive_page_count),
                EXISTS(SELECT 1 FROM artwork.archive_cover art JOIN artwork.image image ON image.sha256 = art.image_sha
                    WHERE art.archive_sha = content.sha256),
                (SELECT cover.series_key FROM library_series_cover cover
                    WHERE cover.root_id = $root AND cover.series_key = f.series_key),
                {{ReleaseTagColumns}}
            FROM candidates f JOIN library_content content ON content.id = f.content_id
            LEFT JOIN reading_progress progress ON progress.content_id = f.content_id AND progress.owner_id = $owner
            LEFT JOIN release_tag tag ON tag.content_id = f.content_id
            WHERE f.representative = 1 ORDER BY f.id = $file DESC, f.relative_path, f.id;
            """;
        using var rows = command.ExecuteReader();
        var choices = new List<ReaderReleaseChoice>();
        while (rows.Read())
            choices.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                ReadInt(rows, 4), rows.GetBoolean(5), ReadText(rows, 6), ReadTags(rows, 7)));
        return empty with { Items = choices.Any(item => item.ContentId == contentId) ? choices : [] };
    }

    public ReadingProgress ReadProgress(Guid owner, string content)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$content", content);
        return ReadProgress(command, out _);
    }

    public ReadingResult SaveProgress(Guid owner, string content, ReadingChange change, int pageCount, string manifest,
        ReaderSource? source = null, IReadOnlyList<ChapterSpan>? spans = null)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$content", content);
        var progress = ReadProgress(command, out var previousManifest);

        command.Parameters.AddWithValue("$update", change.UpdateId);
        command.CommandText = """
            SELECT 1 FROM reading_progress_event WHERE owner_id = $owner AND content_id = $content AND update_id = $update;
            """;
        if (command.ExecuteScalar() is not null) return new(progress, false);
        if (change.BaseRevision != progress.Revision) return new(progress, true);
        if (change.PageIndex == 0 && progress.PageIndex == 0 && change.Completed is null) return new(progress, false);

        var completed = change.Completed ?? progress.Completed;
        if (source is not null && spans is { Count: > 0 } && change.Completed != false &&
            (progress.Revision == 0 || previousManifest == manifest) &&
            (change.FinishBoundary || change.PageIndex > progress.PageIndex && change.PageIndex - progress.PageIndex <= 2))
        {
            using var group = GroupCommand(database, transaction, source.RootId, source.SeriesKey, published: true);
            AddWorkKey(group, source.RootId);
            group.Parameters.AddWithValue("$owner", owner);
            var finished = spans.Where(span => progress.PageIndex >= span.FirstPage && progress.PageIndex <= span.LastPage &&
                (change.PageIndex > span.LastPage || change.FinishBoundary && change.PageIndex == span.LastPage))
                .Select(span => span.ChapterId).Distinct().ToArray();
            if (finished.Length > 0)
            {
                group.Parameters.AddWithValue("$completed", true);
                SaveCanonicalChapterCompletions(group, finished);
            }
            var volumes = spans.Where(span => span.Volume.Length > 0 && (span.FirstPage > 0 || span.LastPage < pageCount - 1))
                .Select(span => span.Volume).Distinct().ToArray();
            if (change.FinishBoundary && volumes.Length > 0 && !progress.Completed)
            {
                group.Parameters.AddWithValue("$released", ReadMetadata(group)?.TotalChapters ?? 0);
                group.Parameters.AddWithValue("$finishedVolumes", JsonSerializer.Serialize(volumes));
                group.CommandText = VolumeStatusCatalog(true, progressOnly: true) + """
                    SELECT COUNT(*) FROM volume_status WHERE completed
                        AND volume IN (SELECT value FROM json_each($finishedVolumes));
                    """;
                completed = Convert.ToInt64(group.ExecuteScalar()) == volumes.Length;
            }
        }

        var scrollOffset = change.ScrollOffset ?? (change.PageIndex == progress.PageIndex ? progress.ScrollOffset : null);
        var next = new ReadingProgress(change.PageIndex, checked(progress.Revision + 1), completed, scrollOffset);
        command.Parameters.AddWithValue("$position", next.PageIndex);
        command.Parameters.AddWithValue("$pageCount", pageCount);
        command.Parameters.AddWithValue("$revision", next.Revision);
        command.Parameters.AddWithValue("$complete", next.Completed);
        command.Parameters.AddWithValue("$ending", change.FinishBoundary && next.Completed);
        command.Parameters.AddWithValue("$setCompleted", change.Completed.HasValue);
        command.Parameters.AddWithValue("$offset", (object?)next.ScrollOffset ?? DBNull.Value);
        command.Parameters.AddWithValue("$manifest", manifest);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.CommandText = """
            INSERT INTO reading_progress(owner_id, content_id, page_index, page_count, revision, completed, updated_at, scroll_offset, resume_at_ending, manifest)
            VALUES ($owner, $content, $position, $pageCount, $revision, $complete, $now, $offset, $ending, $manifest)
            ON CONFLICT(owner_id, content_id) DO UPDATE SET page_index = excluded.page_index, page_count = excluded.page_count,
                revision = excluded.revision, completed = excluded.completed, updated_at = excluded.updated_at, scroll_offset = excluded.scroll_offset,
                manifest = excluded.manifest,
                resume_at_ending = CASE WHEN $setCompleted THEN excluded.resume_at_ending ELSE reading_progress.resume_at_ending END;
            INSERT INTO reading_progress_event VALUES ($owner, $content, $update, $revision);
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return new(next, false);
    }

    public ResumeReading? ReadResume(Guid owner) => ReadRecentReads(owner, 1).FirstOrDefault();

    public IReadOnlyList<ResumeReading> ReadRecentReads(Guid owner, int limit = 12)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = $$"""
            WITH reading_locations AS (
                SELECT p.content_id, COALESCE(m.title, f.series_title, f.relative_path) AS title, f.root_id, f.series_key,
                    r.last_scanned_at, {{ReaderDisplayPageIndex("p.content_id", "p.page_index", "visibility")}} AS page_index,
                    COALESCE(visibility.visible_count, p.page_count) AS page_count, p.updated_at, f.id, p.completed, p.resume_at_ending, cm.metadata_id,
                    ROW_NUMBER() OVER (PARTITION BY p.content_id ORDER BY r.state = 'complete' DESC, f.relative_path, f.root_id) AS location,
                    NULL AS window_id, NULL AS chapter, NULL AS volume, NULL AS release_id, NULL AS node
                FROM reading_progress p JOIN library_file f ON f.content_id = p.content_id
                JOIN library_folder folder ON folder.root_id = f.root_id JOIN library_root r ON r.id = f.root_id
                LEFT JOIN content_metadata cm ON cm.content_id = f.content_id LEFT JOIN series_metadata m ON m.id = cm.metadata_id
                LEFT JOIN active_reader_review_projection visibility ON visibility.content_id = p.content_id
                WHERE p.owner_id = $owner AND {{ReadingActivity("p")}}
                    AND f.extension IN ('cbz', 'zip', 'cbr', 'rar', 'cb7', '7z', 'pdf', 'epub', 'images') AND r.state <> 'unavailable'
                    {{SeriesVisibility(true)}}
                UNION ALL
                SELECT p.anchor_content_id, COALESCE(m.title, f.series_title, f.relative_path), f.root_id, f.series_key,
                    r.last_scanned_at, p.page_index, p.page_count, p.updated_at, f.id, p.completed, p.completed, cm.metadata_id,
                    ROW_NUMBER() OVER (PARTITION BY p.window_id ORDER BY f.relative_path, f.id),
                    p.window_id, p.chapter, p.volume, p.release_id, p.node
                FROM reader_mapped_progress p JOIN library_file f ON f.root_id = p.root_id AND f.series_key = p.series_key
                    AND f.content_id = p.anchor_content_id
                JOIN library_folder folder ON folder.root_id = f.root_id JOIN library_root r ON r.id = f.root_id
                LEFT JOIN content_metadata cm ON cm.content_id = f.content_id LEFT JOIN series_metadata m ON m.id = cm.metadata_id
                WHERE p.owner_id = $owner AND r.state <> 'unavailable' {{SeriesVisibility(true)}}
            ), activity AS (
                SELECT *, ROW_NUMBER() OVER (PARTITION BY root_id, COALESCE(metadata_id, series_key)
                    ORDER BY updated_at DESC, content_id) AS series_activity
                FROM reading_locations WHERE location = 1
            )
            SELECT read.content_id, read.title, read.root_id, read.series_key,
                EXISTS(SELECT 1 FROM library_series_cover cover WHERE cover.root_id = read.root_id AND cover.series_key = read.series_key),
                read.last_scanned_at, read.page_index, read.page_count, read.id, read.completed,
                read.window_id, read.chapter, read.volume, read.release_id, read.node
            FROM activity read WHERE NOT read.completed OR (read.resume_at_ending AND read.series_activity = 1)
            ORDER BY read.updated_at DESC, read.content_id;
            """;
        command.Parameters.AddWithValue("$owner", owner);
        var items = new List<ResumeReading>(limit);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var rows = command.ExecuteReader();
        while (items.Count < limit && rows.Read())
        {
            var item = new ResumeReading(rows.GetString(0), rows.GetString(1), rows.GetGuid(2), rows.GetString(3), rows.GetBoolean(4),
                rows.IsDBNull(5) ? null : rows.GetDateTimeOffset(5), rows.GetInt32(6), rows.GetInt32(7));
            if (!rows.IsDBNull(10))
                item = item with { FileId = rows.GetString(8), AtEnding = rows.GetBoolean(9),
                    Mapping = new(ReadText(rows, 11), ReadText(rows, 12), ReadText(rows, 13), ReadText(rows, 14)) };
            else if (rows.GetBoolean(9))
            {
                var handoff = ReadResumeHandoff(item.RootId, item.SeriesKey, rows.GetString(8), item.ContentId, owner);
                if (handoff is null) continue;
                item = item with { ContentId = handoff.ContentId, SeriesKey = handoff.SeriesKey, FileId = handoff.FileId,
                    PageIndex = handoff.PageIndex, PageCount = handoff.PageCount ?? item.PageCount, AtEnding = handoff.AtEnding };
            }
            if (seen.Add(item.ContentId)) items.Add(item);
        }
        return items;
    }

    private static ReadingProgress ReadProgress(SqliteCommand command, out string? manifest)
    {
        command.CommandText = "SELECT page_index, revision, completed, scroll_offset, manifest FROM reading_progress WHERE owner_id = $owner AND content_id = $content;";
        using var rows = command.ExecuteReader();
        manifest = null;
        if (!rows.Read()) return new(0, 0, false);
        manifest = ReadText(rows, 4);
        return new(rows.GetInt32(0), rows.GetInt32(1), rows.GetBoolean(2), ReadInt(rows, 3));
    }
}
