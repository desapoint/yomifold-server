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
            if (store.SaveYomiCatalog(root, series, snapshot.Generation, candidate) is { } saved) return saved;
        }
        return null;
    }

    private List<YomiCatalogRow> BuildYomiCatalog(Guid root, string series, CancellationToken cancellationToken)
    {
        const int batchSize = 500;
        var rows = new Dictionary<string, YomiCatalogRow>(StringComparer.Ordinal);
        var volumes = new List<(CatalogEntry File, string? Volume)>();
        var standalone = new HashSet<string>(StringComparer.Ordinal);
        var reviewedSources = store.ReadSeriesPageReviews(root, series).Where(entry => entry.Value.Any(mark => mark.Chapter is not null))
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        for (var offset = 0; ; offset += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = store.ReadFiles(root, offset, batchSize, series, "", null, "library", includeCoverage: true);
            foreach (var file in page.Items)
            {
                if (file.ContentId is not { } content || !ArchivePages.Supports(file.Extension) || file.PageCount == 0) continue;
                var chapters = file.Coverage?.Chapters ?? [];
                var volume = file.Coverage?.Volume ?? file.Volume;
                var name = Path.GetFileNameWithoutExtension(file.RelativePath);
                var title = file.Coverage?.MultipleVolumes == true ? name
                    : file.Coverage?.WholeVolume == true && volume is not null ? $"Volume {volume}"
                    : chapters is [var chapter] ? volume is null ? $"Chapter {chapter}" : $"Vol. {volume}, Chapter {chapter}"
                    : volume is not null ? $"Volume {volume}"
                    : chapters.Length != 0 ? $"Chapters {string.Join(", ", chapters)}" : name;
                if (file.Coverage?.MultipleVolumes != true && (chapters.Length > 1 || file.Coverage?.WholeVolume == true || reviewedSources.Contains(content)))
                    volumes.Add((file, volume));
                else if (chapters.Length == 1 && file.Coverage?.MultipleVolumes != true)
                    standalone.Add(content);
                rows.TryAdd(content, new(content, title == name ? name : $"{title} · {name}", volume,
                    volume is null && file.Coverage?.MultipleVolumes != true && chapters is [var single] ? single : null,
                    chapters.OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).FirstOrDefault()));
            }
            if (page.Items.Count < batchSize || offset + page.Items.Count >= page.Total) break;
        }

        var slices = new List<YomiCatalogRow>();
        var equivalent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (file, volume) in volumes.DistinctBy(item => item.File.ContentId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = file.ContentId!;
            var alignments = store.ReadChapterAlignments(content);
            if (!reviewedSources.Contains(content) && file.Coverage?.Chapters.Length is not > 0 && !alignments.Any(item => item.ReleaseContentId == content)) continue;
            // An older database may need to index this archive once. Routine projections use the persisted manifest.
            var book = ReadIndexedBook(content, file.Id, root) ?? Open(content, cancellationToken, file.Id, root, file.SeriesKey, root);
            if (book?.Source.FileId != file.Id) continue;
            var automatic = volume is not null && !reviewedSources.Contains(content) && store.ReadManualChapterStarts(content, book.Manifest).Count == 0
                ? WholeVolumeChapters(book, content, volume, alignments, standalone, cancellationToken) : [];
            var spans = automatic.Count > 0 ? automatic.Select(item => item.Span).ToArray()
                : ReadLayoutSourceSpans(book, content, cancellationToken);
            if (spans.Length == 0) continue;
            var name = Path.GetFileNameWithoutExtension(file.RelativePath);

            var covered = spans.Length >= (file.Coverage?.Chapters.Length ?? 0) && CoversYomiArchive(book, spans);
            if (!reviewedSources.Contains(content))
            {
                if (covered) rows.Remove(content);
                else rows[content] = rows[content] with { Title = $"Full archive / additional pages · {name}", Chapter = null, FirstChapter = null };
            }
            foreach (var span in spans)
            {
                var proof = automatic.FirstOrDefault(item => item.Span == span).StandaloneId;
                var exactStandalone = proof is not null && standalone.Contains(proof) && IndexedManifest(proof) is { } existing &&
                    alignments.Any(item => item.ReleaseContentId == content && item.ChapterId == span.ChapterId &&
                        item.ChapterContentId == proof && item.Matches(proof, existing) && item.Matches(content, book.Manifest) &&
                        item.FirstPage == span.FirstPage && item.ChapterPages == span.LastPage - span.FirstPage + 1);
                if (exactStandalone) equivalent.Add(proof!);
                var source = new YomiSpan(content, span.ChapterId, book.Manifest.Fingerprint, span.FirstPage, span.LastPage - span.FirstPage + 1);
                var label = string.IsNullOrEmpty(span.Volume) ? $"Chapter {span.Chapter}" : $"Vol. {span.Volume}, Chapter {span.Chapter}";
                slices.Add(new(content, $"{label} · {name}", string.IsNullOrEmpty(span.Volume) ? null : span.Volume, null,
                    span.Chapter, source, Listed: !exactStandalone));
            }
        }
        return rows.Values.Select(row => equivalent.Contains(row.ContentId) ? row with { Chapter = row.FirstChapter } : row)
            .Concat(slices).ToList();
    }

    private static bool CoversYomiArchive(ReaderBook book, ChapterSpan[] spans)
    {
        var next = spans[0].FirstPage == 1 && CoverArt.IsNamedCover(Path.GetFileName(book.Pages[0].Name)) ? 1 : 0;
        foreach (var span in spans)
        {
            if (span.FirstPage != next) return false;
            next = span.LastPage + 1;
        }
        return next == book.Pages.Count;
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
        var volumeOrder = listed.All(row => row.Volume is not null);
        return listed.OrderByDescending(row => volumeOrder && row.Volume is { } volume ? BookNumbers.SortKey(volume) : "", StringComparer.Ordinal)
            .ThenByDescending(row => row.FirstChapter is not null)
            .ThenByDescending(row => (row.FirstChapter ?? row.Volume) is { } label ? BookNumbers.SortKey(label) : "", StringComparer.Ordinal)
            .ThenByDescending(row => row.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Span is { } span ? assigned[span].Id : row.ContentId, StringComparer.Ordinal)
            .Select(row => new MihonReleaseEntry(row.Span is { } span ? assigned[span].Id : row.ContentId, row.Title,
                Number(row, repeated))).ToArray();
    }

    private static string? Number(YomiCatalogRow row, HashSet<string?> repeated) =>
        (row.Span is not null || row.Volume is not null) && repeated.Contains(row.FirstChapter)
            ? null : row.Span is not null ? row.FirstChapter : row.Chapter;
}
