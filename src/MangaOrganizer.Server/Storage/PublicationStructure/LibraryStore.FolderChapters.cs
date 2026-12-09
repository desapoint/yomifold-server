using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static void StageFolderChapters(SqliteConnection database, SqliteTransaction transaction, Guid root)
    {
        database.CreateFunction<string, string>("folder_series_key", title => SeriesSuggestions.Key("", title), isDeterministic: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        database.CreateFunction<string, string>("normalize_folder_title", SeriesSuggestions.Normalize, isDeterministic: true);
        database.CreateFunction<string, bool>("dated_release_context", SeriesSuggestions.HasDatedReleaseContext, isDeterministic: true);
        command.CommandText = """
            CREATE INDEX temp.scan_file_folder_stem ON scan_file(directory, folder_stem);
            CREATE TEMP TABLE scan_folder_chapters AS
            SELECT directory, folder_stem, MIN(folder_title) AS title,
                COALESCE(MIN(series_key) FILTER (WHERE bare_chapter IS NULL),
                    MIN(creator_series_key) FILTER (WHERE chapter_hint = bare_chapter),
                    folder_series_key(MIN(folder_title))) AS series_key
            FROM scan_file
            WHERE folder_stem IS NOT NULL AND volume_hint IS NULL
            GROUP BY directory, folder_stem
            HAVING COUNT(DISTINCT COALESCE(chapter_hint, bare_chapter))
                + (COUNT(*) FILTER (WHERE chapter_hint IS NULL AND bare_chapter IS NULL) > 0) >= 2
                AND COUNT(bare_chapter) > 0
                AND (COUNT(*) FILTER (WHERE directory <> '' OR chapter_hint IS NOT NULL
                    OR bare_chapter IS NULL OR creator_series_key IS NOT NULL) > 0
                    OR COUNT(DISTINCT bare_chapter) FILTER (WHERE dated_release_context(relative_path)) >= 2);
            CREATE INDEX temp.scan_folder_chapters_stem ON scan_folder_chapters(directory, folder_stem);
            -- Unnumbered siblings stay unnumbered, even when chapter 1 is
            -- absent. A confirmed first-chapter edit is a separate operation.
            UPDATE scan_file AS f SET series_key = g.series_key, series_title = g.title,
                chapter_hint = COALESCE(f.chapter_hint, f.bare_chapter)
            FROM scan_folder_chapters g
            JOIN scan_file sibling USING(directory, folder_stem)
            WHERE f.relative_path = sibling.relative_path AND f.volume_hint IS NULL;

            -- Expand the same-folder grouping to creator variants without assigning additional chapters.
            CREATE TEMP TABLE scan_folder_titles AS
            SELECT relative_path, directory, folder_title, normalize_folder_title(folder_title) AS title_key,
                series_key, chapter_hint, bare_chapter, creator_series_key
            FROM scan_file WHERE folder_title IS NOT NULL AND volume_hint IS NULL;
            CREATE INDEX temp.scan_folder_titles_key ON scan_folder_titles(directory, title_key);
            WITH candidates AS (
                SELECT directory, title_key, MIN(folder_title) AS title,
                    COALESCE(MIN(series_key) FILTER (WHERE bare_chapter IS NULL),
                        MIN(creator_series_key) FILTER (WHERE chapter_hint = bare_chapter),
                        folder_series_key(MIN(folder_title))) AS series_key
                FROM scan_folder_titles
                GROUP BY directory, title_key
                HAVING COUNT(DISTINCT series_key) > 1 AND COUNT(bare_chapter) > 0
                    AND COUNT(DISTINCT COALESCE(chapter_hint, bare_chapter))
                        + (COUNT(*) FILTER (WHERE chapter_hint IS NULL AND bare_chapter IS NULL) > 0) >= 2
                    AND COUNT(*) FILTER (WHERE directory <> '' OR chapter_hint IS NOT NULL
                        OR bare_chapter IS NULL OR creator_series_key IS NOT NULL) > 0
            )
            UPDATE scan_file AS f SET series_key = g.series_key, series_title = g.title
            FROM candidates g JOIN scan_folder_titles sibling USING(directory, title_key)
            WHERE f.relative_path = sibling.relative_path AND f.series_key <> g.series_key
                AND NOT EXISTS (
                    SELECT 1 FROM scan_folder_titles peer JOIN library_file previous
                        ON previous.root_id = $root AND previous.relative_path = peer.relative_path
                    WHERE peer.directory = g.directory AND peer.title_key = g.title_key
                        AND previous.series_key <> g.series_key AND (
                            EXISTS (SELECT 1 FROM content_metadata cm WHERE cm.content_id = previous.content_id)
                            OR EXISTS (SELECT 1 FROM series_metadata_binding binding WHERE binding.root_id = $root
                                AND binding.series_key = previous.series_key)
                            OR EXISTS (SELECT 1 FROM file_association_review review WHERE review.file_id = previous.id
                                AND review.content_id = previous.content_id)
                        )
                );
            """;
        command.ExecuteNonQuery();
    }
}
