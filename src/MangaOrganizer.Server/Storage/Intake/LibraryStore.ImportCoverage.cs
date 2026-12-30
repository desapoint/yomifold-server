using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static string DraftCoverageColumns => """
        draft.volume, draft.chapters, draft.whole_volume
        """;

    private const string DraftCoverageJoin = """
        LEFT JOIN import_file_coverage draft ON draft.file_id = f.id AND draft.content_id = f.content_id
        """;

    private static FileCoverageState? DraftCoverage(SqliteDataReader rows, int column, Func<FileCoverageState> detected)
    {
        if (rows.IsDBNull(column)) return null;
        var volume = rows.GetString(column);
        var chapters = JsonSerializer.Deserialize<SeriesChapter[]>(rows.GetString(column + 1)) ?? [];
        var wholeVolume = rows.GetBoolean(column + 2);
        if (chapters.Length == 0 && !wholeVolume) return detected() with { Reviewed = true };
        return FileCoverage(volume.Length == 0 ? null : volume, null, false, null,
            chapters.Select(chapter => new[] { chapter.Volume ?? "", chapter.Chapter }).ToArray(),
            wholeVolume ? volume : null, null);
    }

    internal static bool StageArchiveCoverage(SqliteTransaction tx, string root, ArchiveImportReview review)
    {
        using var group = tx.Connection!.CreateCommand();
        group.Transaction = tx;
        group.Parameters.AddWithValue("$root", root);
        group.Parameters.AddWithValue("$content", review.ContentId);
        group.Parameters.AddWithValue("$file", review.FileId);
        group.CommandText = "SELECT 1 FROM import_file_coverage WHERE file_id=$file AND content_id=$content";
        if (group.ExecuteScalar() != null) return false;
        var target = review.Chapter;
        return StageImportCoverage(group, review.FileId, target.Volume,
            [new(target.Volume, target.Label, target.Edition, target.Id)], false);
    }

    private static bool StageImportCoverage(SqliteCommand group, string? fileId, string volume,
        IReadOnlyList<SeriesChapter> chapters, bool wholeVolume)
    {
        using var command = group.Connection!.CreateCommand();
        command.Transaction = group.Transaction;
        command.Parameters.AddWithValue("$root", group.Parameters["$root"].Value);
        command.Parameters.AddWithValue("$content", group.Parameters["$content"].Value);
        command.Parameters.AddWithValue("$file", (object?)fileId ?? DBNull.Value);
        command.Parameters.AddWithValue("$series", group.Parameters.Contains("$series") ? group.Parameters["$series"].Value : DBNull.Value);
        command.Parameters.AddWithValue("$volume", volume);
        command.Parameters.AddWithValue("$chapters", JsonSerializer.Serialize(chapters));
        command.Parameters.AddWithValue("$whole", wholeVolume);
        command.CommandText = """
            INSERT INTO import_file_coverage(file_id, content_id, volume, chapters, whole_volume)
            SELECT f.id, f.content_id, $volume, $chapters, $whole
            FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND f.content_id = $content AND folder.kind IN ('import', 'both')
                AND ($file IS NULL AND f.series_key = $series OR f.id = $file)
                AND NOT (
            """ + ConfirmedSeries + """
                )
            ON CONFLICT(file_id, content_id) DO UPDATE SET volume = excluded.volume, chapters = excluded.chapters,
                whole_volume = excluded.whole_volume;
            """;
        return command.ExecuteNonQuery() > 0;
    }

    private static void PublishImportDecisions(SqliteCommand group, string? onlyFile = null, bool reviewedOnly = false)
    {
        PublishImportCoverage(group, onlyFile, reviewedOnly);
        using var command = group.Connection!.CreateCommand();
        command.Transaction = group.Transaction;
        command.Parameters.AddWithValue("$root", group.Parameters["$root"].Value);
        command.Parameters.AddWithValue("$series", group.Parameters["$series"].Value);
        command.Parameters.AddWithValue("$onlyFile", (object?)onlyFile ?? DBNull.Value);
        command.CommandText = """
            SELECT f.id, f.content_id, draft.tags, draft.evidence
            FROM library_file f JOIN import_release_draft draft ON draft.file_id = f.id AND draft.content_id = f.content_id
            WHERE f.root_id = $root AND f.series_key = $series AND ($onlyFile IS NULL OR f.id = $onlyFile)
                AND
            """ + " " + ConfirmedSeries + ImportDecisionFileScope(group, command, reviewedOnly) + " ORDER BY f.id;";
        var pending = new List<(string File, string Content, ReleaseTags Tags, ReleaseObservation[]? Evidence)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                pending.Add((rows.GetString(0), rows.GetString(1), JsonSerializer.Deserialize<ReleaseTags>(rows.GetString(2))!,
                    ReadText(rows, 3) is { } evidence ? JsonSerializer.Deserialize<ReleaseObservation[]>(evidence) : null));
        if (pending.Count == 0) return;
        foreach (var edit in pending.DistinctBy(item => item.Content))
            WriteReleaseTags(group.Connection, group.Transaction!, edit.Content, edit.Tags, edit.Evidence);
        command.Parameters.AddWithValue("$files", JsonSerializer.Serialize(pending.Select(item => item.File)));
        command.CommandText = "DELETE FROM import_release_draft WHERE file_id IN (SELECT value FROM json_each($files));";
        command.ExecuteNonQuery();
    }

    private static string ImportDecisionFileScope(SqliteCommand group, SqliteCommand command, bool reviewedOnly)
    {
        if (!reviewedOnly) return "";
        command.Parameters.AddWithValue("$reviewFiles", group.Parameters["$reviewFiles"].Value);
        return " AND f.id IN (SELECT reviewed.id FROM (" + ReviewedFiles + ") reviewed)";
    }

    private static void PublishImportCoverage(SqliteCommand group, string? onlyFile, bool reviewedOnly)
    {
        using var command = group.Connection!.CreateCommand();
        command.Transaction = group.Transaction;
        command.Parameters.AddWithValue("$root", group.Parameters["$root"].Value);
        command.Parameters.AddWithValue("$series", group.Parameters["$series"].Value);
        command.Parameters.AddWithValue("$onlyFile", (object?)onlyFile ?? DBNull.Value);
        command.CommandText = """
            SELECT f.id, f.content_id, draft.volume, draft.chapters, draft.whole_volume
            FROM library_file f JOIN import_file_coverage draft ON draft.file_id = f.id AND draft.content_id = f.content_id
            WHERE f.root_id = $root AND f.series_key = $series AND ($onlyFile IS NULL OR f.id = $onlyFile)
                AND
            """ + " " + ConfirmedSeries + ImportDecisionFileScope(group, command, reviewedOnly) + " ORDER BY f.id;";
        var pending = new List<(string File, string Content, string Volume, SeriesChapter[] Chapters, bool Whole)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                pending.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2),
                    JsonSerializer.Deserialize<SeriesChapter[]>(rows.GetString(3)) ?? [], rows.GetBoolean(4)));
        if (pending.Count == 0) return;

        foreach (var edit in pending.DistinctBy(item => item.Content))
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$content", edit.Content);
            WriteCoverage(command, edit.Volume, edit.Chapters, edit.Whole);
        }

        command.Parameters.Clear();
        command.Parameters.AddWithValue("$files", JsonSerializer.Serialize(pending.Select(item => item.File)));
        command.CommandText = "DELETE FROM import_file_coverage WHERE file_id IN (SELECT value FROM json_each($files));";
        command.ExecuteNonQuery();
        RefreshCoversForCoverage(command.Connection!, command.Transaction!, pending.Select(item => item.Content));
    }
}
