using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record ReaderWindowRequest(string? Chapter, string? Volume, string? Release, string? Node, bool ReviewedWhole = false)
{
    public bool IsValid() => ReviewedWhole ? Chapter is null && Volume is null && Release is null && Node is null
        : (Chapter is null || BookNumbers.IsChapter(Chapter)) &&
        (Volume is null || BookNumbers.IsNumber(Volume)) &&
        (Release is null ? Node is null && Chapter is not null :
            ReleaseLayout.IsId(Release, 32) && (Node is null || ReleaseLayout.IsId(Node, 32)));
}

internal sealed record ReaderWindowPage(string? Occurrence, PhysicalReleasePage Physical);
internal sealed record ReaderWindow(string Id, string Revision, ReaderSource Source, string Anchor, ReaderWindowRequest Route,
    string Label, int First, ReaderWindowPage[] Pages, string? Canonical, ReleaseSequenceKey? Sequence, string? Segment,
    int? ReviewedLast = null, ReaderContinuation? Following = null)
{
    internal int FindPosition(ReaderWindowPage position)
    {
        var exact = Array.IndexOf(Pages, position);
        if (exact >= 0) return exact;
        exact = Array.FindIndex(Pages, page => page.Physical == position.Physical);
        if (exact >= 0) return exact;
        return ReviewedLast is { } last && position.Physical.Index >= First && position.Physical.Index <= last &&
            position.Physical.Manifest == Pages[0].Physical.Manifest && position.Physical.ContentId == Anchor
            ? ClosestVisiblePage(position.Physical.Index) : -1;
    }

    internal int ClosestVisiblePage(int position)
    {
        var index = Array.FindIndex(Pages, page => page.Physical.Index >= position);
        if (index < 0) return Pages.Length - 1;
        return index > 0 && position - Pages[index - 1].Physical.Index < Pages[index].Physical.Index - position ? index - 1 : index;
    }
}
internal sealed record ReaderWindowSegment(string Id, string Label, string? Chapter, string? Volume, int First, int Count);
internal sealed record ReaderLayoutPlan(ReleaseLayoutEdition Edition, ReaderWindowPage[] Pages, ReaderWindowSegment[] Segments);
internal sealed record MappedReading(ReadingProgress Progress, ReaderWindowPage Page, string MappingRevision);

internal sealed partial class BookReader
{
    private sealed record CachedReaderWindow(ReaderWindowState State, ReaderWindow Window);

    private readonly MemoryCache readerLayouts = new(new MemoryCacheOptions { SizeLimit = 48_000 });
    private readonly MemoryCache readerWindows = new(new MemoryCacheOptions { SizeLimit = 24_000 });

    internal ReaderWindow? ReadMappedPageWindow(Guid root, string series, string file, string content, ReaderWindowRequest request,
        string revision, CancellationToken cancellationToken)
    {
        var chapter = request.Release is null && !request.ReviewedWhole;
        var key = (root, series, file, content, request, revision);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (store.ReadReaderWindowState(root, file, content, chapter) is not { } state) return null;

            // The exact request scope was checked when the window was resolved. Check current
            // publication and mapping state on every read before reusing its page order.
            if (readerWindows.TryGetValue<CachedReaderWindow>(key, out var cached) && cached is not null && cached.State == state)
                return cached.Window;
            if (ReadMappedAnchor(root, series, content, file) is not { } anchor || anchor.Manifest.Fingerprint != state.Manifest ||
                ResolvePublishedReaderWindow(anchor, content, request, cancellationToken, null) is not { } window || window.Revision != revision)
                return null;

            // Resolution uses several reads. Retry if a write changed their inputs.
            if (store.ReadReaderWindowState(root, file, content, chapter) != state) continue;
            readerWindows.Set(key, new CachedReaderWindow(state, window), new MemoryCacheEntryOptions
            {
                Size = window.Pages.Length,
                SlidingExpiration = TimeSpan.FromMinutes(5),
            });
            return window;
        }
        return null;
    }

    internal ReaderWindow? ResolveReaderWindow(ReaderBook anchor, string content, ReaderWindowRequest request, CancellationToken cancellationToken,
        PhysicalReleasePage? switchPosition = null)
    {
        var source = anchor.Source;
        if (!request.IsValid() || !store.IsLayoutSource(source.RootId, source.SeriesKey, source.FileId, content)) return null;
        return ResolvePublishedReaderWindow(anchor, content, request, cancellationToken, switchPosition);
    }

    private ReaderWindow? ResolvePublishedReaderWindow(ReaderBook anchor, string content, ReaderWindowRequest request,
        CancellationToken cancellationToken, PhysicalReleasePage? switchPosition)
    {
        var source = anchor.Source;
        if (request.Release is { } release)
        {
            var plan = ReadReaderLayoutPlan(source, release);
            var projected = switchPosition is not null && plan is not null
                ? Array.FindIndex(plan.Pages, page => page.Physical == switchPosition) : -1;
            var segment = request.Node is null
                ? plan?.Segments.FirstOrDefault(segment => projected >= segment.First && projected < segment.First + segment.Count)
                    ?? plan?.Segments.FirstOrDefault()
                : plan?.Segments.FirstOrDefault(segment => segment.Id == request.Node);
            if (plan is null || segment is null) return null;
            var key = new ReleaseSequenceKey(source.RootId, source.SeriesKey, release, plan.Edition.Revision, null, false);
            var pageRange = plan.Pages.AsSpan(segment.First, segment.Count).ToArray();
            return new(WindowHash($"release:{release}:{segment.Id}")[..32],
                WindowHash($"{key.Id}:{key.Revision}:{segment.Id}"), source, content,
                new(segment.Chapter, segment.Volume, release, segment.Id), segment.Label, segment.First, pageRange, null, key, segment.Id);
        }

        var storedReview = store.ReadCurrentPageVisibility(content);
        var review = storedReview?.Manifest == anchor.Manifest.Fingerprint ? storedReview : null;
        if (request.ReviewedWhole)
        {
            if (review is null) return null;
            var visible = review.VisiblePages(0, anchor.Pages.Count);
            if (visible.Length == 0) return null;
            return new(WindowHash($"archive:{content}")[..32], WindowHash(review.Revision), source, content,
                request, anchor.Title, 0, PhysicalPages(visible, anchor, content), null, null, null);
        }

        var requested = BookNumbers.ChapterLabel(request.Chapter!);
        var volume = request.Volume is null ? null : BookNumbers.Canonical(request.Volume);
        var mapping = ReadSimpleChapterMapping(source.RootId, source.SeriesKey);
        var join = mapping.Joins.FirstOrDefault(item => item.Start.File == source.FileId &&
            item.Start.Manifest == anchor.Manifest.Fingerprint && item.Start.Chapter == requested &&
            (volume is null || item.Start.Volume == volume));
        if (join is not null && VerifySimpleJoin(source.RootId, source.SeriesKey, join))
        {
            var start = join.Start;
            var next = join.Next;
            var joinedPages = ReadSimpleWindowPages(join);
            var following = new ReaderContinuation(next.Content, next.File, source.RootId, source.SeriesKey,
                next.Volume, next.Chapter, false, Label: $"Chapter {next.Absolute}");
            var id = start.Canonical is { } canonical ? $"chapter:{content}:{canonical}" : $"simple-chapter:{content}:{start.Index}";
            return new(WindowHash(id)[..32], join.Revision, source, content, new(start.Chapter, start.Volume, null, null),
                $"Chapter {start.Absolute}", start.Index, joinedPages, start.Canonical, null, null, Following: following);
        }
        var spans = ReadLayoutSourceSpans(anchor, content, cancellationToken).Where(span =>
            span.Chapter == requested && (volume is null || span.Volume == volume)).ToArray();
        if (spans.Length == 0 && mapping.Starts.FirstOrDefault(start => start.File == source.FileId &&
            start.Manifest == anchor.Manifest.Fingerprint && start.Chapter == requested &&
            (volume is null || start.Volume == volume) && start.End >= start.Index && start.End < anchor.Pages.Count) is { } known)
        {
            var knownCount = known.End!.Value - known.Index + 1;
            var visible = review?.VisiblePages(known.Index, knownCount) ?? Enumerable.Range(known.Index, knownCount).ToArray();
            if (visible.Length == 0) return null;
            var id = known.Canonical is { } canonical ? $"chapter:{content}:{canonical}" : $"simple-chapter:{content}:{known.Index}";
            return new(WindowHash(id)[..32], WindowHash($"{id}:{known.Manifest}:{known.End}:{review?.Revision}"), source, content,
                new(known.Chapter, known.Volume, null, null), $"Chapter {known.Absolute}", known.Index,
                PhysicalPages(visible, anchor, content), known.Canonical, null, null);
        }
        if (spans is not [var span] || span.FirstPage < 0 || span.LastPage < span.FirstPage || span.LastPage >= anchor.Pages.Count)
            return null;
        var count = span.LastPage - span.FirstPage + 1;
        var visiblePages = review is null ? Enumerable.Range(span.FirstPage, count).ToArray() : review.VisiblePages(span.FirstPage, count);
        if (visiblePages.Length == 0) return null;
        var pages = PhysicalPages(visiblePages, anchor, content);
        var visibility = review is not null ? ":" + review.Revision : "";
        return new(WindowHash($"chapter:{content}:{span.ChapterId}")[..32],
            WindowHash($"{anchor.Manifest.Fingerprint}:{span.ChapterId}:{span.FirstPage}:{span.LastPage}{visibility}"),
            source, content, new(span.Chapter, span.Volume.Length == 0 ? null : span.Volume, null, null),
            $"Chapter {mapping.Starts.FirstOrDefault(start => start.File == source.FileId && start.Index == span.FirstPage)?.Absolute ?? span.Chapter}",
            span.FirstPage, pages, span.ChapterId, null, null,
            ReviewedLast: review is not null ? span.LastPage : null);
    }

    private static ReaderWindowPage[] PhysicalPages(IEnumerable<int> pages, ReaderBook book, string content) =>
        pages.Select(index => new ReaderWindowPage(null, new(content, book.Manifest.Fingerprint, index))).ToArray();

    internal ReaderBook? ReadMappedAnchor(Guid root, string series, string content, string file)
    {
        if (!store.IsLayoutSource(root, series, file, content)) return null;
        return ReadIndexedBook(content, file, root);
    }

    internal ArchivePage[]? ReadWindowPages(ReaderWindow window, CancellationToken cancellationToken)
    {
        var sources = store.ReadReleaseAssets(window.Source.RootId, window.Source.SeriesKey,
            window.Pages.Select(page => page.Physical.ContentId));
        var manifests = new Dictionary<string, ReaderManifest>(StringComparer.Ordinal);
        var result = new ArchivePage[window.Pages.Length];
        for (var index = 0; index < result.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = window.Pages[index].Physical;
            if (!manifests.TryGetValue(page.ContentId, out var manifest))
            {
                manifest = IndexedManifest(page.ContentId);
                if (manifest is null || !sources[page.ContentId].Any(source => SourcePresent(source, page.ContentId, cancellationToken)))
                    return null;
                manifests.Add(page.ContentId, manifest);
            }
            if (page.Manifest != manifest.Fingerprint || page.Index >= manifest.Pages.Count) return null;
            result[index] = manifest.Pages[page.Index];
        }
        return result;
    }

    internal string[]? ReadVerifiedWindowCompletions(ReaderWindow window, CancellationToken cancellationToken)
    {
        if (ReadWindowPages(window, cancellationToken) is null) return null;
        if (window.Canonical is { } canonical) return [canonical];
        if (window.Sequence is not { } key || window.Segment is null || ReadReaderLayoutPlan(window.Source, key.Release) is not { } plan ||
            plan.Edition.Revision != key.Revision) return [];
        var layout = plan.Edition.Layout;
        var portions = layout.Correspondence?.Where(item => item.Node == window.Segment).ToArray() ?? [];
        if (portions.Length == 0) return [];

        // The window check already verified the displayed occurrences. Only resolve the canonical sources claimed by this chapter.
        var occurrences = window.Pages.Select(page => page.Occurrence).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var pages = new ReleaseChapterPages(layout, window.Segment);
        var assets = store.ReadReleaseAssets(key.Root, key.Series, portions.Select(portion => portion.ContentId));
        var spans = ReadCorrespondenceSpans(portions, assets, verify: false, cancellationToken);
        return portions.Where(portion => CorrespondenceFailure(portion, pages, VerifiedSpan(portion, spans), occurrences) is null)
            .GroupBy(item => item.ChapterId, StringComparer.Ordinal)
            .Where(chapter => chapter.GroupBy(item => (item.ContentId, item.Manifest, item.SpanFirst, item.SpanLast)).Any(CoversSpan))
            .Select(chapter => chapter.Key).ToArray();
    }

    internal ReaderContinuation? NextLayoutWindow(ReaderWindow window)
    {
        if (window.Sequence is not { } key || ReadReaderLayoutPlan(window.Source, key.Release) is not { } plan ||
            plan.Edition.Revision != key.Revision) return null;
        var current = Array.FindIndex(plan.Segments, segment => segment.Id == window.Segment);
        if (current < 0 || current + 1 >= plan.Segments.Length) return null;
        var next = plan.Segments[current + 1];
        var content = plan.Pages[next.First].Physical.ContentId;
        var candidate = store.ReadReleaseAssets(key.Root, key.Series, [content])[content].FirstOrDefault();
        return new(content, candidate?.FileId ?? "", key.Root, key.Series, next.Volume, next.Chapter, false,
            key.Release, next.Id, next.Label);
    }

    private ReaderLayoutPlan? ReadReaderLayoutPlan(ReaderSource source, string release) =>
        ReadReaderLayoutPlan(source.RootId, source.SeriesKey, release);

    private ReaderLayoutPlan? ReadReaderLayoutPlan(Guid root, string series, string release)
    {
        if (store.ReadActiveReaderLayoutRevision(root, series, release) is not { } revision) return null;
        var cacheKey = (root, series, release, revision);
        if (readerLayouts.TryGetValue<ReaderLayoutPlan>(cacheKey, out var cached)) return cached;
        if (store.ReadReleaseLayout(root, series, release, revision) is not { } edition) return null;
        var flat = edition.Layout.PageSequences().FirstOrDefault(sequence => sequence.Node == "" && !sequence.Extra)?.Pages;
        if (flat is not { Count: > 0 }) return null;
        var items = edition.Layout.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var pages = flat.Select(page => new ReaderWindowPage(page.Occurrence, new(page.ContentId, page.Manifest, page.Index))).ToArray();
        var segments = new List<ReaderWindowSegment>();
        for (var start = 0; start < pages.Length;)
        {
            var item = items[pages[start].Occurrence!];
            var parent = ReaderParent(item);
            var end = start + 1;
            while (end < pages.Length && ReaderParent(items[pages[end].Occurrence!])?.Id == parent?.Id) end++;
            var chapter = parent?.Kind == "chapter" ? parent : null;
            var volume = parent?.Kind == "volume" ? parent.Label
                : chapter?.ParentId is { } volumeId ? items[volumeId].Label : null;
            var label = chapter is null ? "Additional pages" : chapter.Title is { Length: > 0 } title
                ? $"Chapter {chapter.Label} · {title}" : $"Chapter {chapter.Label}";
            segments.Add(new(chapter?.Id ?? item.Id, label, chapter?.Label, volume, start, end - start));
            start = end;
        }
        var plan = new ReaderLayoutPlan(edition, pages, [.. segments]);
        readerLayouts.Set(cacheKey, plan, new MemoryCacheEntryOptions
            { Size = edition.Layout.Items.Length, SlidingExpiration = TimeSpan.FromMinutes(10) });
        return plan;

        ReleaseLayoutItem? ReaderParent(ReleaseLayoutItem item)
        {
            var parent = item.ParentId is { } id ? items[id] : null;
            return parent is { Open: true } ? parent.ParentId is { } volume ? items[volume] : null : parent;
        }
    }

    private static string WindowHash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
