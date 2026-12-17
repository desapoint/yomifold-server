using System.Globalization;

namespace MangaOrganizer.Server;

internal sealed partial class BookReader
{
    internal (bool Known, YomiVirtualChapter? Entry) ResolveYomiVirtual(Guid root, string id, CancellationToken cancellationToken)
    {
        var entry = store.ReadYomiVirtualChapter(root, id);
        var legacy = entry is null ? store.ReadYomiChapterSlice(root, id) : null;
        if (entry is null && legacy is null) return (false, null);
        if (entry is not null && entry.PagePolicy != PageRevision || legacy is not null && legacy.PageRevision != PageRevision)
            return (true, null);
        if (entry is not null && store.YomiCatalogIsCurrent(root, entry.Series))
            return (true, entry.Active && store.CanReadYomiSpan(root, entry) ? entry : null);

        var content = entry?.Span.Content ?? legacy!.ContentId;
        var scopes = store.ReadSources(content, root).Select(source => source.SeriesKey).Distinct(StringComparer.Ordinal).ToArray();
        var series = entry is null ? scopes is [var single] ? single : null
            : scopes.Contains(entry.Series) ? entry.Series : scopes.FirstOrDefault(scope => store.IsYomiWork(root, scope, entry.Work));
        if (series is null || ReadYomiCatalog(root, series, cancellationToken) is null) return (true, null);
        var current = store.ReadYomiVirtualChapter(root, id);
        if (current is null && legacy is not null) current = store.ReadYomiExactLegacyRange(root, legacy);
        return (true, current is { Active: true } && store.CanReadYomiSpan(root, current) ? current : null);
    }

    internal MihonReleaseEntry[]? ReadYomiCatalog(Guid root, string series, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = store.ReadYomiCatalogSnapshot(root, series);
            if (snapshot.Chapters is { } stored) return stored;
            var candidate = BuildYomiCatalog(root, series, cancellationToken);
            if (store.SaveYomiCatalog(root, series, snapshot, candidate) is { } saved) return saved;
        }
        return null;
    }

    private List<YomiCatalogRow> BuildYomiCatalog(Guid root, string series, CancellationToken cancellationToken)
    {
        const int batchSize = 500;
        var rows = new Dictionary<string, YomiCatalogRow>(StringComparer.Ordinal);
        var volumes = new List<(CatalogEntry File, string? Volume)>();
        var standalone = new HashSet<string>(StringComparer.Ordinal);
        var mapping = ReadSimpleChapterMapping(root, series);
        var continued = mapping.Joins.SelectMany(join => join.Runs).Select(run => run.Content).ToHashSet(StringComparer.Ordinal);
        var labels = mapping.Starts.ToLookup(start => (start.Content, start.Index));
        var mappedByContent = mapping.Starts.ToLookup(start => start.Content);
        var reviewedSources = store.ReadSeriesPageReviews(root, series).Where(entry => entry.Value.Any(mark => mark.Chapter is not null))
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        for (var offset = 0; ; offset += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = store.ReadFiles(root, offset, batchSize, series, "", null, "library", includeCoverageReview: true);
            foreach (var file in page.Items)
            {
                if (file.ContentId is not { } content || !ArchivePages.Supports(file.Extension) || file.PageCount == 0) continue;
                var chapters = file.Coverage?.Chapters ?? [];
                var volume = file.Coverage?.Volume ?? file.Volume;
                var name = Path.GetFileNameWithoutExtension(file.RelativePath);
                var title = file.Coverage?.MultipleVolumes == true ? name
                    : file.Coverage?.WholeVolume == true && volume is not null ? $"Volume {volume}"
                    : chapters is [var chapter] ? ChapterHeading(volume, chapter)
                    : volume is not null ? $"Volume {volume}"
                    : chapters.Length != 0 ? $"Chapters {string.Join(", ", chapters)}" : name;
                if (file.Coverage?.MultipleVolumes != true && (chapters.Length > 1 || file.Coverage?.WholeVolume == true || reviewedSources.Contains(content)))
                    volumes.Add((file, volume));
                else if (chapters.Length == 1 && file.Coverage?.MultipleVolumes != true)
                    standalone.Add(content);
                rows.TryAdd(content, new(content, title, volume,
                    volume is null && file.Coverage?.MultipleVolumes != true && chapters is [var single] ? single : null,
                    chapters.OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).FirstOrDefault(), ArchiveName: name));
            }
            if (page.Items.Count < batchSize || offset + page.Items.Count >= page.Total) break;
        }

        var slices = new List<YomiCatalogRow>();
        var equivalent = new HashSet<string>(StringComparer.Ordinal);
        var archives = volumes.DistinctBy(item => item.File.ContentId).ToDictionary(item => item.File.ContentId!, StringComparer.Ordinal);
        var volumeChapters = archives.Where(pair => pair.Value.Volume is not null).ToDictionary(pair => pair.Key,
            pair => (pair.Value.File.Coverage is { Reviewed: true } coverage ? coverage.Chapters : []).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var alignmentIndex = store.ReadYomiChapterAlignments(archives.Keys);
        var candidates = archives.Where(pair => reviewedSources.Contains(pair.Key) || pair.Value.File.Coverage?.Chapters.Length > 0 ||
            continued.Contains(pair.Key) || alignmentIndex[pair.Key].Any(item => item.ReleaseContentId == pair.Key)).ToArray();
        var sources = store.ReadReleaseAssets(root, series, candidates.Select(pair => pair.Key));
        IReadOnlyList<ContinuityAsset>? assets = null;
        var indexed = new Dictionary<string, ReaderBook>(StringComparer.Ordinal);
        foreach (var (content, (file, volume)) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var alignments = alignmentIndex[content].ToArray();
            // An older database may need to index this archive once. Routine projections use the persisted manifest.
            var sourceFile = sources[content].FirstOrDefault(source => source.FileId == file.Id);
            var book = sourceFile is not null && IndexedManifest(content) is { } manifest
                ? new ReaderBook(Path.GetFileName(sourceFile.RelativePath), manifest, sourceFile)
                : Open(content, cancellationToken, file.Id, root, file.SeriesKey, root);
            if (book?.Source.FileId != file.Id) continue;
            indexed[content] = book;
            assets ??= store.ReadYomiContinuityAssets(root, series);
            var automatic = volume is not null && !reviewedSources.Contains(content) && store.ReadManualChapterStarts(content, book.Manifest).Count == 0
                ? WholeVolumeChapters(book, content, volume, assets, alignments, standalone, cancellationToken) : [];
            var spans = automatic.Count > 0 ? automatic.Select(item => item.Span).ToArray()
                : ReadLayoutSourceSpans(book, content, cancellationToken, assets, indexedAlignments: alignments);
            var starts = mappedByContent[content].Where(start => start.Manifest == book.Manifest.Fingerprint && start.Index < book.Pages.Count).ToArray();
            if (volumeChapters.TryGetValue(content, out var known))
                known.UnionWith(starts.Where(start => start.Volume == volume).Select(start => start.Absolute));
            var extra = starts.Where(start => start.End >= start.Index &&
                start.End < book.Pages.Count && !spans.Any(span => span.FirstPage <= start.End && start.Index <= span.LastPage))
                .Select(start => new ChapterSpan(start.Canonical ?? WindowHash($"simple-chapter:{content}:{start.Index}")[..32],
                    start.Chapter, start.Volume ?? "", start.Index, start.End!.Value)).ToArray();
            if (extra.Length > 0) spans = [.. spans.Concat(extra).OrderBy(span => span.FirstPage)];
            if (spans.Length == 0) continue;
            foreach (var span in spans)
            {
                var proof = automatic.FirstOrDefault(item => item.Span == span).StandaloneId;
                var exactStandalone = proof is not null && standalone.Contains(proof) && IndexedManifest(proof) is { } existing &&
                    alignments.Any(item => item.ReleaseContentId == content && item.ChapterId == span.ChapterId &&
                        item.ChapterContentId == proof && item.Matches(proof, existing) && item.Matches(content, book.Manifest) &&
                        item.FirstPage == span.FirstPage && item.ChapterPages == span.LastPage - span.FirstPage + 1);
                if (exactStandalone) equivalent.Add(proof!);
                var source = new YomiSpan(content, span.ChapterId, book.Manifest.Fingerprint, span.FirstPage, span.LastPage - span.FirstPage + 1);
                var absolute = labels[(content, span.FirstPage)].FirstOrDefault(start => start.Manifest == book.Manifest.Fingerprint)?.Absolute ?? span.Chapter;
                var chapterVolume = string.IsNullOrEmpty(span.Volume) ? volume : span.Volume;
                if (chapterVolume == volume) known?.Add(absolute);
                slices.Add(new(content, ChapterHeading(chapterVolume, absolute), chapterVolume, null,
                    absolute, source, Listed: !exactStandalone, ArchiveName: rows[content].ArchiveName));
            }
        }
        var joins = new Dictionary<string, SimpleChapterJoin>(StringComparer.Ordinal);
        foreach (var join in mapping.Joins)
        {
            if (!rows.ContainsKey(join.Start.Content) || !VerifySimpleJoin(root, series, join)) continue;
            joins[join.Revision] = join;
            var start = join.Start;
            foreach (var run in join.Runs)
                if (volumeChapters.TryGetValue(run.Content, out var known)) known.Add(start.Absolute);
            var span = new YomiSpan(start.Content, start.Canonical ?? WindowHash($"simple-chapter:{start.Content}:{start.Index}")[..32],
                start.Manifest, start.Index, join.Runs[0].Count, join.Revision);
            slices.RemoveAll(row => row.Span is { } old && old.Content == start.Content && old.First == start.Index);
            slices.Add(new(start.Content, ChapterHeading(start.Volume, start.Absolute), start.Volume, start.Absolute, start.Absolute,
                span, ArchiveName: rows[start.Content].ArchiveName));
        }

        var ranges = slices.SelectMany(row =>
        {
            var span = row.Span!;
            return span.Sequence is { } sequence
                ? joins[sequence].Runs.Select(run => (run.Content, run.First, run.Count))
                : [(span.Content, span.First, span.Count)];
        }).ToLookup(range => range.Content, StringComparer.Ordinal);
        var complete = indexed.Where(pair => CoversYomiArchive(pair.Value,
            ranges[pair.Key].Select(range => (range.First, range.Count)), store.ReadCurrentPageVisibility(pair.Key)))
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        RestrictCompleteArchives(complete, joins.Values.Select(join => join.Runs.Select(run => run.Content).Distinct(StringComparer.Ordinal).ToArray()));
        foreach (var (content, archive) in archives)
        {
            var row = rows[content];
            var title = archive.Volume is { } volume ? $"Volume {volume}" : $"Full archive · {Path.GetFileNameWithoutExtension(archive.File.RelativePath)}";
            rows[content] = row with { Title = title, Chapter = null, FirstChapter = null, Listed = !complete.Contains(content) };
        }
        for (var index = 0; index < slices.Count; index++)
        {
            var slice = slices[index];
            if (slice.Listed && !complete.Contains(slice.ContentId)) slices[index] = slice with { Listed = false };
        }
        ApplyDefaultYomiLayout(root, series, rows, archives.Keys.ToHashSet(StringComparer.Ordinal), slices, joins.Values, volumeChapters, cancellationToken);
        foreach (var (content, chapters) in volumeChapters)
        {
            var row = rows[content];
            if (row.Listed) rows[content] = row with { Title = VolumeHeading(row.Volume!, chapters) };
        }
        return rows.Values.Select(row => equivalent.Contains(row.ContentId) ? row with { Chapter = row.FirstChapter } : row)
            .Concat(slices).ToList();
    }

    internal SimpleChapterJoin? ReadYomiSimpleJoin(Guid root, YomiVirtualChapter chapter)
    {
        var span = chapter.Span;
        var plan = ReadSimpleChapterMapping(root, chapter.Series);
        var join = plan.Joins.FirstOrDefault(item => item.Revision == span.Sequence && item.Start.Content == span.Content &&
            item.Start.Manifest == span.Manifest && item.Start.Index == span.First);
        return join is not null && VerifySimpleJoin(root, chapter.Series, join) ? join : null;
    }

    private static string ChapterHeading(string? volume, string chapter, string? title = null)
    {
        var heading = volume is null ? $"Chapter {chapter}" : $"Volume {volume} · Chapter {chapter}";
        return string.IsNullOrWhiteSpace(title) ? heading : $"{heading} — {title}";
    }

    private static string VolumeHeading(string volume, IEnumerable<string> chapters)
    {
        var labels = chapters.Select(BookNumbers.ChapterLabel).Distinct(StringComparer.Ordinal)
            .OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).ToArray();
        if (labels.Length == 0) return $"Volume {volume}";
        if (labels.Length == 1) return $"Volume {volume} · Chapter {labels[0]}";

        var ranges = new List<string>();
        for (var first = 0; first < labels.Length;)
        {
            var last = first;
            if (int.TryParse(labels[first], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                while (last + 1 < labels.Length &&
                    int.TryParse(labels[last + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var next) && next - 1 == number)
                {
                    last++;
                    number = next;
                }
            }
            ranges.Add(first == last ? labels[first] : $"{labels[first]}–{labels[last]}");
            first = last + 1;
        }
        return $"Volume {volume} · Chapters {string.Join(", ", ranges)}";
    }

    private static bool CoversYomiArchive(ReaderBook book, IEnumerable<(int First, int Count)> ranges, ReaderPageVisibility? visibility)
    {
        var covered = 0;
        var next = 0;
        if (visibility?.Manifest != book.Manifest.Fingerprint) visibility = null;
        int Visible(int first, int count) => visibility?.Count(first, count) ?? count;
        foreach (var (first, count) in ranges.OrderBy(range => range.First))
        {
            if (first == 1 && next == 0 && CoverArt.IsNamedCover(Path.GetFileName(book.Pages[0].Name))) next = 1;
            if (first < next && Visible(first, Math.Min(count, next - first)) != 0 ||
                first > next && Visible(next, first - next) != 0) return false;
            covered += Visible(first, count);
            next = Math.Max(next, first + count);
        }
        return covered > 0 && Visible(next, book.Pages.Count - next) == 0;
    }

}

internal static class YomiCatalogOrder
{
    public static MihonReleaseEntry[] Sort(IReadOnlyList<YomiCatalogRow> rows, IReadOnlyDictionary<YomiSpan, YomiVirtualChapter> assigned)
    {
        var listed = rows.Where(row => row.Listed).ToArray();
        var repeated = listed.Where(row => row.FirstChapter is not null)
            .GroupBy(row => row.FirstChapter, StringComparer.Ordinal)
            .Where(group => group.Select(row => row.Volume).Distinct().Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var alternateTitles = listed.GroupBy(row => row.Title, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return listed.OrderByDescending(row => row.Volume is null)
            .ThenByDescending(row => row.Volume is { } volume ? BookNumbers.SortKey(volume) : "", StringComparer.Ordinal)
            .ThenByDescending(row => row.FirstChapter is not null)
            .ThenByDescending(row => (row.FirstChapter ?? row.Volume) is { } label ? BookNumbers.SortKey(label) : "", StringComparer.Ordinal)
            .ThenByDescending(row => row.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.ArchiveName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Span is { } span ? assigned[span].Id : row.LayoutEntryId ?? row.ContentId, StringComparer.Ordinal)
            .Select(row => new MihonReleaseEntry(row.Span is { } span ? assigned[span].Id : row.LayoutEntryId ?? row.ContentId,
                row.ArchiveName is { } archive && archive != row.Title && alternateTitles.Contains(row.Title)
                    ? $"{row.Title} · {archive}" : row.Title, Number(row, repeated))).ToArray();
    }

    private static string? Number(YomiCatalogRow row, HashSet<string?> repeated) =>
        (row.Span is not null || row.Volume is not null || row.LayoutEntryId is not null) && repeated.Contains(row.FirstChapter)
            ? null : row.Span is not null || row.LayoutEntryId is not null ? row.FirstChapter : row.Chapter;
}
