using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private const int TitleReleaseLimit = 32;
    private const int TitleOptionLimit = 32;
    private const int TitleSourcesPerOption = 8;

    private static string? ResolveReleaseChapter(SqliteCommand command, Guid root, Guid owner, string chapter)
    {
        if (chapter.Length == 0) return null;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        command.CommandText = "WITH " + ChapterStateQueries + " SELECT canonical_id FROM chapter_tuples WHERE volume = $volume AND label = $chapter;";
        return command.ExecuteScalar() as string;
    }

    private static ChapterTitleReview ReadChapterTitleReview(SqliteCommand command, string canonical, ReleaseMetadata metadata)
    {
        command.Parameters.AddWithValue("$titleChapter", canonical);
        command.Parameters.AddWithValue("$limit", TitleReleaseLimit + 1);
        command.CommandText = ChapterCatalog(published: true) + $$"""
            , covered AS (
                SELECT content_id, volume, chapter FROM coverage
                UNION SELECT content_id, volume, label FROM edition_assets WHERE canonical_id = $titleChapter
            ), sources AS (
                SELECT f.id, f.relative_path, f.series_title, tag.language, f.content_id,
                    NOT EXISTS (SELECT 1 FROM volume_archives volume WHERE volume.content_id = asset.content_id)
                        AND NOT EXISTS (SELECT 1 FROM covered other WHERE other.content_id = asset.content_id
                            AND (other.volume <> asset.volume OR other.chapter <> asset.chapter)) AS standalone,
                    EXISTS (SELECT 1 FROM coverage other WHERE other.content_id = asset.content_id AND other.volume <> asset.volume)
                        OR EXISTS (SELECT 1 FROM edition_assets other WHERE other.content_id = asset.content_id
                            AND other.volume <> asset.volume) AS multiple_volumes
                FROM matching_assets asset
                JOIN covered USING (content_id, volume, chapter)
                JOIN library_file f ON f.content_id = asset.content_id AND f.root_id = $root
                LEFT JOIN release_tag tag ON tag.content_id = f.content_id
                WHERE asset.volume = $volume AND asset.chapter = $chapter
                    AND {{GroupSeriesKeys}}{{SeriesVisibility(true)}}
                ORDER BY f.relative_path, f.id LIMIT $limit
            )
            SELECT relative_path, series_title, language, content_id, id, standalone, multiple_volumes
            FROM sources ORDER BY relative_path, id;
            """;
        var files = new List<(string Path, string? SeriesTitle, string? Language, string Content, string Id,
            bool Standalone, bool MultipleVolumes)>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
                files.Add((rows.GetString(0), ReadText(rows, 1), ReadText(rows, 2), rows.GetString(3), rows.GetString(4),
                    rows.GetBoolean(5), rows.GetBoolean(6)));
        }

        using var extraction = command.Connection!.CreateCommand();
        extraction.Transaction = command.Transaction;
        var content = extraction.Parameters.Add("$content", SqliteType.Text);
        extraction.Parameters.AddWithValue("$extractor", ArchiveStructureExtractor.Revision);
        extraction.Parameters.AddWithValue("$page", BookReader.PageRevision);
        var archives = new Dictionary<string, ArchiveExtractionEvidence?>(StringComparer.Ordinal);
        var observations = new List<(string Title, ChapterTitleSource Source)>();
        var volume = (string)command.Parameters["$volume"].Value!;
        var chapter = (string)command.Parameters["$chapter"].Value!;
        foreach (var file in files.Take(TitleReleaseLimit))
        {
            if (!archives.TryGetValue(file.Content, out var archive))
            {
                content.Value = file.Content;
                archive = ReadBoundArchiveExtraction(extraction)?.Evidence;
                archives.Add(file.Content, archive);
            }
            ChapterTitleEvidence.AddObservations(observations, file.Path, file.SeriesTitle, file.Language, volume, chapter,
                file.Standalone, file.MultipleVolumes, archive);
        }

        var options = observations.GroupBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .OrderBy(title => title.Key, StringComparer.OrdinalIgnoreCase).Take(TitleOptionLimit + 1)
            .Select(title => new ChapterTitleOption(title.Key, title.Select(item => item.Source)
                .DistinctBy(source => (source.Kind, source.ReleasePath, source.Language)).Take(TitleSourcesPerOption).ToArray())).ToArray();
        var incomplete = files.Count > TitleReleaseLimit || options.Length > TitleOptionLimit;
        var displayed = options.Take(TitleOptionLimit).ToArray();
        var revision = LegacyEvidenceRevision(JsonSerializer.Serialize(new
        {
            Root = command.Parameters["$root"].Value, Work = command.Parameters["$id"].Value, volume, chapter, canonical, metadata,
            Files = files.Select(file => new { file.Id, file.Path, file.Content, file.Standalone, file.MultipleVolumes }),
            Options = displayed, incomplete,
        }));
        return new(revision, displayed, incomplete);
    }
}
