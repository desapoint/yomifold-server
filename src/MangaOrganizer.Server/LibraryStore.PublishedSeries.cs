using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    // A scanned group represents one work only when its confirmed links agree.
    private const string SharedSeriesId = """
        CASE WHEN COUNT(DISTINCT linked.id) = 1 THEN MIN(linked.id) END
        """;

    private const string GroupSeriesKeys = "f.series_key IN (SELECT value FROM json_each($seriesKeys))";
    private const string GroupWorkKeys = "SELECT value FROM json_each($workKeys)";

    private static void BindSeriesGroup(SqliteCommand command, string seriesKey, bool published)
    {
        var group = new List<string>();
        command.Parameters.AddWithValue("$series", seriesKey);
        if (published)
        {
            var confirmedLinks = """
                    JOIN content_metadata cm ON cm.content_id = f.content_id
                    JOIN series_metadata linked ON linked.id = cm.metadata_id AND
                """ + " " + LinkedSeriesScope("f", "linked") + " AND " + ReviewedLocation("f", "cm");
            // Start with the resolved work and then each peer key. Grouping or sorting by f.series_key
            // otherwise lets SQLite lead both joins with every file in the root on a cold catalog.
            command.CommandText = $$"""
                WITH current_work AS (
                    SELECT {{SharedSeriesId}} AS metadata_id
                    FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
                    {{confirmedLinks}}
                    WHERE f.root_id = $root AND f.series_key = $series AND folder.kind IN ('library', 'both')
                ), peers AS (
                    SELECT DISTINCT f.series_key FROM current_work w
                    CROSS JOIN content_metadata c INDEXED BY content_metadata_series ON c.metadata_id = w.metadata_id
                    CROSS JOIN library_file f INDEXED BY library_file_content ON f.content_id = c.content_id AND f.root_id = $root
                )
                SELECT f.series_key FROM peers p
                CROSS JOIN library_file f INDEXED BY library_file_series_lookup ON f.root_id = $root AND f.series_key = p.series_key
                {{confirmedLinks}}
                GROUP BY f.series_key HAVING {{SharedSeriesId}} = (SELECT metadata_id FROM current_work)
                ORDER BY f.series_key;
                """;
            using var rows = command.ExecuteReader();
            while (rows.Read()) group.Add(rows.GetString(0));
        }

        if (group.Count == 0) group.Add(seriesKey);
        command.Parameters["$series"].Value = group[0];
        command.Parameters.AddWithValue("$seriesKeys", JsonSerializer.Serialize(group));
    }

    private static string[] ReadSeriesGroup(SqliteCommand command) =>
        JsonSerializer.Deserialize<string[]>((string)command.Parameters["$seriesKeys"].Value!)!;
}
