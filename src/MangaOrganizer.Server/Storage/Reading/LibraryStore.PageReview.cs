using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ReviewedPage(int Index, string? Chapter = null, int? ChapterEnd = null, int? ExtrasEnd = null, bool Hidden = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SkippedStart = false);
internal sealed record ReviewedChapterPage(string Volume, string Chapter, int First, int? Last);
internal sealed record PageChapterNumber(int Index, string Label, bool AddStart = false);
internal sealed record PageChapterRename(string File, string Content, string Manifest, string Revision, PageChapterNumber[] Chapters);
internal sealed record PageChapterRenameResult(IReadOnlyDictionary<string, ArchivePageReview>? Reviews, string? Error = null);
internal sealed record ArchivePageReview(string Manifest, string Revision, ReviewedPage[] Marks)
{
    public ReaderPageVisibility? BuildVisibility(int count)
    {
        var exclusions = Marks.Where(mark => mark.Hidden || mark.ExtrasEnd.HasValue)
            .OrderBy(mark => mark.Index).Select(mark => new ReviewedPage(mark.Index, ExtrasEnd: mark.ExtrasEnd, Hidden: mark.Hidden)).ToArray();
        if (exclusions.Length == 0) return null;

        var ranges = new List<HiddenPageRange>();
        foreach (var mark in exclusions)
        {
            var last = Math.Min(mark.ExtrasEnd ?? mark.Index, count - 1);
            if (mark.Index > last) continue;
            if (ranges.Count > 0 && mark.Index <= ranges[^1].Last + 1)
                ranges[^1] = ranges[^1] with { Last = Math.Max(last, ranges[^1].Last) };
            else
                ranges.Add(new(mark.Index, last));
        }
        if (ranges.Count == 0) return null;
        return new(Manifest, Create(Manifest, exclusions).Revision, count,
            count - ranges.Sum(range => range.Last - range.First + 1), [.. ranges]);
    }

    internal static ArchivePageReview Create(string manifest, ReviewedPage[] marks) =>
        new(manifest, Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { manifest, marks }))), marks);
}

internal sealed partial class LibraryStore
{
    public ArchivePageReview ReadPageReview(string content, string manifest)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        return ReadPageReview(command, content, manifest);
    }

    private static ArchivePageReview ReadPageReview(SqliteCommand command, string content, string manifest, bool includeSkippedStart = true)
    {
        if (!command.Parameters.Contains("$content")) command.Parameters.AddWithValue("$content", content);
        if (!command.Parameters.Contains("$manifest")) command.Parameters.AddWithValue("$manifest", manifest);
        var skipped = includeSkippedStart ? "skipped_start" : "0";
        command.CommandText = $"""
            SELECT page_index, chapter, chapter_end, extras_end, hidden, {skipped} FROM reader_page_review
            WHERE content_id = $content AND manifest = $manifest ORDER BY page_index;
            """;
        var marks = new List<ReviewedPage>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            marks.Add(new(rows.GetInt32(0), ReadText(rows, 1), ReadInt(rows, 2), ReadInt(rows, 3), rows.GetBoolean(4), rows.GetBoolean(5)));
        return ArchivePageReview.Create(manifest, [.. marks]);
    }

    public IReadOnlyDictionary<string, ReviewedPage[]> ReadSeriesPageReviews(Guid root, string series) =>
        ReadSeriesPageReviewMarks(root, series).ToDictionary(entry => entry.Key, entry => entry.Value.Marks.ToArray(), StringComparer.Ordinal);

    public IReadOnlyDictionary<string, ArchivePageReview> ReadSeriesPageReviewSnapshots(Guid root, string series) =>
        ReadSeriesPageReviewMarks(root, series).ToDictionary(entry => entry.Key,
            entry => ArchivePageReview.Create(entry.Value.Manifest, [.. entry.Value.Marks]), StringComparer.Ordinal);

    private Dictionary<string, (string Manifest, List<ReviewedPage> Marks)> ReadSeriesPageReviewMarks(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        command.CommandText = $$"""
            SELECT content_id, page_index, chapter, chapter_end, extras_end, hidden, manifest, skipped_start
            FROM active_reader_page_review review
            WHERE EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.content_id = review.content_id
                AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}})
            ORDER BY content_id, page_index;
            """;
        var marks = new Dictionary<string, (string Manifest, List<ReviewedPage> Marks)>(StringComparer.Ordinal);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var content = rows.GetString(0);
            if (!marks.TryGetValue(content, out var review)) marks.Add(content, review = (rows.GetString(6), []));
            review.Marks.Add(new(rows.GetInt32(1), ReadText(rows, 2), ReadInt(rows, 3), ReadInt(rows, 4), rows.GetBoolean(5), rows.GetBoolean(7)));
        }
        return marks;
    }

    public PageChapterRenameResult RenameReviewedChapters(Guid root, string series, PageChapterRename[] changes)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (GroupHasActiveDeletion(command)) return new(null);
        AddWorkKey(command, root);
        var file = command.Parameters.Add("$file", SqliteType.Text);
        var content = command.Parameters.Add("$content", SqliteType.Text);
        var manifest = command.Parameters.Add("$manifest", SqliteType.Text);
        var addStart = command.Parameters.Add("$addStart", SqliteType.Integer);
        command.Parameters.AddWithValue("$pageRevision", BookReader.PageRevision);
        var readCount = $$"""
            SELECT json_array_length(manifest.pages) FROM library_file_numbered f
            JOIN reader_page_manifest manifest ON manifest.content_id = f.content_id AND manifest.page_revision = $pageRevision
                AND manifest.fingerprint = $manifest
            WHERE f.id = $file AND f.root_id = $root AND f.content_id = $content AND {{GroupSeriesKeys}}{{LibraryVisibility}}
                AND (NOT $addStart OR (f.chapter_hint IS NULL AND (f.volume_hint = '1' OR (
                        f.volume_hint IS NULL AND EXISTS(SELECT 1 FROM content_chapter chapter WHERE chapter.content_id = f.content_id AND chapter.volume = '1')
                        AND NOT EXISTS(SELECT 1 FROM content_chapter chapter WHERE chapter.content_id = f.content_id AND chapter.volume <> '1')))
                    AND NOT EXISTS(SELECT 1 FROM reader_chapter_starts starts, json_each(starts.starts) start
                        WHERE starts.content_id = f.content_id AND starts.manifest = $manifest)));
            """;
        var reviewed = new Dictionary<string, (ArchivePageReview Review, ReviewedPage[] Updates, int PhysicalCount)>(StringComparer.Ordinal);

        foreach (var change in changes)
        {
            file.Value = change.File;
            content.Value = change.Content;
            manifest.Value = change.Manifest;
            var starting = change.Chapters.SingleOrDefault(chapter => chapter.AddStart);
            addStart.Value = starting is not null;
            command.CommandText = readCount;
            if (command.ExecuteScalar() is not long count) return new(null);
            var review = ReadPageReview(command, change.Content, change.Manifest);
            if (review.Revision != change.Revision) return new(null);
            if (starting is not null && (starting.Index != 0 || count == 0 || review.Marks.Any(mark =>
                mark.Chapter is not null || mark.Index == 0 && (mark.Hidden || mark.ExtrasEnd is not null || mark.SkippedStart)))) return new(null);
            var labels = change.Chapters.ToDictionary(chapter => chapter.Index, chapter => chapter.Label);
            if (change.Chapters.Where(chapter => !chapter.AddStart).Select(chapter => chapter.Index)
                .Except(review.Marks.Where(mark => mark.Chapter is not null).Select(mark => mark.Index)).Any())
                return new(null);
            var existing = starting is not null && !review.Marks.Any(mark => mark.Index == 0) ? [new ReviewedPage(0), .. review.Marks] : review.Marks;
            var marks = existing.Select(mark => labels.TryGetValue(mark.Index, out var label) ? mark with { Chapter = label } : mark).ToArray();
            if (marks.Where(mark => mark.Chapter is not null).GroupBy(mark => mark.Chapter).Any(group => group.Count() > 1))
                return new(null, "Use each chapter number once in this file.");
            PreserveRenumberedChapterEndings(command, marks);
            var updates = marks.Where((mark, index) => mark != existing[index]).ToArray();
            reviewed.Add(change.Content, (ArchivePageReview.Create(change.Manifest, marks), updates, checked((int)count)));
        }

        var page = command.Parameters.Add("$page", SqliteType.Integer);
        var labelValue = command.Parameters.Add("$chapter", SqliteType.Text);
        var ending = command.Parameters.Add("$end", SqliteType.Integer);
        foreach (var change in changes)
        {
            var (review, updates, physicalCount) = reviewed[change.Content];
            content.Value = change.Content;
            manifest.Value = change.Manifest;
            command.CommandText = """
                INSERT INTO reader_page_review(content_id, manifest, page_index, volume, chapter, chapter_end, hidden)
                VALUES ($content, $manifest, $page, '1', $chapter, $end, 0)
                ON CONFLICT(content_id, page_index) DO UPDATE SET chapter = excluded.chapter, chapter_end = excluded.chapter_end;
                """;
            foreach (var chapter in updates)
            {
                page.Value = chapter.Index;
                labelValue.Value = chapter.Chapter!;
                ending.Value = (object?)chapter.ChapterEnd ?? DBNull.Value;
                command.ExecuteNonQuery();
            }
            WritePageReviewProjection(database, transaction, change.Content, physicalCount, review);
            command.CommandText = RecordReviewedChapterLabels;
            command.ExecuteNonQuery();
            MarkSimpleChapterMappingDirty(command);
        }
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return new(reviewed.ToDictionary(entry => entry.Key, entry => entry.Value.Review, StringComparer.Ordinal));
    }

    private static void PreserveRenumberedChapterEndings(SqliteCommand command, ReviewedPage[] marks)
    {
        command.CommandText = """
            SELECT page_index, last_page FROM active_reader_review_chapters
            WHERE content_id = $content AND manifest = $manifest AND last_page IS NOT NULL;
            """;
        var previousEnds = new Dictionary<int, int>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) previousEnds.Add(rows.GetInt32(0), rows.GetInt32(1));

        // Keep page ranges whose original ending was inferred from the next chapter number.
        // A rename can make the two labels nonconsecutive even though their pages stay the same.
        decimal? next = null;
        for (var index = marks.Length - 1; index >= 0; index--)
        {
            var mark = marks[index];
            if (mark.Chapter is null) continue;
            var number = decimal.Parse(mark.Chapter, CultureInfo.InvariantCulture);
            if (mark.ChapterEnd is null && next != number + 1 && previousEnds.TryGetValue(mark.Index, out var last))
                marks[index] = mark with { ChapterEnd = last };
            next = number;
        }
    }

    private const string RecordReviewedChapterLabels = """
        INSERT OR IGNORE INTO canonical_chapter(work_key, source, volume, label, kind)
        SELECT $work, '', volume, chapter, 'chapter' FROM reader_page_review WHERE content_id = $content AND chapter IS NOT NULL;
        """;

    public ReviewedChapterPage[] ReadReviewedChapterPages(string content, string manifest, out bool skippedStart)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT volume, chapter, page_index, last_page FROM active_reader_review_chapters
            WHERE content_id = $content AND manifest = $manifest
            UNION ALL SELECT volume, NULL, 0, NULL FROM active_reader_page_review
            WHERE content_id = $content AND manifest = $manifest AND skipped_start ORDER BY page_index;
            """;
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$manifest", manifest);
        var result = new List<ReviewedChapterPage>();
        skippedStart = false;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (rows.IsDBNull(1)) skippedStart = true;
            else result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2), ReadInt(rows, 3)));
        }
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
        var skipped = command.Parameters.Add("$skipped", SqliteType.Integer);
        command.CommandText = """
            INSERT INTO reader_page_review(content_id, manifest, page_index, volume, chapter, chapter_end, extras_end, hidden, skipped_start)
            VALUES ($content, $manifest, $index, $volume, $chapter, $end, $extras, $hidden, $skipped);
            """;
        var ordered = marks.OrderBy(mark => mark.Index).ToArray();
        foreach (var mark in ordered)
        {
            index.Value = mark.Index;
            chapter.Value = (object?)mark.Chapter ?? DBNull.Value;
            end.Value = (object?)mark.ChapterEnd ?? DBNull.Value;
            extras.Value = (object?)mark.ExtrasEnd ?? DBNull.Value;
            hidden.Value = mark.Hidden;
            skipped.Value = mark.SkippedStart;
            command.ExecuteNonQuery();
        }

        AddWorkKey(command, root);
        command.CommandText = RecordReviewedChapterLabels;
        command.ExecuteNonQuery();
        var review = ArchivePageReview.Create(book.Manifest.Fingerprint, ordered);
        WritePageReviewProjection(database, transaction, content, book.Pages.Count, review);
        MarkSimpleChapterMappingDirty(command);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return review;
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
