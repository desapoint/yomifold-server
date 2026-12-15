using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record SimpleChapterRun(string File, string Content, string Manifest, int First, int Count, HiddenPageRange[] Hidden)
{
    public IEnumerable<PhysicalReleasePage> Pages() => Enumerable.Range(First, Count)
        .Where(index => !Hidden.Any(range => range.First <= index && range.Last >= index))
        .Select(index => new PhysicalReleasePage(Content, Manifest, index));
}

internal sealed record SimpleChapterStart(string File, string Content, string Manifest, string? Volume, int Index,
    string Chapter, string Absolute, string? Canonical, bool Reviewed, int? End, string? Relative = null);

internal sealed record SimpleChapterJoin(SimpleChapterStart Start, SimpleChapterRun[] Runs, SimpleChapterStart Next, string Revision)
{
    public int VisibleCount => Runs.Sum(run => run.Count - run.Hidden.Sum(range => range.Last - range.First + 1));

    public PhysicalReleasePage? Page(int index)
    {
        if (index < 0) return null;
        foreach (var run in Runs)
        {
            var count = run.Count - run.Hidden.Sum(range => range.Last - range.First + 1);
            if (index < count)
            {
                var physical = run.First + index;
                foreach (var hidden in run.Hidden)
                {
                    if (hidden.First > physical) break;
                    physical += hidden.Last - hidden.First + 1;
                }
                return new(run.Content, run.Manifest, physical);
            }
            index -= count;
        }
        return null;
    }
}

internal sealed record SimpleChapterMapping(string? Release, string[] Files, SimpleChapterStart[] Starts, SimpleChapterJoin[] Joins)
{
    public static readonly SimpleChapterMapping Empty = new(null, [], [], []);
}

internal sealed partial class BookReader
{
    private sealed record SimpleSource(CatalogEntry File, string? Volume, ReaderBook? Book);
    private readonly MemoryCache simpleChapterMappings = new(new MemoryCacheOptions { SizeLimit = 24_000 });

    internal SimpleChapterMapping ReadSimpleChapterMapping(Guid root, string series)
    {
        if (store.ReadSimpleChapterMappingRevision(root, series) is not { } revision) return SimpleChapterMapping.Empty;
        var key = (root, series, revision);
        if (simpleChapterMappings.TryGetValue<SimpleChapterMapping>(key, out var cached)) return cached!;
        var plan = store.ReadSimpleChapterMapping(root, series) ?? SimpleChapterMapping.Empty;
        simpleChapterMappings.Set(key, plan, new MemoryCacheEntryOptions
        {
            Size = Math.Max(1, plan.Files.Length + plan.Starts.Length + plan.Joins.Sum(join => join.Runs.Length)),
            SlidingExpiration = TimeSpan.FromMinutes(5),
        });
        return plan;
    }

    internal void RebuildSimpleChapterMapping(Guid root, string series, CancellationToken cancellationToken)
    {
        var generation = store.ReadChapterMappingGeneration();
        var plan = ResolveSimpleChapterMapping(root, series, cancellationToken);
        store.SaveSimpleChapterMapping(root, series, generation, plan);
    }

    internal bool VerifySimpleJoin(Guid root, string series, SimpleChapterJoin join) =>
        store.IsLayoutSource(root, series, join.Next.File, join.Next.Content) &&
        MatchesIndexedPage(join.Next.Content, join.Next.Manifest, join.Next.Index) &&
        join.Runs.All(run => store.IsLayoutSource(root, series, run.File, run.Content) &&
            MatchesIndexedPage(run.Content, run.Manifest, run.First + run.Count - 1));

    private ReaderWindowPage[] ReadSimpleWindowPages(SimpleChapterJoin join)
    {
        var key = (join.Start.Content, join.Revision);
        if (readerLayouts.TryGetValue<ReaderWindowPage[]>(key, out var cached)) return cached!;
        var pages = join.Runs.SelectMany(run => run.Pages()).Select(page => new ReaderWindowPage(null, page)).ToArray();
        readerLayouts.Set(key, pages, new MemoryCacheEntryOptions { Size = pages.Length });
        return pages;
    }

    private SimpleChapterMapping ResolveSimpleChapterMapping(Guid root, string series, CancellationToken cancellationToken)
    {
        var release = store.ReadReleaseLayouts(root, series)?.FirstOrDefault(item => item.IsDefault);
        if (release is null) return SimpleChapterMapping.Empty;
        var files = DefaultReleaseFiles(root, series, release.Id, cancellationToken);
        var chosen = release.Revision > 0 ? store.ReadReleaseLayout(root, series, release.Id, release.Revision)?.Layout.PageSequences()
            .FirstOrDefault(sequence => sequence.Node == "" && !sequence.Extra)?.Pages.Select(page => page.ContentId).Distinct().ToArray() : null;
        var chosenOrder = chosen?.Select((content, order) => (content, order))
            .ToDictionary(item => item.content, item => item.order, StringComparer.Ordinal);
        if (chosen is { Length: > 0 })
        {
            var byContent = files.ToDictionary(file => file.ContentId!, StringComparer.Ordinal);
            files = chosen.Where(byContent.ContainsKey).Select(content => byContent[content]).ToArray();
        }

        var reviews = store.ReadSeriesPageReviewSnapshots(root, series);
        var editions = store.ReadMappingEditions(root, series, files.Select(file => file.ContentId!));
        var ambiguousVolumes = chosen is not { Length: > 0 } ? files.Where(file => DefaultVolume(file) is not null)
            .GroupBy(DefaultVolume).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet() : [];
        var allStarts = new List<SimpleChapterStart>();
        var joins = new List<SimpleChapterJoin>();
        var pending = new List<SimpleChapterRun>();
        SimpleChapterStart? open = null;
        SimpleSource? previous = null;
        decimal? lastAbsolute = null;
        IReadOnlyList<ContinuityAsset>? indexed = null;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = file.ContentId!;
            var source = new SimpleSource(file, DefaultVolume(file), ReadIndexedBook(content, file.Id, root));
            if (source.Book is not { } book)
            {
                open = null;
                pending.Clear();
                previous = null;
                lastAbsolute = null;
                continue;
            }

            var adjacent = previous is not null && (chosenOrder is { Count: > 0 } &&
                chosenOrder[content] == chosenOrder[previous.File.ContentId!] + 1 ||
                chosen is not { Length: > 0 } &&
                source.Volume is not null && previous.Volume is not null && !ambiguousVolumes.Contains(source.Volume) && !ambiguousVolumes.Contains(previous.Volume) &&
                ChapterNumberingEvidence.PreviousVolume(source.Volume) == previous.Volume)
                && !string.Equals(previous.File.ContentId, content, StringComparison.Ordinal)
                && editions[content].Matches(editions[previous.File.ContentId!]);
            if (!adjacent)
            {
                open = null;
                pending.Clear();
                lastAbsolute = null;
            }
            if (source.Book.Pages.Count == 0) continue;
            indexed ??= store.ReadContinuityAssets(book.Source, Guid.Empty);
            var marks = reviews.TryGetValue(content, out var review) && review.Manifest == book.Manifest.Fingerprint ? review.Marks : [];
            var hidden = review?.Manifest == book.Manifest.Fingerprint ? review.BuildVisibility(book.Pages.Count)?.Hidden ?? [] : [];
            var verified = ReadLayoutSourceSpans(book, content, cancellationToken, indexed, includeSkippedStart: true);
            var resetPage = verified.FirstOrDefault() is { Chapter: "1" } reset ? reset.FirstPage : (int?)null;
            if (source.Volume is { } scopedVolume && marks.Any(mark => mark.Chapter is not null))
            {
                var folders = VolumeChapterDetection.ReadFolders(book.Pages.Select(page => page.Name), scopedVolume, cancellationToken)
                    .Select(range => new ChapterSpan(WindowHash($"simple-folder:{content}:{range.FirstPage}")[..32], range.Chapter,
                        scopedVolume, range.FirstPage, range.LastPage)).ToArray();
                if (folders.FirstOrDefault() is { Chapter: "1" } firstFolder) resetPage ??= firstFolder.FirstPage;
                verified = verified.Concat(folders.Where(folder => !verified.Any(span => span.FirstPage <= folder.LastPage &&
                        folder.FirstPage <= span.LastPage) && !marks.Any(mark => mark.Chapter is not null &&
                            mark.Index >= folder.FirstPage && mark.Index <= folder.LastPage)))
                    .OrderBy(span => span.FirstPage).ToArray();
            }
            var starts = ReadSimpleStarts(source, marks, verified, indexed, resetPage, lastAbsolute, open is not null);
            allStarts.AddRange(starts);

            var first = starts.FirstOrDefault();
            if (open is not null && first is not null)
            {
                AddRun(0, first.Index);
                if (pending.Count > 0 && pending.Sum(run => run.Count) <= ReleaseLayout.MaxItems)
                {
                    var runs = pending.ToArray();
                    if (runs.Any(run => run.Count > run.Hidden.Sum(range => range.Last - range.First + 1)))
                        joins.Add(new(open, runs, first, WindowHash(JsonSerializer.Serialize(runs))));
                }
                open = null;
                pending.Clear();
            }

            if (starts.LastOrDefault() is { } lastStart)
            {
                if ((lastStart.Reviewed || source.Volume == "1" || lastAbsolute is not null) &&
                    decimal.TryParse(lastStart.Absolute, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                    lastAbsolute = number;
                open = lastStart is { Reviewed: true, End: null } ? lastStart : null;
                if (open is not null) AddRun(lastStart.Index, book.Pages.Count);
            }
            else if (open is not null) AddRun(0, book.Pages.Count);
            else lastAbsolute = null;
            previous = source;

            void AddRun(int firstPage, int end)
            {
                if (end <= firstPage) return;
                HiddenPageRange[] clipped = hidden.Where(range => range.Last >= firstPage && range.First < end)
                    .Select(range => new HiddenPageRange(Math.Max(range.First, firstPage), Math.Min(range.Last, end - 1))).ToArray();
                pending.Add(new(file.Id, content, book.Manifest.Fingerprint, firstPage, end - firstPage, clipped));
            }
        }

        return new(release.Id, files.Select(file => file.Id).ToArray(), [.. allStarts], [.. joins]);
    }

    private static SimpleChapterStart[] ReadSimpleStarts(SimpleSource source, ReviewedPage[] marks, ChapterSpan[] verified,
        IReadOnlyList<ContinuityAsset> indexed, int? resetPage, decimal? lastAbsolute, bool prefixContinues)
    {
        var content = source.File.ContentId!;
        var manifest = source.Book!.Manifest.Fingerprint;
        var skipped = marks.Where(mark => mark.SkippedStart).Select(mark => mark.Index).ToHashSet();
        var knownChapters = indexed.Where(asset => asset.ContentId == content).Select(asset => asset.ChapterId).ToHashSet(StringComparer.Ordinal);
        var boundaries = new SortedDictionary<int, SimpleChapterStart>();
        foreach (var span in verified.Where(span => !skipped.Contains(span.FirstPage)))
            boundaries.TryAdd(span.FirstPage, new(source.File.Id, content, manifest, source.Volume, span.FirstPage,
                span.Chapter, span.Chapter, knownChapters.Contains(span.ChapterId) ? span.ChapterId : null, false, span.LastPage));
        foreach (var mark in marks.Where(mark => mark.Chapter is not null))
        {
            var chapter = mark.Chapter!;
            var canonical = indexed.FirstOrDefault(asset => asset.ContentId == content && asset.Chapter == chapter &&
                (source.Volume is null || asset.Volume == source.Volume))?.ChapterId;
            var detected = boundaries.GetValueOrDefault(mark.Index);
            boundaries[mark.Index] = new(source.File.Id, content, manifest, source.Volume, mark.Index, chapter, chapter, canonical, true,
                mark.ChapterEnd ?? (detected?.Chapter == chapter ? detected.End : null));
        }

        // A reset is evidence about source labels. Keep raw identities and derive the displayed absolute label.
        var first = boundaries.Values.FirstOrDefault();
        var offset = 0m;
        if (source.Volume is not (null or "1") && resetPage is not null && first is not null &&
            decimal.TryParse(first.Chapter, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var firstNumber))
        {
            if (first.Reviewed && first.Index == resetPage) offset = decimal.Floor(firstNumber) - 1;
            else if (!first.Reviewed && lastAbsolute is { } prior) offset = decimal.Floor(prior) + 1 - decimal.Floor(firstNumber);
        }
        var knownVolumeStart = source.Volume is not null && (prefixContinues || first?.Index == 0 ||
            first?.Index == 1 && CoverArt.IsNamedCover(Path.GetFileName(source.Book.Pages[0].Name)));
        var volumeNumbers = new Dictionary<decimal, int>();
        return boundaries.Values.Select(start =>
        {
            if (!decimal.TryParse(start.Chapter, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var raw)) return start;
            var absolute = start.Reviewed ? raw : raw + offset;
            var whole = decimal.Floor(absolute);
            if (!volumeNumbers.TryGetValue(whole, out var relative)) volumeNumbers.Add(whole, relative = volumeNumbers.Count + 1);
            return start with { Absolute = Format(absolute), Relative = knownVolumeStart ? Format(relative + absolute - whole) : null };
        }).ToArray();

        static string Format(decimal number) => number.ToString("0.######", CultureInfo.InvariantCulture);
    }
}
