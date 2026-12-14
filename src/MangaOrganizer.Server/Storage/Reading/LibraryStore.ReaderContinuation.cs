using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record ReaderContinuation(string ContentId, string FileId, Guid RootId, string SeriesKey,
    string? Volume, string? Chapter, bool VolumeArchive,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Release = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Node = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PhysicalReleasePage? Position = null);
internal sealed record MissingReleaseRange(int First, int Last);
internal sealed record ReaderManifestPosition(string ManifestId, int Ordinal);
internal sealed record MissingChapterLabel(string? Volume, string Chapter, string ChapterId)
{
    [JsonIgnore]
    public ReaderManifestPosition[] Positions { get; init; } = [];
}
internal sealed record ReaderEnding(ReaderContinuation? Next, bool Gap, MissingReleaseRange[] MissingChapters,
    MissingReleaseRange[] MissingVolumes, bool CoverageUnknown)
{
    public MissingChapterLabel[] MissingChapterLabels { get; init; } = [];
    public MissingReleaseRange[] PossibleChapterGaps { get; init; } = [];
    public MissingChapterLabel[] UnplacedMissingChapterLabels { get; init; } = [];
}
internal sealed record ReaderHandoff(string ContentId, string SeriesKey, string FileId, string RelativePath,
    int PageIndex, int? PageCount, bool AtEnding);

internal sealed partial class LibraryStore
{
    private sealed record ReaderRange(ReaderContinuation Release, decimal? FirstVolume, decimal? LastVolume,
        decimal? FirstChapter, decimal? LastChapter, decimal[] Chapters, decimal[] Volumes, bool Preferred,
        ReaderManifestPosition[] Positions);

    public IReadOnlyList<ReaderContinuation> ReadContinuations(ReaderSource source, string contentId, Guid owner, bool published)
    {
        var (ranges, _, _, knownMissing) = ReadReaderSequence(source.RootId, source.SeriesKey, owner, published);
        var current = ranges.Find(range => range.Release.FileId == source.FileId);
        return current is null ? [] : FollowingRanges(ranges, current, contentId)
            .Where(candidate => !knownMissing.Any(label => IsMissingBetween(current, candidate, label)))
            .Select(candidate => candidate.Release).ToArray();
    }

    public ReaderEnding ReadReaderEnding(Guid root, string series, string file, string contentId, Guid owner, bool published,
        Func<ReaderContinuation, bool>? canOpen = null)
    {
        var (ranges, _, totalVolumes, knownMissing) = ReadReaderSequence(root, series, owner, published);
        var current = ranges.Find(range => range.Release.FileId == file && range.Release.ContentId == contentId);
        return current is null ? new(null, false, [], [], true)
            : ResolveEnding(ranges, current, totalVolumes, knownMissing, canOpen);
    }

    public ReaderEnding ReadBoundedChapterEnding(ReaderWindow window, ReaderContinuation next, Guid owner)
    {
        var (_, _, _, knownMissing) = ReadReaderSequence(window.Source.RootId, window.Source.SeriesKey, owner, published: true);
        var first = CoverOrder.Parse(window.Route.Chapter);
        var last = CoverOrder.Parse(next.Chapter);
        var missing = first is not null && last > first && window.Route.Volume == next.Volume
            ? knownMissing.Where(item => (item.Volume is null || item.Volume == next.Volume) &&
                CoverOrder.Parse(item.Chapter) is { } label && label > first && label < last).ToArray() : [];
        return new(next, missing.Length > 0, [], [], false) { MissingChapterLabels = missing };
    }

    private static ReaderEnding ResolveEnding(List<ReaderRange> ranges, ReaderRange current, int? totalVolumes,
        MissingChapterLabel[] knownMissing, Func<ReaderContinuation, bool>? canOpen = null)
    {
        var contentId = current.Release.ContentId;
        var next = FollowingRanges(ranges, current, contentId).FirstOrDefault(candidate => canOpen?.Invoke(candidate.Release) != false);
        var consecutive = next is not null;

        next ??= ranges.Where(candidate => candidate.Release.ContentId != contentId && IsLater(current, candidate))
            .OrderBy(candidate => current.LastChapter.HasValue && candidate.FirstChapter > current.LastChapter
                ? candidate.FirstChapter : decimal.MaxValue)
            .ThenBy(candidate => candidate.FirstVolume ?? decimal.MaxValue)
            .ThenByDescending(candidate => candidate.Release.VolumeArchive == current.Release.VolumeArchive)
            .ThenByDescending(candidate => candidate.Preferred)
            .FirstOrDefault(candidate => canOpen?.Invoke(candidate.Release) != false);

        // A reported chapter count is not a terminal label. Only the next actual
        // release can bound a possible numeric gap; explicit evidence supplies known missing labels.
        var chapterEnd = GapEnd(next, next?.FirstChapter, null);
        var volumeEnd = GapEnd(next, next?.FirstVolume, totalVolumes);
        // An unmapped volume might contain a chapter that has no standalone file.
        var unmappedVolumes = ranges.Any(candidate => candidate.Release.VolumeArchive && candidate.Chapters.Length == 0
            && (current.LastVolume is null || candidate.LastVolume is null || candidate.LastVolume >= current.LastVolume)
            && (next?.FirstVolume is null || candidate.FirstVolume is null || candidate.FirstVolume <= next.FirstVolume));
        var missing = knownMissing.Where(label => IsMissingBetween(current, next, label)).ToArray();
        var confirmedNumbers = missing.Select(label => CoverOrder.Parse(label.Chapter)).OfType<decimal>().ToArray();
        var missingChapters = ConfirmedIntegerRanges(confirmedNumbers);
        MissingReleaseRange[] possible = unmappedVolumes || consecutive ? [] : MissingRanges(current.LastChapter, chapterEnd,
            ranges.SelectMany(candidate => candidate.Chapters).Concat(confirmedNumbers));
        // Standalone chapters establish volume ownership only when their complete edition coverage is known.
        // Their volume labels alone can still tell us that the volume is not entirely absent.
        var missingVolumes = current.Release.VolumeArchive && !consecutive
            ? MissingRanges(current.LastVolume, volumeEnd, ranges.SelectMany(candidate => candidate.Volumes)) : [];
        // Named labels without a qualified position must not be invented as the next chapter.
        MissingChapterLabel[] unplaced = next is null
            ? knownMissing.Where(label => CoverOrder.Parse(label.Chapter) is null
                && !missing.Contains(label) && (InSequenceScope(current, next, label)
                    || current.Positions.Any(position => label.Positions.Any(member => member.ManifestId == position.ManifestId)))).ToArray() : [];
        var coverageUnknown = next is null
            && (!current.Release.VolumeArchive || totalVolumes is null || current.LastVolume is null);
        return new(next?.Release, next is not null && (!consecutive || missing.Length > 0), missingChapters, missingVolumes, coverageUnknown)
        {
            MissingChapterLabels = missing,
            PossibleChapterGaps = possible,
            UnplacedMissingChapterLabels = unplaced,
        };
    }

    private ReaderHandoff? ReadResumeHandoff(Guid root, string series, string file, string contentId, Guid owner)
    {
        var (ranges, totalChapters, totalVolumes, knownMissing) = ReadReaderSequence(root, series, owner, published: true);
        var current = ranges.Find(range => range.Release.FileId == file && range.Release.ContentId == contentId);
        if (current is null) return null;
        var ending = ResolveEnding(ranges, current, totalVolumes, knownMissing);
        if (ending.Next is null) return null;
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$released", totalChapters ?? 0);
        if (!ending.Gap)
        {
            command.CommandText = VolumeStatusCatalog(true, progressOnly: true) + FileCompletionStatus + """
                SELECT DISTINCT r.content_id FROM readable r
                LEFT JOIN reading_progress p ON p.owner_id = $owner AND p.content_id = r.content_id
                LEFT JOIN file_chapters c ON c.content_id = r.content_id LEFT JOIN file_volumes v ON v.content_id = r.content_id
                WHERE COALESCE(p.completed, 0) OR COALESCE(c.completed, v.completed, 0);
                """;
            var completed = new HashSet<string>(StringComparer.Ordinal);
            using (var finished = command.ExecuteReader())
                while (finished.Read()) completed.Add(finished.GetString(0));
            while (!ending.Gap && ending.Next is { } candidate && completed.Remove(candidate.ContentId))
            {
                current = ranges.First(range => range.Release.FileId == candidate.FileId);
                ending = ResolveEnding(ranges, current, totalVolumes, knownMissing);
            }
        }
        if (ending.Next is not { } next) return null;
        var target = ending.Gap ? current.Release : next;
        command.Parameters.AddWithValue("$target", target.FileId);
        command.CommandText = $$"""
            SELECT file.relative_path, {{ReaderDisplayPageIndex("file.content_id", "COALESCE(progress.page_index, 0)", "visibility")}},
                COALESCE(visibility.visible_count, progress.page_count, content.archive_page_count)
            FROM library_file file JOIN library_content content ON content.id = file.content_id
            LEFT JOIN active_reader_review_projection visibility ON visibility.content_id = file.content_id
            LEFT JOIN reading_progress progress ON progress.owner_id = $owner AND progress.content_id = content.id
            WHERE file.root_id = $root AND file.id = $target;
            """;
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        return new(target.ContentId, target.SeriesKey, target.FileId, rows.GetString(0), rows.GetInt32(1), ReadInt(rows, 2), ending.Gap);
    }

    private static bool InSequenceScope(ReaderRange current, ReaderRange? next, MissingChapterLabel label)
    {
        // A canonical unqualified label (including an established absolute crosswalk)
        // can be compared across volumes. A volume-local identity needs corroborating scope.
        if (label.Volume is null) return true;
        if (CoverOrder.Parse(label.Volume) is not { } volume || current.LastVolume != volume) return false;
        return next is null || next.FirstVolume == volume;
    }

    private static bool IsMissingBetween(ReaderRange current, ReaderRange? next, MissingChapterLabel label)
    {
        if (CoverOrder.Parse(label.Chapter) is { } number)
            return InSequenceScope(current, next, label) && current.LastChapter is { } last && number > last
                && (next is null || next.FirstChapter is { } first && number < first);

        // Only a shared reviewed manifest can place a named unit. If common
        // manifest positions disagree, keep the missing label unplaced.
        var decisions = new List<bool>();
        foreach (var member in label.Positions)
        {
            var before = current.Positions.Where(position => position.ManifestId == member.ManifestId).ToArray();
            var after = next?.Positions.Where(position => position.ManifestId == member.ManifestId).ToArray() ?? [];
            if (before.Length == 0 || next is not null && after.Length == 0) continue;
            decisions.Add(member.Ordinal > before.Max(position => position.Ordinal)
                && (next is null || member.Ordinal < after.Min(position => position.Ordinal)));
        }
        return decisions.Count > 0 && decisions.All(value => value);
    }

    private static MissingReleaseRange[] ConfirmedIntegerRanges(IEnumerable<decimal> labels)
    {
        var ranges = new List<MissingReleaseRange>();
        foreach (var number in labels.Where(number => number >= 0 && number <= int.MaxValue && decimal.Truncate(number) == number)
                     .Distinct().Order().Select(number => (int)number))
        {
            if (ranges.Count > 0 && (long)ranges[^1].Last + 1 == number)
                ranges[^1] = new(ranges[^1].First, number);
            else ranges.Add(new(number, number));
        }
        return ranges.ToArray();
    }

    private static decimal? GapEnd(ReaderRange? next, decimal? first, int? total) =>
        next is null ? total : first is { } start ? decimal.Ceiling(start) - 1 : null;

    private static MissingReleaseRange[] MissingRanges(decimal? last, decimal? end, IEnumerable<decimal> present)
    {
        if (last is null || end is null || last >= end) return [];
        var start = (int)decimal.Floor(last.Value) + 1;
        var limit = (int)end.Value;
        var gaps = new List<MissingReleaseRange>();
        foreach (var number in present.Where(number => number >= start && number <= limit && decimal.Truncate(number) == number)
                     .Distinct().Order().Select(number => (int)number))
        {
            if (start < number) gaps.Add(new(start, number - 1));
            start = number + 1;
        }
        if (start <= limit) gaps.Add(new(start, limit));
        return gaps.ToArray();
    }

    private (List<ReaderRange> Ranges, int? Chapters, int? Volumes, MissingChapterLabel[] KnownMissing)
        ReadReaderSequence(Guid root, string series, Guid owner, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        AddWorkKey(command, root);
        var metadata = ReadMetadata(command);
        command.Parameters.AddWithValue("$owner", owner);
        command.CommandText = "WITH coverage AS MATERIALIZED (" + ScopedGroupCoverage(published) + "), "
            + ChapterStateQueries + ", covered AS (SELECT * FROM coverage), archives AS (" + GroupVolumeArchives
            + "), volume_archives AS (SELECT DISTINCT content_id FROM archives), " + ChapterAssets + $$"""
            , chapters AS (
                SELECT content_id, volume, chapter FROM covered
                UNION
                SELECT content_id, volume, label FROM edition_assets
            ), logical_numbers AS MATERIALIZED (
                SELECT DISTINCT asset.content_id, anchor.id, anchor.label AS chapter
                FROM chapter_assets asset JOIN canonical_chapter anchor ON anchor.id = asset.canonical_id
                WHERE anchor.kind = 'chapter' AND (anchor.source = '' OR EXISTS (
                    SELECT 1 FROM chapter_edition_member member
                    WHERE member.reference_id = anchor.id AND member.absolute_numbering))
            ), known_volumes AS (
                SELECT content_id, volume FROM archives
                UNION SELECT content_id, volume FROM chapters WHERE volume <> ''
            )
            SELECT f.content_id, f.id, f.series_key,
                (SELECT json_group_array(volume) FROM known_volumes v WHERE v.content_id = f.content_id),
                (SELECT json_group_array(chapter ORDER BY chapter_sort(chapter)) FROM chapters c WHERE c.content_id = f.content_id),
                EXISTS(SELECT 1 FROM archives a WHERE a.content_id = f.content_id),
                EXISTS(SELECT 1 FROM chapter_state state JOIN chapter_assets asset USING(canonical_id)
                    WHERE state.preference = f.content_id AND asset.content_id = f.content_id),
                (SELECT json_group_array(chapter ORDER BY chapter_sort(chapter)) FROM logical_numbers n WHERE n.content_id = f.content_id),
                (SELECT json_group_array(json_object('ManifestId', position.manifest_id, 'Ordinal', position.ordinal))
                    FROM (SELECT DISTINCT member.manifest_id, member.ordinal FROM chapter_assets asset
                        JOIN chapter_edition_member member ON member.canonical_id = asset.canonical_id
                        WHERE asset.content_id = f.content_id) position)
            FROM library_file f JOIN library_root r ON r.id = f.root_id
            WHERE f.root_id = $root AND {{GroupSeriesKeys}} AND {{ReadableLocation}}{{SeriesVisibility(published)}}
            ORDER BY f.relative_path, f.id;
            """;

        var ranges = new List<ReaderRange>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var volumes = JsonSerializer.Deserialize<string[]>(rows.GetString(3))!;
                var chapters = JsonSerializer.Deserialize<string[]>(rows.GetString(4))!;
                var volumeArchive = rows.GetBoolean(5) || chapters.Length > 1;
                var release = new ReaderContinuation(rows.GetString(0), rows.GetString(1), root, rows.GetString(2),
                    volumes is [var volume] ? volume : null, !volumeArchive && chapters is [var chapter] ? chapter : null, volumeArchive);
                var logical = JsonSerializer.Deserialize<string[]>(rows.GetString(7))!;
                var numbers = logical.Select(CoverOrder.Parse).Where(number => number.HasValue).ToArray();
                if (numbers.Length != numbers.Distinct().Count()) numbers = [];
                var volumeNumbers = volumes.Select(CoverOrder.Parse).OfType<decimal>().Order().ToArray();
                ranges.Add(new(release, volumeNumbers.Select(number => (decimal?)number).FirstOrDefault(),
                    volumeNumbers.Select(number => (decimal?)number).LastOrDefault(), numbers.FirstOrDefault(),
                    numbers.LastOrDefault(), numbers.OfType<decimal>().ToArray(), volumeNumbers, rows.GetBoolean(6),
                    JsonSerializer.Deserialize<ReaderManifestPosition[]>(rows.GetString(8))!));
            }
        }

        // The existing catalog's identified CTE contains only coverage and reviewed
        // membership. Exclude count-derived and mark-only legacy placeholders, even
        // while the catalog's public cutover is staged in this draft.
        command.Parameters.AddWithValue("$released", metadata?.TotalChapters ?? 0);
        command.CommandText = ChapterCatalog(published, progressOnly: true) + """
            SELECT DISTINCT NULLIF(anchor.volume, ''), anchor.label, anchor.id,
                (SELECT json_group_array(json_object('ManifestId', position.manifest_id, 'Ordinal', position.ordinal))
                    FROM (SELECT DISTINCT member.manifest_id, member.ordinal FROM chapter_edition_member member
                        WHERE member.canonical_id = anchor.id) position)
            FROM catalog JOIN identified USING(volume, chapter)
            JOIN canonical_chapter anchor ON anchor.id = catalog.canonical_id
            WHERE catalog.missing AND (anchor.source = '' OR EXISTS (
                SELECT 1 FROM chapter_edition_member member
                WHERE member.reference_id = anchor.id AND member.absolute_numbering))
                AND NOT EXISTS (SELECT 1 FROM catalog available
                    WHERE available.canonical_id = anchor.id AND NOT available.missing)
            ORDER BY chapter_sort(anchor.label), anchor.id;
            """;
        var knownMissing = new List<MissingChapterLabel>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) knownMissing.Add(new(ReadText(rows, 0), rows.GetString(1), rows.GetString(2))
            {
                Positions = JsonSerializer.Deserialize<ReaderManifestPosition[]>(rows.GetString(3))!,
            });

        return (ranges, metadata?.TotalChapters, metadata?.TotalVolumes, knownMissing.ToArray());
    }

    private static IEnumerable<ReaderRange> FollowingRanges(IEnumerable<ReaderRange> ranges, ReaderRange current, string contentId) =>
        ranges.Where(candidate => candidate.Release.ContentId != contentId && Follows(current, candidate))
            .OrderByDescending(candidate => candidate.Release.VolumeArchive == current.Release.VolumeArchive)
            .ThenBy(candidate => candidate.FirstChapter ?? decimal.MaxValue)
            .ThenBy(candidate => candidate.FirstVolume ?? decimal.MaxValue)
            .ThenByDescending(candidate => !candidate.Release.VolumeArchive && candidate.Preferred);

    private static bool IsLater(ReaderRange current, ReaderRange candidate)
    {
        if (current.LastVolume is { } volume && candidate.FirstVolume is { } laterVolume && laterVolume != volume)
            return laterVolume > volume;
        return current.LastChapter is { } chapter && candidate.LastChapter > chapter;
    }

    private static bool Follows(ReaderRange current, ReaderRange candidate)
    {
        var volumeFollows = Consecutive(current.LastVolume, candidate.FirstVolume);
        if (current.LastVolume.HasValue && candidate.FirstVolume.HasValue && !volumeFollows && current.LastVolume != candidate.FirstVolume)
            return false;
        if (current.LastChapter.HasValue && candidate.FirstChapter.HasValue)
            return Consecutive(current.LastChapter, candidate.FirstChapter);
        return current.Release.VolumeArchive && candidate.Release.VolumeArchive && volumeFollows;
    }

    private static bool Consecutive(decimal? current, decimal? next) =>
        current is { } previous && next is { } following && following > previous && following <= decimal.Floor(previous) + 1;
}
