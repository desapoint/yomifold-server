using System.Diagnostics;
using MangaOrganizer.Server;

internal static class ScanReuseRegression
{
    // The former scan staging call sequence. Retain as a test oracle only;
    // production has a single naming projection and no legacy switch.
    private static (string Key, string? Title, string? Volume, string? Chapter,
        (string Key, string Title, string Chapter)? CreatorRelease,
        (string Stem, string Title, string? BareChapter)? LocalName) PreviousScanName(string path, string root)
    {
        var title = SeriesSuggestions.CandidateTitle(path, root);
        var key = SeriesSuggestions.Key(path, title);
        var context = SeriesSuggestions.SeriesContext(path, root);
        var hints = BookNumbers.FromPath(path, knownSeriesTitle: context);
        var creator = hints.Volume is null && hints.Chapter is null &&
            (context is null || title is null || SeriesSuggestions.Normalize(title) != SeriesSuggestions.Normalize(context))
            ? SeriesSuggestions.NumberedCreatorRelease(path) : null;
        var chapter = hints.Chapter ?? (creator is null && context is not null && title is not null &&
            SeriesSuggestions.Normalize(title) == SeriesSuggestions.Normalize(context)
            ? SeriesSuggestions.ChapterForSelectedTitle(path, context) : null);
        return (key, title, hints.Volume, chapter, creator, SeriesSuggestions.FolderChapterName(path, hints, context));
    }

    private static CoverOrder PreviousCoverOrder(string path, string? title)
    {
        var numbers = BookNumbers.FromPath(path, useRangeStart: true, knownSeriesTitle: title);
        var volume = CoverOrder.Parse(numbers.Volume);
        var chapterLabel = numbers.Chapter ?? (title is null ? null : SeriesSuggestions.ChapterForSelectedTitle(path, title));
        var chapter = CoverOrder.ParseChapter(chapterLabel);
        var editionUnit = CoverOrder.Parse(ReleaseNameParser.EditionUnitForOrdering(path, title));
        return new(volume ?? editionUnit ?? chapter ?? decimal.MaxValue, volume.HasValue || editionUnit.HasValue ? chapter ?? -1 : -1,
            chapterLabel is null ? "" : BookNumbers.SortKey(chapterLabel));
    }

    private static ArchiveCoverOrder PreviousArchiveCoverOrder(string path, string? title, string? volumeHint,
        string? chapterHint, string? manualVolume, string[][] assigned, string? inferredVolume, string[] inferred)
    {
        var filename = BookNumbers.FromPath(path, useRangeStart: true, knownSeriesTitle: title);
        var volume = CoverOrder.Parse(manualVolume ?? volumeHint ?? filename.Volume);
        if (assigned.Length > 0)
        {
            var assignedChapter = assigned.Select(pair => pair[1]).Where(label => !string.IsNullOrEmpty(label))
                .OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).FirstOrDefault();
            return new(assigned.Select(pair => CoverOrder.Parse(pair[0])).Min() ?? volume,
                CoverOrder.ParseChapter(assignedChapter),
                assigned.Length > 1 || volume.HasValue && filename.Chapter is null && chapterHint is null)
                { ChapterSortKey = assignedChapter is null ? "" : BookNumbers.SortKey(assignedChapter) };
        }
        if (manualVolume is not null) return new(volume, null, true);
        if (inferred.Length > 0)
        {
            var inferredChapter = inferred.OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).First();
            return new(CoverOrder.Parse(inferredVolume) ?? volume, CoverOrder.ParseChapter(inferredChapter), true)
                { ChapterSortKey = BookNumbers.SortKey(inferredChapter) };
        }
        var chapterLabel = chapterHint ?? filename.Chapter ??
            (volume.HasValue || title is null ? null : SeriesSuggestions.ChapterForSelectedTitle(path, title));
        var chapter = CoverOrder.ParseChapter(chapterLabel);
        return new(volume, chapter, volume.HasValue && chapter is null)
        {
            ChapterSortKey = chapterLabel is null ? "" : BookNumbers.SortKey(chapterLabel),
            EditionUnit = volume is null ? CoverOrder.Parse(ReleaseNameParser.EditionUnitForOrdering(path, title)) : null
        };
    }

    public static void Run()
    {
        string[] paths =
        [
            "Harbor Tale.cbz", "Harbor Tale 001.cbz", "Harbor Tale/Harbor Tale 001.cbz",
            "Harbor Tale 1-3.cbz", "Harbor Tale 020#1.cbz",
            "[Fixture Creator] Harbor Tale 2.cbz", "[Fixture Creator (Alias)] Harbor Tale 3.cbz",
            "(C101) [Fixture Creator] Harbor Tale.cbz", "[Group] [Group] Harbor Tale Ch.1.cbz",
            "Harbor Tale/Vol.02/Ch.006.050 - 15-Year Lie.cbz", "Vol.9/Ch.7 (v02).cbz",
            "Harbor Tale/Ch.7 Part 10.cbz", "Harbor Tale/Ch.7.1 Part 2.cbz", "Harbor Tale/020#1.cbz",
            "Harbor Tale/c001-011 (v01).cbz", "Harbor Tale/Vol.1-3 Ch.1-30.cbz",
            "Harbor Tale/Vol.2/Ch.5-2.cbz", "Harbor Tale/Vol.2/Ch.1.2.3.cbz",
            "Harbor Tale/Ch.001 - [Season 1] Ep.0.cbz", "Harbor Tale/[Season 1] Ep.3.cbz",
            "Harbor Tale/Omnibus 01.cbz", "Harbor Tale Collector's Edition/Vol.1.cbz",
            "Harbor Tale C37v2.cbr", "Harbor Tale/Extra - Afterword.cbz",
            "Harbor Tale/Harbor Tale 1 (2021) (Digital).cbz", "Harbor Tale/Ch.0.cbz",
            "12 Years Apart/12 Years Apart 001.cbz", "Kaiju No. 8/Kaiju No. 8.cbz",
            "日本語/Tome 02/Chapitre 006.050 — 3 Étoiles.cbz",
            "Outer 2/Outer 2 Extra/Outer 2 Extra 01.cbz", "Manga/Harbor Tale (2020-2025)/001.cbz",
            "Harbor Tale/Vol.1-5/Ch.3.cbz", "Harbor Tale/Vol.2/Chapter 8.cbz",
            // The scanner already appends .cbz to loose-image naming paths.
            "Harbor Tale/Loose Chapter 8.cbz", "001.cbz", "Volumes/Ch.1.cbz",
            "Harbor Tale/Ch." + new string('9', 5000) + ".cbz",
            "Ch." + new string('9', 32769) + ".cbz"
        ];
        string[] roots = ["library", "Harbor Tale", "Vol.02", "12 Years Apart", "Library/Harbor Tale", "Library/"];
        var checkedNames = 0;
        var checkedCovers = 0;
        foreach (var path in paths)
        {
            foreach (var root in roots)
            {
                var previous = PreviousScanName(path, root);
                var current = SeriesSuggestions.ScanName(path, root);
                if (!previous.Equals(current))
                    throw new InvalidOperationException($"Scan naming differs for {root}/{path}: {previous} vs {current}");
                checkedNames++;
            }

            foreach (var title in new string?[] { null, "Harbor Tale", "12 Years Apart", "Outer 2", "Kaiju No. 8" })
            {
                if (PreviousCoverOrder(path, title) != CoverOrder.ForFile(path, title))
                    throw new InvalidOperationException("Cover ordering differs: " + path);
                checkedCovers++;
                void Archive(string? volume, string? chapter, string? manual, string[][] assigned, string? inferredVolume, string[] inferred)
                {
                    if (PreviousArchiveCoverOrder(path, title, volume, chapter, manual, assigned, inferredVolume, inferred) !=
                        ArchiveCoverOrder.ForFile(path, title, volume, chapter, manual, assigned, inferredVolume, inferred))
                        throw new InvalidOperationException("Archive cover ordering differs: " + path);
                    checkedCovers++;
                }
                Archive(null, null, null, [], null, []);
                Archive("2", "6.05", null, [], null, []);
                Archive(null, null, "4", [], null, []);
                Archive(null, null, null, [["2", "7.1 Part 10"], ["2", "7.1 Part 2"]], null, []);
                Archive(null, null, null, [], "3", ["6.5", "6.05"]);
            }
        }
        Console.WriteLine($"Parser reuse parity: {checkedNames} scan projections, {checkedCovers} cover projections passed.");

        // Generated names; no private media or path inventory. Preserve
        // the original nesting and root contexts, including flat/no-title
        // cases. Exclude deliberately oversized inputs from timing.
        const int count = 10870;
        var normalPaths = paths[..^2];
        var workload = Enumerable.Range(0, count).Select(i =>
        {
            var title = "Harbor Tale Fixture " + i / normalPaths.Length;
            return (Path: normalPaths[i % normalPaths.Length].Replace("Harbor Tale", title, StringComparison.Ordinal),
                Root: roots[i % roots.Length].Replace("Harbor Tale", title, StringComparison.Ordinal));
        }).ToArray();

        (double Milliseconds, long Bytes, int Checksum) Measure(bool reuse)
        {
            var timer = new Stopwatch();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var checksum = 0;
            timer.Start();
            foreach (var (path, root) in workload)
            {
                var value = reuse ? SeriesSuggestions.ScanName(path, root) : PreviousScanName(path, root);
                checksum = unchecked(checksum * 31 + value.GetHashCode());
            }
            timer.Stop();
            return (timer.Elapsed.TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocated, checksum);
        }

        // Validate every workload item, not only an aggregate checksum.
        foreach (var (path, root) in workload)
            if (!PreviousScanName(path, root).Equals(SeriesSuggestions.ScanName(path, root)))
                throw new InvalidOperationException("Workload parity differs: " + path);

        _ = Measure(false);
        _ = Measure(true);
        var previousTimes = new List<double>();
        var currentTimes = new List<double>();
        var previousBytes = new List<long>();
        var currentBytes = new List<long>();
        for (var round = 0; round < 3; round++)
        {
            var first = Measure(round % 2 != 0);
            var second = Measure(round % 2 == 0);
            var previous = round % 2 == 0 ? first : second;
            var current = round % 2 == 0 ? second : first;
            if (previous.Checksum != current.Checksum) throw new InvalidOperationException("Benchmark projection differs.");
            previousTimes.Add(previous.Milliseconds);
            currentTimes.Add(current.Milliseconds);
            previousBytes.Add(previous.Bytes);
            currentBytes.Add(current.Bytes);
            Console.WriteLine(FormattableString.Invariant($"Parser reuse workload {round + 1}: {count} names; previous {previous.Milliseconds:F2} ms / {previous.Bytes} bytes; reuse {current.Milliseconds:F2} ms / {current.Bytes} bytes."));
        }
        Console.WriteLine(FormattableString.Invariant($"Parser reuse median: previous {previousTimes.Order().ElementAt(1):F2} ms / {previousBytes.Order().ElementAt(1)} bytes; reuse {currentTimes.Order().ElementAt(1):F2} ms / {currentBytes.Order().ElementAt(1)} bytes; same-process naming-only comparison."));
    }
}
