using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record FileCoverageSuggestion(string? Volume, string[] Chapters);
internal sealed record FileCoverageState(string? Volume, string[] Chapters, bool MultipleVolumes, string Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileCoverageSuggestion? Suggestion = null)
{
    [JsonIgnore]
    public bool WholeVolume { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Reviewed { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileCoverageSuggestion? Evidence { get; init; }
}
internal sealed record FileCoverageEdit(string FileId, string ContentId, string SeriesKey, string Revision,
    string Volume, SeriesChapter[] Chapters);

internal sealed partial class LibraryStore
{
    private const string InferredFileVolume = """
        (SELECT inferred.volume FROM active_inferred_volume_chapters inferred WHERE inferred.content_id = f.content_id)
        """;

    private const string AssignedFileChapters = """
        (SELECT json_group_array(json_array(chapter.volume, chapter.chapter)
            ORDER BY CAST(chapter.chapter AS REAL), chapter.chapter, chapter.volume)
         FROM content_chapter chapter WHERE chapter.content_id = f.content_id)
        """;

    private const string InferredFileChapters = """
        (SELECT inferred.chapters FROM active_inferred_volume_chapters inferred WHERE inferred.content_id = f.content_id)
        """;

    private static FileCoverageState FileCoverage(string? volumeHint, string? chapterHint, bool oneShot,
        string? inferredVolume, string[][] assigned, string? manualVolume, string? inferredChapters)
    {
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            volumeHint, chapterHint, oneShot, inferredVolume, assigned, manualVolume, inferredChapters,
        })));
        var wholeVolume = manualVolume is not null || inferredVolume is not null || volumeHint is not null && chapterHint is null;
        if (assigned.Length > 0)
        {
            var volumes = assigned.Select(pair => pair[0]).Distinct(StringComparer.Ordinal).ToArray();
            var volume = volumes is [var single] && single.Length > 0 ? single : null;
            return new(volume, assigned.Select(pair => volumes.Length > 1 && pair[0].Length > 0 ? pair[0] + ":" + pair[1] : pair[1]).ToArray(),
                volumes.Length > 1, revision) { WholeVolume = wholeVolume, Reviewed = true };
        }
        if (manualVolume is not null) return new(manualVolume, [], false, revision) { WholeVolume = true, Reviewed = true };
        if (inferredChapters is not null)
            return new(inferredVolume, JsonSerializer.Deserialize<string[]>(inferredChapters) ?? [], false, revision) { WholeVolume = wholeVolume };
        var chapter = chapterHint ?? (oneShot ? "1" : null);
        return new(volumeHint, chapter is null ? [] : [chapter], false, revision) { WholeVolume = wholeVolume };
    }

    private static FileCoverageState InheritFileVolumes(FileCoverageState coverage, IReadOnlyDictionary<string, string> volumes)
    {
        if (coverage.Volume is not null || coverage.Chapters.Length == 0 || volumes.Count == 0) return coverage;
        var chapters = new List<SeriesChapter>(coverage.Chapters.Length);
        foreach (var label in coverage.Chapters)
        {
            var separator = coverage.MultipleVolumes ? label.IndexOf(':') : -1;
            if (separator > 0 && BookNumbers.IsNumber(label[..separator]))
                chapters.Add(new(label[..separator], label[(separator + 1)..]));
            else
                chapters.Add(new(volumes.GetValueOrDefault(label), label));
        }

        var distinct = chapters.Select(chapter => chapter.Volume).Distinct(StringComparer.Ordinal).ToArray();
        return coverage with
        {
            Volume = distinct is [var single] ? single : null,
            MultipleVolumes = distinct.Length > 1,
            Chapters = chapters.Select(chapter => distinct.Length > 1 && chapter.Volume is not null
                ? chapter.Volume + ":" + chapter.Chapter : chapter.Chapter).ToArray(),
        };
    }

    private static FileCoverageSuggestion? SuggestFileCoverage(string path, FileCoverageState current,
        string? savedTitle, string[] alternateTitles, string? scannedTitle, string? groupedChapter)
    {
        var numbers = BookNumbers.FromPath(path);
        var volume = current.Volume ?? numbers.Volume;
        var chapter = current.Chapters.Length == 0
            ? numbers.Chapter ?? groupedChapter ?? SeriesSuggestions.ChapterForKnownTitles(path, savedTitle, alternateTitles, scannedTitle)
            : null;
        return chapter is not null ? new(volume, [chapter]) :
            volume != current.Volume ? new(volume, current.Chapters) : null;
    }

    public bool SaveFileCoverage(Guid root, IReadOnlyList<FileCoverageEdit> edits, bool published, SeriesChapterMapEdit? map = null)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var check = database.CreateCommand();
        check.Transaction = transaction;
        check.Parameters.AddWithValue("$root", root);
        var file = check.Parameters.Add("$file", SqliteType.Text);
        var content = check.Parameters.Add("$content", SqliteType.Text);
        var series = check.Parameters.Add("$series", SqliteType.Text);
        check.CommandText = $"""
            SELECT f.volume_hint, f.chapter_hint, {FinishedOneShot}, {InferredFileVolume}, {AssignedFileChapters},
                c.manual_volume, {InferredFileChapters}, {DraftCoverageColumns}
            FROM library_file_numbered f JOIN library_content c ON c.id = f.content_id
            {DraftCoverageJoin}
            WHERE f.root_id = $root AND f.id = $file AND f.content_id = $content AND f.series_key = $series
            AND NOT EXISTS (SELECT 1 FROM file_operation WHERE content_id = $content AND state IN ('applying', 'restoring'))
            {SeriesVisibility(published)};
            """;
        foreach (var edit in edits)
        {
            file.Value = edit.FileId;
            content.Value = edit.ContentId;
            series.Value = edit.SeriesKey;
            using var rows = check.ExecuteReader();
            if (!rows.Read()) return false;
            var current = FileCoverage(ReadText(rows, 0), ReadText(rows, 1), rows.GetBoolean(2), ReadText(rows, 3),
                JsonSerializer.Deserialize<string[][]>(rows.GetString(4)) ?? [], ReadText(rows, 5), ReadText(rows, 6));
            if (!published && DraftCoverage(rows, 7, () => FileCoverage(ReadText(rows, 0), ReadText(rows, 1),
                rows.GetBoolean(2), ReadText(rows, 3), [], null, ReadText(rows, 6))) is { } draft) current = draft;
            if (current.Revision != edit.Revision) return false;
        }

        string? mappedSeriesId = null;
        var inherited = new Dictionary<string, string>(StringComparer.Ordinal);
        if (map is not null)
        {
            using var group = GroupCommand(database, transaction, root, map.SeriesKey, published);
            var members = ReadSeriesGroup(group).ToHashSet(StringComparer.Ordinal);
            if (edits.Any(edit => !members.Contains(edit.SeriesKey))) return false;
            mappedSeriesId = WriteSeriesChapterMap(group, map, published);
            if (mappedSeriesId is null) return false;
            inherited = ReadChapterVolumes(group, VolumeLinks).ToDictionary(entry => entry.Chapter, entry => entry.Volume, StringComparer.Ordinal);
        }

        using var write = database.CreateCommand();
        write.Transaction = transaction;
        var committed = new List<string>();
        foreach (var edit in edits)
        {
            write.Parameters.Clear();
            write.Parameters.AddWithValue("$root", root);
            write.Parameters.AddWithValue("$content", edit.ContentId);
            var whole = edit.Volume.Length > 0 && edit.Chapters.Length == 0;
            var chapters = edit.Chapters.Select(chapter => chapter.Volume is { Length: > 0 } volume &&
                inherited.GetValueOrDefault(chapter.Chapter) == volume ? chapter with { Volume = null } : chapter).ToArray();
            if (!published && StageImportCoverage(write, edit.FileId, edit.Volume, chapters, whole)) continue;
            WriteCoverage(write, edit.Volume, chapters, whole);
            committed.Add(edit.ContentId);
        }
        RefreshCoversForCoverage(database, transaction, committed);
        write.Parameters.AddWithValue("$coverageContents", JsonSerializer.Serialize(committed));
        write.Parameters.AddWithValue("$mappedSeries", (object?)mappedSeriesId ?? DBNull.Value);
        RecordChapterIdentities(database, write, """
            SELECT DISTINCT work_key FROM chapter_location_work
            WHERE content_id IN (SELECT value FROM json_each($coverageContents))
            UNION SELECT $mappedSeries WHERE $mappedSeries IS NOT NULL
            """);
        transaction.Commit();
        return true;
    }
}
