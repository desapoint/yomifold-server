using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal readonly record struct HiddenPageRange(int First, int Last);

internal sealed record ReaderPageVisibility(string Manifest, string Revision, int PhysicalCount, int VisibleCount, HiddenPageRange[] Hidden)
{
    public int Count(int first, int count) => first == 0 && count == PhysicalCount ? VisibleCount : count -
        Hidden.Sum(range => Math.Max(0, Math.Min(range.Last, first + count - 1) - Math.Max(range.First, first) + 1));

    public int? PhysicalPage(int first, int count, int index)
    {
        var page = first + (long)index;
        var end = first + count;
        foreach (var range in Hidden)
        {
            var start = Math.Max(first, range.First);
            if (page < start || start >= end) break;
            page += Math.Max(0, range.Last - start + 1);
        }
        return page < end ? (int)page : null;
    }

    public int[] VisiblePages(int first, int count)
    {
        var visible = new int[Count(first, count)];
        var index = 0;
        var page = first;
        var end = first + count;
        foreach (var range in Hidden)
        {
            for (; page < Math.Min(range.First, end); page++) visible[index++] = page;
            page = Math.Max(page, range.Last + 1);
        }
        for (; page < end; page++) visible[index++] = page;
        return visible;
    }
}

internal sealed partial class LibraryStore
{
    private static string ReaderExcludedPageCount(string content, string first, string last) => $"""
        COALESCE((SELECT SUM(MIN(hidden.last_page, {last}) - MAX(hidden.first_page, {first}) + 1)
            FROM reader_review_hidden_range hidden
            WHERE hidden.content_id = {content} AND hidden.first_page <= {last} AND hidden.last_page >= {first}), 0)
        """;

    private static string ReaderDisplayPageIndex(string content, string index, string projection) => $"""
        CASE WHEN {projection}.visibility_revision IS NULL THEN {index} ELSE MIN({projection}.visible_count - 1,
            {index} - {ReaderExcludedPageCount(content, "0", $"({index}) - 1")}) END
        """;

    internal static void BackfillPageReviewProjections(SqliteConnection database, SqliteTransaction transaction)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT manifest.content_id, manifest.fingerprint, json_array_length(manifest.pages)
            FROM reader_page_manifest manifest WHERE manifest.page_revision = $pageRevision AND manifest.pages IS NOT NULL
                AND EXISTS (SELECT 1 FROM reader_page_review mark WHERE mark.content_id = manifest.content_id
                    AND mark.manifest = manifest.fingerprint);
            """;
        command.Parameters.AddWithValue("$pageRevision", BookReader.PageRevision);
        var sources = new List<(string Content, string Manifest, int Count)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) sources.Add((rows.GetString(0), rows.GetString(1), rows.GetInt32(2)));
        foreach (var (content, manifest, count) in sources)
        {
            command.Parameters.Clear();
            var review = ReadPageReview(command, content, manifest, includeSkippedStart: false);
            WritePageReviewProjection(database, transaction, content, count, review);
        }
    }

    private static void WritePageReviewProjection(SqliteConnection database, SqliteTransaction transaction,
        string content, int count, ArchivePageReview review)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$content", content);
        command.CommandText = "DELETE FROM reader_review_projection WHERE content_id = $content;";
        command.ExecuteNonQuery();
        if (review.Marks.Length == 0) return;

        var visibility = review.BuildVisibility(count);
        command.CommandText = """
            INSERT INTO reader_review_projection(content_id, manifest, visibility_revision, physical_count, visible_count)
            VALUES ($content, $manifest, $revision, $physical, $visible);
            """;
        command.Parameters.AddWithValue("$manifest", review.Manifest);
        command.Parameters.AddWithValue("$revision", visibility is null ? DBNull.Value : visibility.Revision);
        command.Parameters.AddWithValue("$physical", count);
        command.Parameters.AddWithValue("$visible", visibility?.VisibleCount ?? count);
        command.ExecuteNonQuery();

        if (visibility is not null)
        {
            command.CommandText = """
                INSERT INTO reader_review_hidden_range(content_id, first_page, last_page) VALUES ($content, $first, $last);
                """;
            var first = command.Parameters.Add("$first", SqliteType.Integer);
            var last = command.Parameters.Add("$last", SqliteType.Integer);
            foreach (var range in visibility.Hidden)
            {
                first.Value = range.First;
                last.Value = range.Last;
                command.ExecuteNonQuery();
            }
        }

        command.CommandText = $$"""
            INSERT INTO reader_review_chapter_count(content_id, page_index, last_page, visible_count)
            SELECT mark.content_id, mark.page_index, mark.last_page, CASE WHEN mark.last_page IS NOT NULL
                THEN mark.last_page - mark.page_index + 1 - {{ReaderExcludedPageCount("mark.content_id", "mark.page_index", "mark.last_page")}} END
            FROM reader_review_chapter_ranges mark WHERE mark.content_id = $content AND mark.manifest = $manifest;
            """;
        command.ExecuteNonQuery();
    }

    public ReaderPageVisibility? ReadCurrentPageVisibility(string content)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$policy", BookReader.PageRevision);
        command.CommandText = """
            SELECT saved.manifest, saved.visibility_revision, saved.physical_count, saved.visible_count,
                hidden.first_page, hidden.last_page
            FROM reader_review_projection saved JOIN reader_page_manifest manifest
                ON manifest.content_id = saved.content_id AND manifest.fingerprint = saved.manifest
            JOIN reader_review_hidden_range hidden ON hidden.content_id = saved.content_id
            WHERE saved.content_id = $content AND manifest.page_revision = $policy AND saved.visibility_revision IS NOT NULL
            ORDER BY hidden.first_page;
            """;
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var manifest = rows.GetString(0);
        var revision = rows.GetString(1);
        var physical = rows.GetInt32(2);
        var visible = rows.GetInt32(3);
        var ranges = new List<HiddenPageRange>();
        do ranges.Add(new(rows.GetInt32(4), rows.GetInt32(5))); while (rows.Read());
        return new(manifest, revision, physical, visible, [.. ranges]);
    }
}
