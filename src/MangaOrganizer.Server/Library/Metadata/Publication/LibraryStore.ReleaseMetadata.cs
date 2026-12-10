using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ReleaseMetadata(string? Title, string? Summary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChapterTitleSource[]? TitleSources = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChapterTitleReview? TitleReview = null);
internal sealed record ReleaseMetadataChange(string? Title, string? Summary, ChapterTitleSelection? TitleSelection);

internal sealed partial class LibraryStore
{
    public ReleaseMetadata? ReadReleaseMetadata(Guid root, string series, string volume, string chapter, Guid owner, bool includeTitleReview)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (!BindReleaseMetadata(command, volume, chapter)) return null;
        var current = ReadReleaseMetadata(command);
        return includeTitleReview && chapter.Length > 0
            ? current with { TitleReview = ReadChapterTitleReview(command, root, owner, current) } : current;
    }

    public bool SaveReleaseMetadata(Guid root, string series, string volume, string chapter, Guid owner, ReleaseMetadataChange change)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction();
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (!BindReleaseMetadata(command, volume, chapter) || GroupHasActiveDeletion(command)) return false;
        var title = change.Title;
        string? source = null;
        if (change.TitleSelection is { } selection)
        {
            var current = ReadReleaseMetadata(command);
            var review = ReadChapterTitleReview(command, root, owner, current);
            if (review is null || selection.Revision != review.Revision || selection.Option < 0 || selection.Option >= review.Options.Length) return false;
            var chosen = review.Options[selection.Option];
            title = chosen.Title;
            source = JsonSerializer.Serialize(chosen.Sources);
        }

        command.Parameters.AddWithValue("$title", (object?)title ?? DBNull.Value);
        command.Parameters.AddWithValue("$summary", (object?)change.Summary ?? DBNull.Value);
        command.Parameters.AddWithValue("$titleSource", (object?)source ?? DBNull.Value);
        command.CommandText = title is null && change.Summary is null
            ? "DELETE FROM series_release_metadata WHERE series_id = $id AND volume = $volume AND chapter = $chapter;"
            : """
                INSERT INTO series_release_metadata(series_id, volume, chapter, title, summary, title_source)
                VALUES ($id, $volume, $chapter, $title, $summary, $titleSource)
                ON CONFLICT(series_id, volume, chapter) DO UPDATE SET title = excluded.title, summary = excluded.summary,
                    title_source = CASE WHEN excluded.title_source IS NOT NULL OR excluded.title IS NOT title
                        THEN excluded.title_source ELSE title_source END;
                """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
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

    private static ReleaseMetadata ReadReleaseMetadata(SqliteCommand command)
    {
        command.CommandText = """
            SELECT title, summary, title_source FROM series_release_metadata
            WHERE volume = $volume AND chapter = $chapter AND series_id = $id;
            """;
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(ReadText(rows, 0), ReadText(rows, 1),
            rows.IsDBNull(2) ? null : JsonSerializer.Deserialize<ChapterTitleSource[]>(rows.GetString(2))) : new(null, null);
    }
}
