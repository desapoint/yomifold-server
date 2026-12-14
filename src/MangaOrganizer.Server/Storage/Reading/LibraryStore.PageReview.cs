using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ReviewedPage(int Index, string? Chapter = null, int? ChapterEnd = null, int? ExtrasEnd = null, bool Hidden = false);
internal sealed record ReviewedChapterPage(string Volume, string Chapter, int First, int? Last);
internal sealed record ArchivePageReview(string Manifest, string Revision, ReviewedPage[] Marks)
{
    internal string VisibilityRevision => Create(Manifest, Marks.Where(mark => mark.Hidden || mark.ExtrasEnd.HasValue)
        .Select(mark => new ReviewedPage(mark.Index, ExtrasEnd: mark.ExtrasEnd, Hidden: mark.Hidden)).ToArray()).Revision;

    public int[] VisiblePages(int first, int count)
    {
        var excluded = new HashSet<int>();
        foreach (var mark in Marks)
        {
            if (mark.Hidden) excluded.Add(mark.Index);
            if (mark.ExtrasEnd is { } end)
                for (var page = Math.Max(first, mark.Index); page <= Math.Min(end, first + count - 1); page++)
                    excluded.Add(page);
        }
        return Enumerable.Range(first, count).Where(page => !excluded.Contains(page)).ToArray();
    }

    internal static ArchivePageReview Create(string manifest, ReviewedPage[] marks) =>
        new(manifest, Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { manifest, marks }))), marks);
}

internal sealed partial class LibraryStore
{
    private static string ReaderExcludedPageCount(string content, string first, string last) => $"""
        COALESCE((SELECT SUM(MIN(hidden.last_page, {last}) - MAX(hidden.first_page, {first}) + 1)
            FROM reader_review_excluded_ranges hidden
            WHERE hidden.content_id = {content} AND hidden.first_page <= {last} AND hidden.last_page >= {first}), 0)
        """;

    public ArchivePageReview? ReadCurrentPageVisibility(string content)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$policy", BookReader.PageRevision);
        command.CommandText = """
            SELECT manifest.fingerprint FROM reader_page_manifest manifest
            WHERE manifest.content_id = $content AND manifest.page_revision = $policy
                AND EXISTS (SELECT 1 FROM reader_page_review mark WHERE mark.content_id = $content
                    AND mark.manifest = manifest.fingerprint AND (mark.hidden OR mark.extras_end IS NOT NULL));
            """;
        return command.ExecuteScalar() is string hash ? ReadPageReview(command, content, hash) : null;
    }

    public ArchivePageReview ReadPageReview(string content, string manifest)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        return ReadPageReview(command, content, manifest);
    }

    private static ArchivePageReview ReadPageReview(SqliteCommand command, string content, string manifest)
    {
        if (!command.Parameters.Contains("$content")) command.Parameters.AddWithValue("$content", content);
        if (!command.Parameters.Contains("$manifest")) command.Parameters.AddWithValue("$manifest", manifest);
        command.CommandText = """
            SELECT page_index, chapter, chapter_end, extras_end, hidden FROM reader_page_review
            WHERE content_id = $content AND manifest = $manifest ORDER BY page_index;
            """;
        var marks = new List<ReviewedPage>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            marks.Add(new(rows.GetInt32(0), ReadText(rows, 1), ReadInt(rows, 2), ReadInt(rows, 3), rows.GetBoolean(4)));
        return ArchivePageReview.Create(manifest, [.. marks]);
    }

    public IReadOnlyDictionary<string, ReviewedPage[]> ReadSeriesPageReviews(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        command.CommandText = $$"""
            SELECT content_id, page_index, chapter, chapter_end, extras_end, hidden
            FROM active_reader_page_review review
            WHERE EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.content_id = review.content_id
                AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}})
            ORDER BY content_id, page_index;
            """;
        var marks = new Dictionary<string, List<ReviewedPage>>(StringComparer.Ordinal);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var content = rows.GetString(0);
            if (!marks.TryGetValue(content, out var pages)) marks.Add(content, pages = []);
            pages.Add(new(rows.GetInt32(1), ReadText(rows, 2), ReadInt(rows, 3), ReadInt(rows, 4), rows.GetBoolean(5)));
        }
        return marks.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray(), StringComparer.Ordinal);
    }

    public ReviewedChapterPage[] ReadReviewedChapterPages(string content, string manifest)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT volume, chapter, page_index, last_page FROM reader_review_chapter_ranges
            WHERE content_id = $content AND manifest = $manifest ORDER BY page_index;
            """;
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$manifest", manifest);
        var result = new List<ReviewedChapterPage>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2), ReadInt(rows, 3)));
        return [.. result];
    }

    public ArchivePageReview? SavePageReview(Guid root, string series, ReaderBook book, string content, string revision, ReviewedPage[] marks)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        command.Parameters.AddWithValue("$file", book.Source.FileId);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$manifest", book.Manifest.Fingerprint);
        command.Parameters.AddWithValue("$pageRevision", BookReader.PageRevision);
        command.CommandText = $$"""
            SELECT COALESCE(f.volume_hint, '') FROM library_file_numbered f
            WHERE f.id = $file AND f.root_id = $root AND f.content_id = $content AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}}
                AND EXISTS (SELECT 1 FROM reader_page_manifest WHERE content_id = $content
                    AND page_revision = $pageRevision AND fingerprint = $manifest);
            """;
        if (command.ExecuteScalar() is not string volume ||
            ReadPageReview(command, content, book.Manifest.Fingerprint).Revision != revision) return null;

        command.CommandText = "DELETE FROM reader_page_review WHERE content_id = $content;";
        command.ExecuteNonQuery();
        command.Parameters.AddWithValue("$volume", volume);
        var index = command.Parameters.Add("$index", SqliteType.Integer);
        var chapter = command.Parameters.Add("$chapter", SqliteType.Text);
        var end = command.Parameters.Add("$end", SqliteType.Integer);
        var extras = command.Parameters.Add("$extras", SqliteType.Integer);
        var hidden = command.Parameters.Add("$hidden", SqliteType.Integer);
        command.CommandText = """
            INSERT INTO reader_page_review(content_id, manifest, page_index, volume, chapter, chapter_end, extras_end, hidden)
            VALUES ($content, $manifest, $index, $volume, $chapter, $end, $extras, $hidden);
            """;
        var ordered = marks.OrderBy(mark => mark.Index).ToArray();
        foreach (var mark in ordered)
        {
            index.Value = mark.Index;
            chapter.Value = (object?)mark.Chapter ?? DBNull.Value;
            end.Value = (object?)mark.ChapterEnd ?? DBNull.Value;
            extras.Value = (object?)mark.ExtrasEnd ?? DBNull.Value;
            hidden.Value = mark.Hidden;
            command.ExecuteNonQuery();
        }

        AddWorkKey(command, root);
        command.CommandText = """
            INSERT OR IGNORE INTO canonical_chapter(work_key, source, volume, label, kind)
            SELECT $work, '', volume, chapter, 'chapter' FROM reader_page_review WHERE content_id = $content AND chapter IS NOT NULL;
            """;
        command.ExecuteNonQuery();
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return ArchivePageReview.Create(book.Manifest.Fingerprint, ordered);
    }

    private static void MoveReviewedPageChaptersToVolume(SqliteCommand command)
    {
        command.CommandText = """
            UPDATE reader_page_review SET volume = $wholeVolume
            WHERE content_id = $content AND chapter IS NOT NULL AND volume <> $wholeVolume;
            """;
        if (command.ExecuteNonQuery() == 0) return;
        command.CommandText = """
            INSERT OR IGNORE INTO canonical_chapter(work_key, source, volume, label, kind)
            SELECT location.work_key, '', review.volume, review.chapter, 'chapter'
            FROM active_reader_page_review review JOIN chapter_location_work location USING(content_id)
            WHERE review.content_id = $content AND review.chapter IS NOT NULL;
            """;
        command.ExecuteNonQuery();
    }
}
