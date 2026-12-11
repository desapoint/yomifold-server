using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record IntakeNumberingEdit(string FileId, string Revision, string? Volume, string? Chapter = null,
    SeriesChapter[]? Chapters = null);
internal sealed record IntakeNumberingRow(string FileId, string Path, string Revision, string? Volume, string? Chapter, bool Inferred);

internal sealed partial class LibraryStore
{
    private static IntakeNumberingRow[] ReadIntakeNumbering(SqliteConnection database, SqliteTransaction transaction, Guid root,
        string title, string[] fileIds)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$files", JsonSerializer.Serialize(fileIds));
        command.CommandText = $$"""
            SELECT f.id, f.relative_path, f.content_id, f.volume_hint, f.chapter_hint, {{FinishedOneShot}},
                {{InferredFileVolume}}, {{AssignedFileChapters}}, c.manual_volume, {{InferredFileChapters}}, {{DraftCoverageColumns}}
            FROM library_file_numbered f JOIN library_content c ON c.id = f.content_id
            {{DraftCoverageJoin}}
            WHERE f.root_id = $root AND f.id IN (SELECT value FROM json_each($files))
            ORDER BY f.relative_path, f.id;
            """;

        var recorded = new HashSet<string>(StringComparer.Ordinal);
        var unassigned = new List<(IntakeNumberingRow Row, string ContentId, bool ExactTitle)>();
        var assignedContent = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                var coverage = DraftCoverage(rows, 10, () => FileCoverage(ReadText(rows, 3), ReadText(rows, 4),
                    rows.GetBoolean(5), ReadText(rows, 6), [], null, ReadText(rows, 9))) ?? FileCoverage(ReadText(rows, 3), ReadText(rows, 4), rows.GetBoolean(5), ReadText(rows, 6),
                    JsonSerializer.Deserialize<string[][]>(rows.GetString(7)) ?? [], ReadText(rows, 8), ReadText(rows, 9));
                if (coverage.Volume is not null || coverage.Chapters.Length > 0 || coverage.MultipleVolumes)
                {
                    assignedContent.Add(rows.GetString(2));
                    if (coverage.Volume is null && !coverage.MultipleVolumes) recorded.UnionWith(coverage.Chapters);
                    continue;
                }
                var path = rows.GetString(1);
                var (chapter, exactTitle) = SeriesSuggestions.GroupedChapter(path, title);
                unassigned.Add((new(rows.GetString(0), path, coverage.Revision, null, chapter, false), rows.GetString(2), exactTitle));
            }

        var candidates = unassigned.Where(item => !assignedContent.Contains(item.ContentId)).GroupBy(item => item.ContentId).Select(copies =>
        {
            var chapters = copies.Select(copy => copy.Row.Chapter).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var representative = copies.First();
            var chapter = chapters is [var number] ? number : null;
            return (Row: representative.Row with { Chapter = chapter }, ExactTitle: chapters.Length == 0 && copies.Any(copy => copy.ExactTitle));
        }).ToArray();
        var numbers = recorded.Concat(candidates.Select(candidate => candidate.Row.Chapter).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        var first = candidates.Where(candidate => candidate.ExactTitle).Select(candidate => candidate.Row.FileId).ToArray();
        var inferredFirst = first is [var id] && numbers.Contains("2") && !numbers.Contains("1") ? id : null;
        return candidates.Select(candidate => candidate.Row.FileId == inferredFirst
            ? candidate.Row with { Chapter = "1", Inferred = true } : candidate.Row).ToArray();
    }

    private static Dictionary<string, IntakeNumberingRow> ReadGroupedChapterSuggestions(SqliteConnection database, SqliteTransaction transaction,
        Guid root, string seriesKey)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", seriesKey);
        command.CommandText = """
            SELECT MIN(series_title), json_group_array(id) FROM library_file
            WHERE root_id = $root AND series_key = $series AND content_id IS NOT NULL;
            """;
        string? title;
        string[] ids;
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read()) return [];
            title = ReadText(rows, 0);
            ids = JsonSerializer.Deserialize<string[]>(rows.GetString(1)) ?? [];
        }
        return title is null ? [] : ReadIntakeNumbering(database, transaction, root, title, ids)
            .Where(row => row.Chapter is not null).ToDictionary(row => row.FileId, StringComparer.Ordinal);
    }

    private static void WriteIntakeNumbering(SqliteConnection database, SqliteTransaction transaction, Guid root, IntakeNumberingEdit[] edits,
        IReadOnlyDictionary<string, IntakeFileSnapshot> files)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        foreach (var edit in edits)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$content", files[edit.FileId].ContentId!);
            command.Parameters.AddWithValue("$root", root);
            // Older queued reviews stored a single canonical chapter.
            var chapters = edit.Chapters ?? (edit.Chapter is { } chapter ? [new(edit.Volume, chapter)] : []);
            var volume = edit.Volume ?? "";
            StageImportCoverage(command, edit.FileId, volume, chapters, volume.Length > 0 && chapters.Length == 0);
        }
    }
}
