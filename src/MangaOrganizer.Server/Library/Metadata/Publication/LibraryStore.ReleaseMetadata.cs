using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ReleaseMetadata(string? Title, string? Summary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChapterTitleSource[]? TitleSources = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChapterTitleReview? TitleReview = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ChapterId = null);
internal sealed record ReleaseMetadataFieldEdit(string? Value, string? Expected);
internal sealed record ReleaseMetadataEdits(string? ChapterId, ReleaseMetadataFieldEdit? Title, ReleaseMetadataFieldEdit? Summary);
internal sealed record ReleaseMetadataChange(string? Title, string? Summary, ChapterTitleSelection? TitleSelection, ReleaseMetadataEdits? Edits);

internal sealed partial class LibraryStore
{
    public ReleaseMetadata? ReadReleaseMetadata(Guid root, string series, string volume, string chapter, Guid owner, bool includeTitleReview)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (!BindReleaseMetadata(command, volume, chapter)) return null;
        var chapterId = ResolveReleaseChapter(command, root, owner, chapter);
        var current = ReadReleaseMetadata(command, chapterId, ReadTupleReleaseMetadata(command));
        return includeTitleReview && chapterId is not null
            ? current with { ChapterId = chapterId, TitleReview = ReadChapterTitleReview(command, chapterId, current) } : current;
    }

    public bool SaveReleaseMetadata(Guid root, string series, string volume, string chapter, Guid owner, ReleaseMetadataChange change)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction();
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (!BindReleaseMetadata(command, volume, chapter) || GroupHasActiveDeletion(command)) return false;
        var chapterId = ResolveReleaseChapter(command, root, owner, chapter);
        var legacy = ReadTupleReleaseMetadata(command);
        var current = ReadReleaseMetadata(command, chapterId, legacy);
        var edits = change.Edits;
        if (edits is not null && (edits.ChapterId != chapterId ||
            edits.Title is { } titleEdit && titleEdit.Expected != current.Title ||
            edits.Summary is { } summaryEdit && summaryEdit.Expected != current.Summary)) return false;

        var writeTitle = edits is null || edits.Title is not null || change.TitleSelection is not null;
        var writeSummary = edits is null || edits.Summary is not null;
        var title = edits is null ? change.Title : edits.Title?.Value;
        var summary = edits is null ? change.Summary : edits.Summary is { } summaryChange ? summaryChange.Value : legacy.Summary;
        string? source = null;
        if (change.TitleSelection is { } selection)
        {
            if (chapterId is null) return false;
            var review = ReadChapterTitleReview(command, chapterId, current);
            if (selection.Revision != review.Revision || selection.Option < 0 || selection.Option >= review.Options.Length) return false;
            var chosen = review.Options[selection.Option];
            title = chosen.Title;
            source = JsonSerializer.Serialize(chosen.Sources);
        }

        if (chapterId is not null && writeTitle && (source is not null || title != current.Title))
        {
            command.Parameters.AddWithValue("$chapterTitle", (object?)title ?? DBNull.Value);
            command.Parameters.AddWithValue("$chapterTitleSource", (object?)source ?? DBNull.Value);
            command.CommandText = """
                INSERT INTO canonical_chapter_title(chapter_id, title, title_source) VALUES ($resolvedChapter, $chapterTitle, $chapterTitleSource)
                ON CONFLICT(chapter_id) DO UPDATE SET title = excluded.title, title_source = excluded.title_source;
                """;
            command.ExecuteNonQuery();
        }

        if (writeSummary || chapterId is null && writeTitle)
        {
            var tupleTitle = chapterId is null && writeTitle ? title : legacy.Title;
            WriteTupleReleaseMetadata(command, tupleTitle, summary, tupleTitle == legacy.Title ? legacy.Source : null);
        }

        transaction.Commit();
        return true;
    }

    private static void WriteTupleReleaseMetadata(SqliteCommand command, string? title, string? summary, string? source)
    {
        command.Parameters.AddWithValue("$title", (object?)title ?? DBNull.Value);
        command.Parameters.AddWithValue("$summary", (object?)summary ?? DBNull.Value);
        command.Parameters.AddWithValue("$titleSource", (object?)source ?? DBNull.Value);
        command.CommandText = title is null && summary is null
            ? "DELETE FROM series_release_metadata WHERE series_id = $id AND volume = $volume AND chapter = $chapter;"
            : """
                INSERT INTO series_release_metadata(series_id, volume, chapter, title, summary, title_source)
                VALUES ($id, $volume, $chapter, $title, $summary, $titleSource)
                ON CONFLICT(series_id, volume, chapter) DO UPDATE SET title = excluded.title, summary = excluded.summary,
                    title_source = excluded.title_source;
                """;
        command.ExecuteNonQuery();
    }

    private static bool BindReleaseMetadata(SqliteCommand command, string volume, string chapter)
    {
        if (!GroupExists(command, published: true)) return false;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (command.ExecuteScalar() is not string id) return false;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$volume", volume);
        command.Parameters.AddWithValue("$chapter", chapter);
        return true;
    }

    private static (string? Title, string? Summary, string? Source) ReadTupleReleaseMetadata(SqliteCommand command)
    {
        command.CommandText = """
            SELECT title, summary, title_source FROM series_release_metadata
            WHERE volume = $volume AND chapter = $chapter AND series_id = $id;
            """;
        using var rows = command.ExecuteReader();
        return rows.Read() ? (ReadText(rows, 0), ReadText(rows, 1), ReadText(rows, 2)) : default;
    }

    private static ReleaseMetadata ReadReleaseMetadata(SqliteCommand command, string? chapterId,
        (string? Title, string? Summary, string? Source) legacy)
    {
        // Only old manual titles can safely be displayed through the tuple fallback.
        var fallback = new ReleaseMetadata(legacy.Source is null ? legacy.Title : null, legacy.Summary);
        if (chapterId is null) return fallback;
        command.Parameters.AddWithValue("$resolvedChapter", chapterId);
        command.CommandText = "SELECT title, title_source FROM canonical_chapter_title WHERE chapter_id = $resolvedChapter;";
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(ReadText(rows, 0), legacy.Summary,
            rows.IsDBNull(1) ? null : JsonSerializer.Deserialize<ChapterTitleSource[]>(rows.GetString(1))) : fallback;
    }
}
