namespace MangaOrganizer.Server;

internal sealed partial class BookReader
{
    internal ReleaseLayout? ReviewReleaseCorrespondence(Guid root, string series, ReleaseLayout layout, ReleaseLayout? previous,
        CancellationToken cancellationToken)
    {
        if (layout.Correspondence is not { Length: > 0 } portions) return layout;
        var prior = previous?.Correspondence?.ToDictionary(portion => portion.Id, StringComparer.Ordinal);
        var pages = new ReleaseChapterPages(layout);
        var added = portions.Where(portion => prior?.GetValueOrDefault(portion.Id) is not { Binding: not null } old ||
            !portion.SameReview(old)).ToArray();
        var assets = store.ReadReleaseAssets(root, series, added.Select(portion => portion.ContentId));
        var spans = ReadCorrespondenceSpans(added, assets, verify: true, cancellationToken);
        var reviews = new List<ReleaseChapterPortion>(portions.Length);
        foreach (var portion in portions)
        {
            if (prior?.TryGetValue(portion.Id, out var old) == true && portion.SameReview(old) && old.Binding is not null)
            {
                reviews.Add(old);
                continue;
            }
            if (pages.Bind(portion) is not { } binding || VerifiedSpan(portion, spans) is null) return null;
            reviews.Add(portion with { Binding = binding });
        }
        return layout with { Correspondence = [.. reviews] };
    }

    internal ReleaseOverview ReadReleaseOverview(Guid root, string series, ReleaseLayoutEdition edition, CancellationToken cancellationToken,
        bool includeAssignedSources = false)
    {
        var layout = edition.Layout;
        var portions = layout.Correspondence ?? [];
        var pages = new ReleaseChapterPages(layout);
        var assigned = includeAssignedSources ? store.ReadReleaseAssignedPageCounts(root, series, edition.Id) : [];
        var sources = layout.ReferencedPages().Select(page => page.ContentId).Concat(assigned.Keys).ToHashSet(StringComparer.Ordinal);
        var assets = store.ReadReleaseAssets(root, series, sources.Concat(portions.Select(portion => portion.ContentId)));
        var available = assets.Where(group => group.Any(source => SourcePresent(source, group.Key, cancellationToken)))
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var spans = ReadCorrespondenceSpans(portions, assets, verify: false, cancellationToken);

        var manifests = available.ToDictionary(content => content, IndexedManifest, StringComparer.Ordinal);
        bool PageAvailable(PhysicalReleasePage page) =>
            manifests.GetValueOrDefault(page.ContentId) is { } manifest && manifest.Fingerprint == page.Manifest &&
            page.Index < manifest.Pages.Count;

        var availableOccurrences = layout.Items.Where(item => item.Page is { } page && PageAvailable(page))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var mappedByContent = layout.Items.Where(item => availableOccurrences.Contains(item.Id))
            .ToLookup(item => item.Page!.ContentId, StringComparer.Ordinal);
        var sourcePageCounts = sources.Where(available.Contains).ToDictionary(content => content,
            content => manifests[content]?.Pages.Count ?? assigned.GetValueOrDefault(content), StringComparer.Ordinal);
        var unassigned = sourcePageCounts.Sum(source => (source.Value ?? 0) - mappedByContent[source.Key].Count());
        var valid = new List<ReleaseChapterPortion>();
        var reviews = new List<ReleasePortionReview>(portions.Length);
        foreach (var portion in portions)
        {
            var span = VerifiedSpan(portion, spans);
            var reason = CorrespondenceFailure(portion, pages, span, availableOccurrences);
            if (reason is null) valid.Add(portion);
            reviews.Add(new(portion.Id, reason is null, reason, span?.Chapter, span?.Volume, portion.Node,
                reason is null ? new(portion.ChapterId, portion.ContentId, portion.Manifest, portion.SpanFirst,
                    portion.SpanLast, portion.First, portion.Last) : null));
        }
        var mapped = valid.SelectMany(portion => portion.Occurrences).ToHashSet(StringComparer.Ordinal);
        var volumes = layout.Items.Where(item => item.Kind == "volume").ToDictionary(item => item.Id, item => item.Label, StringComparer.Ordinal);
        var chapters = layout.Items.Where(item => item.Kind == "chapter").Select(chapter =>
        {
            var chapterPages = pages.In(chapter.Id).ToArray();
            var readable = chapterPages.Count(page => availableOccurrences.Contains(page.Id));
            var status = chapterPages.Length == 0 ? "missing" : readable == 0 ? "unavailable"
                : readable < chapterPages.Length ? "partial" : "available";
            return new ReleaseChapterOverview(chapter.Id, status, chapterPages.Length,
                chapter.Exclusive ? 0 : chapterPages.Count(page => !mapped.Contains(page.Id)), chapter.Exclusive,
                chapter.Label!, chapter.Title, chapter.ParentId is { } parent ? volumes.GetValueOrDefault(parent) : null);
        }).ToArray();

        var canonical = valid.GroupBy(portion => portion.ChapterId, StringComparer.Ordinal).ToArray();
        var covered = canonical.Count(chapter => chapter
            .GroupBy(portion => (portion.ContentId, portion.Manifest, portion.SpanFirst, portion.SpanLast))
            .Any(reference => CoversSpan(reference)));
        return new(edition.Revision, layout.Items.Count(item => item.Kind == "volume"), chapters.Length,
            layout.Items.Count(item => item.Page is not null && !item.Extra), layout.Items.Count(item => item.Extra),
            availableOccurrences.Count, unassigned, store.ReadReleaseCanonicalCount(root, series), covered, canonical.Length - covered,
            chapters, [.. reviews], sources.Count, sources.Count - sourcePageCounts.Count,
            sourcePageCounts.Count(source => source.Value is null));
    }

    private Dictionary<(string Content, string Manifest), ChapterSpan[]> ReadCorrespondenceSpans(
        IEnumerable<ReleaseChapterPortion> portions, ILookup<string, ReaderSource> assets, bool verify, CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string Content, string Manifest), ChapterSpan[]>();
        IReadOnlyList<ContinuityAsset>? continuity = null;
        foreach (var key in portions.Select(portion => (Content: portion.ContentId, portion.Manifest)).Distinct())
        {
            var source = assets[key.Content].FirstOrDefault(candidate => SourcePresent(candidate, key.Content, cancellationToken));
            if (source is null) continue;
            var book = verify ? Open(key.Content, cancellationToken, source.FileId, source.RootId, source.SeriesKey, source.RootId)
                : IndexedManifest(key.Content) is { } manifest ? new ReaderBook(source.RelativePath, manifest, source) : null;
            if (book?.Source.FileId != source.FileId || book.Manifest.Fingerprint != key.Manifest) continue;
            continuity ??= store.ReadContinuityAssets(book.Source, Guid.Empty);
            result.Add(key, ReadLayoutSourceSpans(book, key.Content, cancellationToken, continuity));
        }
        return result;
    }

    private static ChapterSpan? VerifiedSpan(ReleaseChapterPortion portion, Dictionary<(string, string), ChapterSpan[]> spans) =>
        spans.TryGetValue((portion.ContentId, portion.Manifest), out var candidates) ? candidates.FirstOrDefault(portion.Matches) : null;

    private static string? CorrespondenceFailure(ReleaseChapterPortion portion, ReleaseChapterPages pages, ChapterSpan? span,
        HashSet<string> availableOccurrences)
    {
        var binding = pages.Bind(portion);
        return binding is null || portion.Binding is not null && portion.Binding != binding ? "Release pages changed"
            : span is null ? "Canonical source or chapter span changed"
            : !portion.Occurrences.All(availableOccurrences.Contains) ? "Release pages unavailable" : null;
    }

    private static bool CoversSpan(IEnumerable<ReleaseChapterPortion> portions)
    {
        var last = -1;
        foreach (var portion in portions.OrderBy(portion => portion.First))
        {
            if (portion.First > (last < 0 ? portion.SpanFirst : last + 1)) return false;
            last = Math.Max(last, portion.Last);
            if (last == portion.SpanLast) return true;
        }
        return false;
    }
}
