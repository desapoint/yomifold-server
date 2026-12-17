using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record ContinuityAsset(string ChapterId, string Chapter, string Volume, string ContentId, string FileId, string SeriesKey,
    bool WholeChapter, int SavedPage, DateTimeOffset? SavedAt, int? ScrollOffset, int? SavedPageCount, string? SavedManifest);
internal sealed record ChapterAlignment(string ChapterId, string ChapterContentId, string ReleaseContentId,
    int ChapterPages, int ReleasePages, int FirstPage, string ChapterManifest, string ReleaseManifest)
{
    public string ManifestFor(string contentId) => contentId == ChapterContentId ? ChapterManifest : ReleaseManifest;

    public bool Matches(string contentId, ReaderManifest manifest) => contentId == ChapterContentId
        ? ChapterPages == manifest.Pages.Count && ChapterManifest == manifest.Fingerprint
        : contentId == ReleaseContentId && ReleasePages == manifest.Pages.Count && ReleaseManifest == manifest.Fingerprint
            && FirstPage >= 0 && ChapterPages > 0 && FirstPage <= ReleasePages - ChapterPages;
}
internal sealed record ChapterSpan(string ChapterId, string Chapter, string Volume, int FirstPage, int LastPage);
internal sealed record YomiChapterSlice(string Id, string ContentId, int FirstPage, int PageCount, int PageRevision, string? Manifest);
internal sealed record ReaderResumePosition(int PageIndex, int? ScrollOffset = null);
internal sealed record ReaderContinuity(ReaderResumePosition? Resume, ChapterSpan[] Chapters,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ChapterEntryPage = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DiscoveryPending = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VerifiedSwitch = false);

internal sealed partial class LibraryStore
{
    public IReadOnlyList<ContinuityAsset> ReadContinuityAssets(ReaderSource source, Guid owner)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        return ReadContinuityAssets(database, transaction, source, owner);
    }

    private static IReadOnlyList<ContinuityAsset> ReadContinuityAssets(SqliteConnection database, SqliteTransaction transaction,
        ReaderSource source, Guid owner)
    {
        using var command = GroupCommand(database, transaction, source.RootId, source.SeriesKey, published: true);
        command.Parameters.AddWithValue("$file", source.FileId);
        command.CommandText = $$"""
            SELECT EXISTS(SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.id = $file AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}});
            """;
        if (Convert.ToInt64(command.ExecuteScalar()) != 1) return [];
        return ReadContinuityAssets(command, source.RootId, owner);
    }

    public IReadOnlyList<ContinuityAsset> ReadYomiContinuityAssets(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        // Projection sources are checked separately. Sibling candidates use the usual path ordering.
        command.Parameters.AddWithValue("$file", DBNull.Value);
        return ReadContinuityAssets(command, root, Guid.Empty);
    }

    private static IReadOnlyList<ContinuityAsset> ReadContinuityAssets(SqliteCommand command, Guid root, Guid owner)
    {
        command.Parameters.AddWithValue("$owner", owner);
        AddWorkKey(command, root);
        command.CommandText = "WITH coverage AS MATERIALIZED (" + ScopedGroupCoverage(true) + "), covered AS (SELECT * FROM coverage), "
            + "volume_archives AS (" + GroupVolumeArchives + "), " + ChapterStateQueries + ", " + ChapterAssets + $$"""
            , memberships AS (
                SELECT asset.canonical_id, asset.content_id FROM chapter_assets asset
                UNION
                SELECT tuple.canonical_id, archive.content_id
                FROM volume_archives archive JOIN chapter_tuples tuple ON tuple.volume = archive.volume
                WHERE NOT EXISTS (SELECT 1 FROM coverage c WHERE c.content_id = archive.content_id)
            ), labels AS (
                SELECT canonical_id, label, volume, ROW_NUMBER() OVER (
                    PARTITION BY canonical_id ORDER BY volume = '', volume, label) AS rank FROM chapter_tuples
            ), candidates AS (
                SELECT f.id, f.series_key, f.content_id, ROW_NUMBER() OVER (
                    PARTITION BY f.content_id ORDER BY f.id = $file DESC, f.relative_path, f.id) AS rank
                FROM library_file f JOIN library_root r ON r.id = f.root_id
                WHERE f.root_id = $root AND {{GroupSeriesKeys}} AND r.state <> 'unavailable'
                    AND f.extension IN ('cbz', 'zip', 'cbr', 'rar', 'cb7', '7z', 'pdf', 'epub', 'images')
                    {{SeriesVisibility(true)}}
            )
            SELECT candidate.content_id, candidate.id, candidate.series_key, label.canonical_id, label.label, label.volume,
                NOT EXISTS (SELECT 1 FROM volume_archives archive WHERE archive.content_id = candidate.content_id)
                    AND (SELECT COUNT(*) FROM memberships m WHERE m.content_id = candidate.content_id) = 1
                    AND NOT EXISTS(SELECT 1 FROM active_reader_page_review mark WHERE mark.content_id = candidate.content_id
                        AND mark.chapter = label.label),
                COALESCE(progress.page_index, 0), progress.updated_at, progress.scroll_offset, progress.page_count, progress.manifest
            FROM memberships member JOIN labels label ON label.canonical_id = member.canonical_id AND label.rank = 1
            JOIN candidates candidate ON candidate.content_id = member.content_id AND candidate.rank = 1
            LEFT JOIN reading_progress progress ON progress.content_id = candidate.content_id AND progress.owner_id = $owner
            ORDER BY progress.updated_at DESC, candidate.content_id;
            """;
        var result = new List<ContinuityAsset>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            result.Add(new(rows.GetString(3), rows.GetString(4), rows.GetString(5), rows.GetString(0), rows.GetString(1), rows.GetString(2),
                rows.GetBoolean(6), rows.GetInt32(7), rows.IsDBNull(8) ? null : rows.GetDateTimeOffset(8), ReadInt(rows, 9), ReadInt(rows, 10), ReadText(rows, 11)));
        return result;
    }

    public IReadOnlyList<ChapterAlignment> ReadChapterAlignments(string content)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$content", content);
        return ReadChapterAlignments(command, "(chapter_content_id = $content OR release_content_id = $content)");
    }

    public ILookup<string, ChapterAlignment> ReadYomiChapterAlignments(IEnumerable<string> contents)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$contents", JsonSerializer.Serialize(contents));
        var alignments = ReadChapterAlignments(command, """
            (chapter_content_id IN (SELECT value FROM json_each($contents))
                OR release_content_id IN (SELECT value FROM json_each($contents)))
            """);
        return alignments.SelectMany(alignment => new[] { alignment.ChapterContentId, alignment.ReleaseContentId }
                .Distinct(StringComparer.Ordinal).Select(content => (Content: content, Alignment: alignment)))
            .ToLookup(item => item.Content, item => item.Alignment, StringComparer.Ordinal);
    }

    private static IReadOnlyList<ChapterAlignment> ReadChapterAlignments(SqliteCommand command, string scope)
    {
        command.Parameters.AddWithValue("$revision", BookReader.PageRevision);
        command.CommandText = """
            SELECT chapter_id, chapter_content_id, release_content_id, chapter_pages, release_pages, first_page, chapter_manifest, release_manifest
            FROM reader_chapter_alignment
            WHERE page_revision = $revision AND chapter_manifest IS NOT NULL AND release_manifest IS NOT NULL
                AND
            """ + " " + scope + ";";
        var result = new List<ChapterAlignment>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5),
                rows.GetString(6), rows.GetString(7)));
        return result;
    }

    public void SaveChapterAlignment(ChapterAlignment alignment)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            INSERT INTO reader_chapter_alignment(chapter_id, chapter_content_id, release_content_id, page_revision,
                chapter_pages, release_pages, first_page, chapter_manifest, release_manifest)
            SELECT $chapter, $source, $target, $revision, $sourcePages, $targetPages, $offset, $sourceManifest, $targetManifest
            WHERE EXISTS(SELECT 1 FROM canonical_chapter WHERE id = $chapter)
                AND (SELECT COUNT(*) FROM library_content WHERE id IN ($source, $target)) = 2
            ON CONFLICT(chapter_id, chapter_content_id, release_content_id, page_revision) DO UPDATE SET
                chapter_pages = excluded.chapter_pages, release_pages = excluded.release_pages, first_page = excluded.first_page,
                chapter_manifest = excluded.chapter_manifest, release_manifest = excluded.release_manifest;
            """;
        command.Parameters.AddWithValue("$chapter", alignment.ChapterId);
        command.Parameters.AddWithValue("$source", alignment.ChapterContentId);
        command.Parameters.AddWithValue("$target", alignment.ReleaseContentId);
        command.Parameters.AddWithValue("$revision", BookReader.PageRevision);
        command.Parameters.AddWithValue("$sourcePages", alignment.ChapterPages);
        command.Parameters.AddWithValue("$targetPages", alignment.ReleasePages);
        command.Parameters.AddWithValue("$offset", alignment.FirstPage);
        command.Parameters.AddWithValue("$sourceManifest", alignment.ChapterManifest);
        command.Parameters.AddWithValue("$targetManifest", alignment.ReleaseManifest);
        command.ExecuteNonQuery();
    }

    public YomiChapterSlice? ReadYomiChapterSlice(Guid root, string id)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$id", id);
        command.CommandText = """
            SELECT content_id, first_page, page_count, page_revision, manifest FROM yomi_chapter_slice
            WHERE root_id = $root AND id = $id;
            """;
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(id, rows.GetString(0), rows.GetInt32(1), rows.GetInt32(2), rows.GetInt32(3), ReadText(rows, 4)) : null;
    }
}
