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
    string Volume, SeriesChapter[] Chapters, bool MakePreferred = false);

internal sealed partial class LibraryStore
{
    private const string InferredFileVolume = """
        (SELECT inferred.volume FROM active_inferred_volume_chapters inferred WHERE inferred.content_id = f.content_id)
        """;

    private const string AssignedFileChapters = """
        (SELECT json_group_array(json_array(chapter.volume, chapter.chapter)
            ORDER BY chapter_sort(chapter.chapter), chapter_sort(chapter.volume), chapter.chapter, chapter.volume)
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
        var knownTitle = ReleaseNameParser.MatchingVerifiedTitle(path, savedTitle, alternateTitles);
        var numbers = BookNumbers.FromPath(path, knownSeriesTitle: knownTitle);
        var volume = current.Volume ?? numbers.Volume;
        // A compound filename can offer an exact set of declared members for
        // review, but does not write coverage or manufacture a volume hint.
        if (current.Chapters.Length == 0)
        {
            var declared = ReleaseNameParser.DeclaredCoverageForPath(path, knownTitle);
            if (declared is { Length: > 1 } && (current.Volume is null ||
                declared.All(member => member.Volume == current.Volume)))
            {
                var scopes = declared.Select(member => member.Volume).Distinct(StringComparer.Ordinal).ToArray();
                var singleVolume = scopes is [var single] ? single : null;
                return new(singleVolume, declared.Select(member => scopes.Length > 1 && member.Volume is not null
                    ? member.Volume + ":" + member.Chapter : member.Chapter).ToArray());
            }
        }
        var chapter = current.Chapters.Length == 0
            ? numbers.Chapter ?? groupedChapter ?? SeriesSuggestions.ChapterForKnownTitles(path, savedTitle, alternateTitles, scannedTitle)
            : null;
        return chapter is not null ? new(volume, [chapter]) :
            volume != current.Volume ? new(volume, current.Chapters) : null;
    }

    public bool SaveFileCoverage(Guid root, IReadOnlyList<FileCoverageEdit> edits, bool published, Guid? volumeOwner = null)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var check = database.CreateCommand();
        check.Transaction = transaction;
        check.Parameters.AddWithValue("$root", root);
        check.Parameters.AddWithValue("$assignVolume", volumeOwner.HasValue);
        var file = check.Parameters.Add("$file", SqliteType.Text);
        var content = check.Parameters.Add("$content", SqliteType.Text);
        var series = check.Parameters.Add("$series", SqliteType.Text);
        check.CommandText = $"""
            SELECT f.volume_hint, f.chapter_hint, {FinishedOneShot}, {InferredFileVolume}, {AssignedFileChapters},
                c.manual_volume, {InferredFileChapters}, {DraftCoverageColumns}
            FROM library_file_numbered f JOIN library_content c ON c.id = f.content_id
            JOIN library_root r ON r.id = f.root_id
            {DraftCoverageJoin}
            WHERE f.root_id = $root AND f.id = $file AND f.content_id = $content AND f.series_key = $series
            AND (NOT $assignVolume OR ({ReadableLocation}))
            AND NOT EXISTS (SELECT 1 FROM file_operation WHERE content_id = $content AND state IN ('applying', 'restoring'))
            {SeriesVisibility(published)};
            """;
        SeriesChapter[]? keptChapters = null;
        foreach (var edit in edits)
        {
            file.Value = edit.FileId;
            content.Value = edit.ContentId;
            series.Value = edit.SeriesKey;
            using var rows = check.ExecuteReader();
            if (!rows.Read()) return false;
            var storedChapters = JsonSerializer.Deserialize<string[][]>(rows.GetString(4)) ?? [];
            var current = FileCoverage(ReadText(rows, 0), ReadText(rows, 1), rows.GetBoolean(2), ReadText(rows, 3),
                storedChapters, ReadText(rows, 5), ReadText(rows, 6));
            if (!published && DraftCoverage(rows, 7, () => FileCoverage(ReadText(rows, 0), ReadText(rows, 1),
                rows.GetBoolean(2), ReadText(rows, 3), [], null, ReadText(rows, 6))) is { } draft) current = draft;
            if (current.Revision != edit.Revision) return false;
            if (volumeOwner.HasValue)
            {
                if (current.MultipleVolumes) return false;
                keptChapters = storedChapters.Select(chapter => new SeriesChapter(edit.Volume, chapter[1])).ToArray();
            }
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
            var chapters = keptChapters ?? edit.Chapters;
            if (!published && StageImportCoverage(write, edit.FileId, edit.Volume, chapters, whole)) continue;
            if (volumeOwner is { } owner)
                PreserveVolumePreference(database, transaction, root, edit, owner);
            WriteCoverage(write, edit.Volume, chapters, whole);
            committed.Add(edit.ContentId);
        }
        RefreshCoversForCoverage(database, transaction, committed);
        write.Parameters.AddWithValue("$coverageContents", JsonSerializer.Serialize(committed));
        RecordChapterIdentities(database, write, """
            SELECT DISTINCT work_key FROM chapter_location_work
            WHERE content_id IN (SELECT value FROM json_each($coverageContents))
            """);
        CommitCoverChanges(transaction);
        return true;
    }

    private static void PreserveVolumePreference(SqliteConnection database, SqliteTransaction transaction, Guid root, FileCoverageEdit edit, Guid owner)
    {
        using var command = GroupCommand(database, transaction, root, edit.SeriesKey, published: true);
        if (ReleaseLayoutWork(command, root) is null) return;
        var current = ReadVolumeReleases(command, edit.Volume, owner, published: true).FirstOrDefault();
        command.Parameters.AddWithValue("$content", edit.ContentId);
        command.Parameters.AddWithValue("$preferred", edit.MakePreferred ? edit.ContentId : current?.ContentId ?? edit.ContentId);
        command.CommandText = """
            DELETE FROM volume_file_preference WHERE root_id = $root AND work_id = $workId
                AND content_id = $content AND volume <> $volume;
            INSERT INTO volume_file_preference(owner_id, root_id, work_id, volume, content_id)
            VALUES ($owner, $root, $workId, $volume, $preferred)
            ON CONFLICT(owner_id, root_id, work_id, volume) DO UPDATE SET content_id = excluded.content_id;
            """;
        command.ExecuteNonQuery();
    }
}
