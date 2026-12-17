using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed partial class BookReader
{
    private readonly MemoryCache alignmentCache = new(new MemoryCacheOptions { SizeLimit = 512 });
    private const int MaxComparisons = 12;
    private const int MaxChapterPages = 160;
    private const int MaxReleasePages = 1400;
    private const long MaxVerificationBytes = 96L * 1024 * 1024;

    internal bool HasManifestChapterFolders(string contentId) =>
        CachedManifest(contentId)?.Pages.Take(2).Any(page => VolumeChapterDetection.ReadChapterFolder(page.Name, null, out _) is not null) == true;

    public ReaderContinuity ReadContinuity(ReaderBook book, string contentId, Guid owner, string? requestedChapter,
        string? requestedVolume, string? fromContent, int? fromPage, CancellationToken cancellationToken, bool discover = true,
        string? fromManifest = null, bool resolvePosition = true, IReadOnlyList<ContinuityAsset>? indexedAssets = null,
        IReadOnlyList<ChapterAlignment>? indexedAlignments = null)
    {
        var existing = indexedAlignments ?? store.ReadChapterAlignments(contentId);
        if (!discover && !resolvePosition && existing.Count == 0 && !HasManifestChapterFolders(contentId)) return new(null, []);
        var assets = indexedAssets ?? store.ReadContinuityAssets(book.Source, owner);
        var target = assets.Where(asset => asset.ContentId == contentId).ToArray();
        if (target.Length == 0) return new(null, []);

        var manualEntry = resolvePosition && fromContent is null && requestedChapter is not null
            ? ReviewedChapterEntry(book, contentId, requestedChapter, requestedVolume)
                ?? ManualChapterEntry(book, contentId, target, requestedChapter, requestedVolume) : null;
        var targetIds = target.Select(asset => asset.ChapterId).ToHashSet(StringComparer.Ordinal);
        var otherAssets = assets.Where(asset => asset.ContentId != contentId && targetIds.Contains(asset.ChapterId)).ToArray();
        var targetsByChapter = target.ToDictionary(asset => asset.ChapterId, StringComparer.Ordinal);
        var siblings = new Dictionary<string, ReaderBook?>(StringComparer.Ordinal);

        ReaderBook? OpenSibling(ContinuityAsset other)
        {
            if (siblings.TryGetValue(other.ContentId, out var sibling)) return sibling;
            sibling = Open(other.ContentId, cancellationToken, other.FileId, book.Source.RootId, other.SeriesKey, book.Source.RootId);
            if (sibling?.Source.FileId != other.FileId) sibling = null;
            siblings.Add(other.ContentId, sibling);
            return sibling;
        }

        if (discover && manualEntry is null)
        {
            var ordered = otherAssets.OrderByDescending(asset => asset.ContentId == fromContent)
                .ThenByDescending(asset => asset.Chapter == requestedChapter && (requestedVolume is null || asset.Volume == requestedVolume))
                .ThenByDescending(asset => asset.SavedAt);
            var remaining = MaxVerificationBytes;
            var comparisons = 0;
            foreach (var other in ordered.Where(asset => asset.WholeChapter || targetsByChapter[asset.ChapterId].WholeChapter))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var here = targetsByChapter[other.ChapterId];
                var targetIsChapter = here.WholeChapter && (!other.WholeChapter || string.CompareOrdinal(contentId, other.ContentId) < 0);
                var chapterId = targetIsChapter ? contentId : other.ContentId;
                var releaseId = targetIsChapter ? other.ContentId : contentId;
                var cachedSibling = CachedManifest(other.ContentId);
                if (existing.Any(item => item.ChapterId == other.ChapterId && item.ChapterContentId == chapterId && item.ReleaseContentId == releaseId &&
                    item.Matches(contentId, book.Manifest) && (cachedSibling is null || item.Matches(other.ContentId, cachedSibling)))) continue;
                if (cachedSibling is not null && alignmentCache.TryGetValue(AlignmentKey(cachedSibling), out _)) continue;
                if (comparisons++ == MaxComparisons) break;
                if (OpenSibling(other) is not { } sibling) continue;
                var key = AlignmentKey(sibling.Manifest);
                if (alignmentCache.TryGetValue(key, out _)) continue;
                var chapterBook = targetIsChapter ? book : sibling;
                var volumeBook = targetIsChapter ? sibling : book;
                var offset = FindVerifiedChapter(chapterId, chapterBook, releaseId, volumeBook, cancellationToken, ref remaining);
                if (offset is { } verified)
                    store.SaveChapterAlignment(new(other.ChapterId, chapterId, releaseId, chapterBook.Pages.Count, volumeBook.Pages.Count, verified,
                        chapterBook.Manifest.Fingerprint, volumeBook.Manifest.Fingerprint));
                else if (remaining > 0)
                    alignmentCache.Set(key, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
                if (remaining <= 0) break;

                (string, string, string, string, string) AlignmentKey(ReaderManifest siblingManifest) =>
                    (other.ChapterId, chapterId, releaseId, book.Manifest.Fingerprint, siblingManifest.Fingerprint);
            }
            existing = store.ReadChapterAlignments(contentId);
        }

        var scoped = existing.Where(alignment => targetIds.Contains(alignment.ChapterId) &&
            otherAssets.Any(asset => asset.ChapterId == alignment.ChapterId && asset.ContentId ==
                (alignment.ChapterContentId == contentId ? alignment.ReleaseContentId : alignment.ChapterContentId)) &&
            alignment.Matches(contentId, book.Manifest)).ToArray();
        var folderSpans = FolderChapterSpans(book, target, cancellationToken);
        var spans = scoped.Select(alignment =>
        {
            var here = targetsByChapter[alignment.ChapterId];
            var first = alignment.ChapterContentId == contentId ? 0 : alignment.FirstPage;
            return new ChapterSpan(here.ChapterId, here.Chapter, here.Volume, first, first + alignment.ChapterPages - 1);
        }).Concat(folderSpans).Distinct().ToArray();
        var verifiedSpans = spans.Where(span => !spans.Any(other => other != span &&
            (other.ChapterId == span.ChapterId || other.FirstPage <= span.LastPage && other.LastPage >= span.FirstPage)))
            .OrderBy(span => span.FirstPage).ToArray();
        if (!resolvePosition) return new(null, verifiedSpans);
        var discoveryPending = !discover && manualEntry is null && otherAssets.Any(other =>
            (other.WholeChapter || targetsByChapter[other.ChapterId].WholeChapter) && !scoped.Any(alignment =>
                alignment.ChapterId == other.ChapterId && (alignment.ChapterContentId == other.ContentId ||
                    alignment.ReleaseContentId == other.ContentId)));

        var targetSaved = target[0];
        if (manualEntry is { } manual)
        {
            var savedInManualChapter = targetSaved.SavedAt is not null &&
                (targetSaved.SavedManifest is null || targetSaved.SavedManifest == book.Manifest.Fingerprint) &&
                targetSaved.SavedPage >= manual.FirstPage && targetSaved.SavedPage <= manual.LastPage;
            return new(null, verifiedSpans, savedInManualChapter ? null : manual.FirstPage);
        }

        var scopedChapters = verifiedSpans.Where(span => span.Chapter == requestedChapter &&
            (requestedVolume is null || span.Volume == requestedVolume)).ToArray();
        var requested = scopedChapters is [var single] ? single : null;
        if (requested is null && requestedChapter is not null &&
            IndexedChapterEntry(book, contentId, target, requestedChapter, requestedVolume, spans) is { } entry)
        {
            var savedAtEntry = targetSaved.SavedAt is not null && targetSaved.SavedPage >= entry.FirstPage &&
                targetSaved.SavedPage <= entry.LastPage;
            return new(null, verifiedSpans, savedAtEntry ? null : entry.FirstPage, discoveryPending);
        }

        var matched = new List<(ReaderResumePosition Position, ContinuityAsset Source, ChapterAlignment Alignment, bool Explicit)>();
        foreach (var alignment in scoped)
        {
            var span = Array.Find(verifiedSpans, item => item.ChapterId == alignment.ChapterId);
            if (span is null || requestedChapter is not null && span != requested) continue;
            var weAreChapter = alignment.ChapterContentId == contentId;
            var sourceId = weAreChapter ? alignment.ReleaseContentId : alignment.ChapterContentId;
            var other = Array.Find(otherAssets, asset => asset.ContentId == sourceId && asset.ChapterId == alignment.ChapterId);
            if (other is null) continue;
            var explicitSwitch = fromContent == sourceId && fromPage.HasValue;
            if (fromContent is not null && !explicitSwitch) continue;
            var sourcePages = weAreChapter ? alignment.ReleasePages : alignment.ChapterPages;
            var page = explicitSwitch ? fromPage!.Value : other.SavedPage;
            if (page < 0 || page >= sourcePages || !explicitSwitch && (other.SavedAt is null ||
                other.SavedPageCount != sourcePages || other.SavedAt <= targetSaved.SavedAt && requested is null))
                continue;
            var relative = page - (weAreChapter ? alignment.FirstPage : 0);
            if (relative >= 0 && relative < alignment.ChapterPages)
                matched.Add((new(span.FirstPage + relative, explicitSwitch ? null : other.ScrollOffset), other, alignment, explicitSwitch));
        }
        var savedInChapter = requested is not null && targetSaved.SavedAt is not null &&
            targetSaved.SavedPage >= requested.FirstPage && targetSaved.SavedPage <= requested.LastPage;
        var projected = matched.Where(item => item.Explicit || !savedInChapter || item.Source.SavedAt > targetSaved.SavedAt)
            .Where(item => item.Explicit && fromManifest is null ||
                (item.Explicit ? fromManifest : item.Source.SavedManifest) == item.Alignment.ManifestFor(item.Source.ContentId))
            .OrderByDescending(item => item.Explicit).ThenByDescending(item => item.Source.SavedAt).Take(MaxComparisons)
            .FirstOrDefault(item => OpenSibling(item.Source) is { } opened && item.Alignment.Matches(item.Source.ContentId, opened.Manifest)).Position;
        return new(projected ?? (requested is not null && !savedInChapter ? new(requested.FirstPage) : null), verifiedSpans,
            DiscoveryPending: discoveryPending, VerifiedSwitch: projected is not null && fromContent is not null && fromManifest is not null);
    }

    internal ChapterSpan[] ReadLayoutSourceSpans(ReaderBook book, string content, CancellationToken cancellationToken,
        IReadOnlyList<ContinuityAsset>? indexedAssets = null, bool includeSkippedStart = false,
        IReadOnlyList<ChapterAlignment>? indexedAlignments = null)
    {
        var assets = indexedAssets ?? store.ReadContinuityAssets(book.Source, Guid.Empty);
        var expected = assets.Where(asset => asset.ContentId == content).ToArray();
        if (expected.Length == 0) return [];
        var reviewed = store.ReadReviewedChapterPages(content, book.Manifest.Fingerprint, out var skippedStart);
        if (includeSkippedStart) skippedStart = false;
        if (expected is [var chapter] && chapter.WholeChapter && reviewed.Length == 0 && !skippedStart)
            return [new(chapter.ChapterId, chapter.Chapter, chapter.Volume, 0, book.Pages.Count - 1)];

        var starts = expected.Length > 1 ? store.ReadManualChapterStarts(content, book.Manifest) : [];
        if (reviewed.Length == 0 && !skippedStart && expected.Length > 1 && expected.All(asset => starts.TryGetValue(asset.ChapterId, out var page) &&
            page >= 0 && page < book.Pages.Count) && expected.Select(asset => starts[asset.ChapterId]).Distinct().Count() == expected.Length)
        {
            var ordered = expected.OrderBy(asset => starts[asset.ChapterId]).ToArray();
            return ordered.Select((asset, index) => new ChapterSpan(asset.ChapterId, asset.Chapter, asset.Volume,
                starts[asset.ChapterId], (index + 1 < ordered.Length ? starts[ordered[index + 1].ChapterId] : book.Pages.Count) - 1)).ToArray();
        }
        var spans = ReadContinuity(book, content, Guid.Empty, null, null, null, null, cancellationToken,
            discover: false, resolvePosition: false, indexedAssets: assets, indexedAlignments: indexedAlignments).Chapters.ToList();
        if (spans.Count != expected.Length && store.ReadReaderArchiveExtraction(book.Source, content) is { } extraction)
        {
            foreach (var asset in expected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (spans.Any(span => span.ChapterId == asset.ChapterId)) continue;
                if (IndexedChapterEntry(book, content, expected, asset.Chapter, asset.Volume, [.. spans], extraction) is { } range)
                    spans.Add(new(asset.ChapterId, asset.Chapter, asset.Volume, range.FirstPage, range.LastPage));
            }
        }
        foreach (var mark in reviewed)
        {
            var matches = expected.Where(asset => asset.Chapter == mark.Chapter && (mark.Volume.Length == 0 || asset.Volume == mark.Volume)).ToArray();
            if (matches is not [var asset]) continue;
            var established = spans.FirstOrDefault(span => span.ChapterId == asset.ChapterId && span.FirstPage == mark.First);
            spans.RemoveAll(span => span.ChapterId == asset.ChapterId);
            if ((mark.Last ?? established?.LastPage) is { } last)
            {
                spans.RemoveAll(span => span.FirstPage <= last && span.LastPage >= mark.First);
                spans.Add(new(asset.ChapterId, asset.Chapter, asset.Volume, mark.First, last));
            }
        }
        return spans.Where(span => !skippedStart || span.FirstPage != 0).OrderBy(span => span.FirstPage).ToArray();
    }

    internal ArchivePageSpan? ReviewedChapterEntry(ReaderBook book, string content, string chapter, string? volume)
    {
        var matches = store.ReadReviewedChapterPages(content, book.Manifest.Fingerprint, out _).Where(mark =>
            mark.Chapter == chapter && (volume is null || mark.Volume.Length == 0 || mark.Volume == volume)).ToArray();
        return matches is [var entry] ? new(entry.First, entry.Last ?? entry.First) : null;
    }

    private ArchivePageSpan? ManualChapterEntry(ReaderBook book, string contentId, ContinuityAsset[] expected,
        string chapter, string? volume)
    {
        if (expected.Length < 2) return null;
        var matches = expected.Where(asset => asset.Chapter == chapter && (volume is null || asset.Volume == volume)).ToArray();
        if (matches is not [var selected]) return null;

        var starts = store.ReadManualChapterStarts(contentId, book.Manifest);
        if (!starts.TryGetValue(selected.ChapterId, out var first) || first < 0 || first >= book.Pages.Count) return null;

        // A partial map supplies entry points only. It cannot safely locate a previous position between chapters.
        var last = first;
        if (expected.All(asset => starts.TryGetValue(asset.ChapterId, out var page) && page >= 0 && page < book.Pages.Count))
            last = expected.Select(asset => starts[asset.ChapterId]).Where(page => page > first).DefaultIfEmpty(book.Pages.Count).Min() - 1;
        return new(first, last);
    }

    private ArchivePageSpan? IndexedChapterEntry(ReaderBook book, string contentId, ContinuityAsset[] expected,
        string chapter, string? requestedVolume, ChapterSpan[] verified, ArchiveExtractionEvidence? indexed = null)
    {
        var matches = expected.Where(asset => asset.Chapter == chapter && !asset.WholeChapter && asset.Volume.Length > 0 &&
            (requestedVolume is null || asset.Volume == requestedVolume)).ToArray();
        if (matches is not [var selected] || expected.Any(asset => asset.Volume != selected.Volume) ||
            (indexed ?? store.ReadReaderArchiveExtraction(book.Source, contentId)) is not
                { State: ArchiveExtractionState.Complete, Structure: { } structure } extraction ||
            extraction.PageCount != book.Pages.Count) return null;

        // The extraction and live manifest are both derived from the verified content and page-order revision.
        // A folder can also carry its volume in any ancestor, even when the chapter label has no volume.
        var otherVolumeFolders = extraction.Folders.Where(folder => HasOtherVolume(folder.Numbering, selected.Volume))
            .Select(folder => folder.Path + "/").ToArray();
        var candidates = new List<ArchivePageSpan>();
        foreach (var folder in extraction.Folders)
        {
            if (folder.FirstPage is not { } first || folder.LastPage is not { } last ||
                ArchiveStructureExtractor.SingleChapter(folder.Numbering) != chapter) continue;
            var prefix = folder.Path + "/";
            if (otherVolumeFolders.Any(other => prefix.StartsWith(other, StringComparison.Ordinal)) ||
                !book.Pages[first].Name.StartsWith(prefix, StringComparison.Ordinal) ||
                !book.Pages[last].Name.StartsWith(prefix, StringComparison.Ordinal)) return null;
            candidates.Add(new(first, last));
        }

        foreach (var label in structure.PageLabels)
        {
            if (ArchiveStructureExtractor.SingleChapter(label.Numbering) != chapter) continue;
            if (HasOtherVolume(label.Numbering, selected.Volume) ||
                otherVolumeFolders.Any(other => label.Path.StartsWith(other, StringComparison.Ordinal)) ||
                book.Pages[label.Span.FirstPage].Name != label.Path) return null;
            candidates.Add(label.Span);
        }

        return candidates.Distinct().ToArray() is [var only] && !verified.Any(span => span.ChapterId == selected.ChapterId ||
            span.FirstPage <= only.LastPage && span.LastPage >= only.FirstPage) ? only : null;
    }

    private static bool HasOtherVolume(ParsedReleaseName numbering, string volume) =>
        numbering.Claims.Any(claim => claim.Kind == NumberingKind.Volume && claim.Confidence == NumberingConfidence.Explicit &&
            claim.Label is { } label && label.Value != volume);

    private static ChapterSpan[] FolderChapterSpans(ReaderBook book, ContinuityAsset[] expected, CancellationToken cancellationToken)
    {
        if (expected.Length == 0 || expected[0].Volume.Length == 0 ||
            expected.Any(asset => asset.WholeChapter || asset.Volume != expected[0].Volume)) return [];

        var volume = expected[0].Volume;
        var ranges = VolumeChapterDetection.ReadFolders(book.Pages.Select(page => page.Name), volume, cancellationToken);
        if (ranges.Count != expected.Length) return [];
        var byChapter = ranges.ToDictionary(range => range.Chapter, StringComparer.Ordinal);
        var spans = new List<ChapterSpan>(ranges.Count);
        foreach (var chapter in expected)
        {
            if (!byChapter.TryGetValue(chapter.Chapter, out var range)) return [];
            spans.Add(new(chapter.ChapterId, chapter.Chapter, volume, range.FirstPage, range.LastPage));
        }
        return spans.OrderBy(span => span.FirstPage).ToArray();
    }

    internal IReadOnlyList<(ChapterSpan Span, string? StandaloneId)> WholeVolumeChapters(ReaderBook book, string contentId,
        string volume, IReadOnlyList<ContinuityAsset> assets, IReadOnlyList<ChapterAlignment> verified,
        IReadOnlySet<string> standalone, CancellationToken cancellationToken)
    {
        var expected = assets.Where(asset => asset.ContentId == contentId).ToArray();
        if (expected.Length == 0 || expected.Any(asset => asset.Volume != volume)) return [];
        var aligned = AlignedVolumeChapters(book, contentId, verified, standalone, expected);
        if (aligned.Count > 0) return aligned;

        var spans = FolderChapterSpans(book, expected, cancellationToken);
        return spans.Select(span =>
        {
            var match = verified.FirstOrDefault(item => item.ReleaseContentId == contentId && item.ChapterId == span.ChapterId &&
                item.Matches(contentId, book.Manifest) && item.FirstPage == span.FirstPage &&
                item.ChapterPages == span.LastPage - span.FirstPage + 1 && standalone.Contains(item.ChapterContentId));
            return (span, match?.ChapterContentId);
        }).ToArray();
    }

    private static IReadOnlyList<(ChapterSpan Span, string? StandaloneId)> AlignedVolumeChapters(ReaderBook book, string contentId,
        IReadOnlyList<ChapterAlignment> verified, IReadOnlySet<string> standalone, ContinuityAsset[] expected)
    {
        var expectedIds = expected.Select(chapter => chapter.ChapterId).ToHashSet(StringComparer.Ordinal);
        var alignments = verified.Where(item => item.ReleaseContentId == contentId && item.Matches(contentId, book.Manifest) && expectedIds.Contains(item.ChapterId))
            .GroupBy(item => item.ChapterId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var chapters = new List<(ChapterSpan Span, string? StandaloneId)>();
        foreach (var chapter in expected)
        {
            if (!alignments.TryGetValue(chapter.ChapterId, out var candidates) ||
                candidates.Select(item => (item.FirstPage, item.ChapterPages)).Distinct().Count() != 1) return [];
            var chosen = candidates.FirstOrDefault(item => standalone.Contains(item.ChapterContentId)) ?? candidates[0];
            chapters.Add((new(chapter.ChapterId, chapter.Chapter, chapter.Volume, chosen.FirstPage,
                chosen.FirstPage + chosen.ChapterPages - 1), chosen.ChapterContentId));
        }
        chapters.Sort((left, right) => left.Span.FirstPage.CompareTo(right.Span.FirstPage));

        // Keep the whole release available if any interior or trailing pages remain unassigned.
        // A designated first cover can sit before the chapter pages.
        var next = chapters[0].Span.FirstPage == 1 && CoverArt.IsNamedCover(Path.GetFileName(book.Pages[0].Name)) ? 1 : 0;
        foreach (var (span, _) in chapters)
        {
            if (span.FirstPage != next) return [];
            next = span.LastPage + 1;
        }
        return next == book.Pages.Count ? chapters : [];
    }

    private int? FindVerifiedChapter(string chapterId, ReaderBook chapter, string releaseId, ReaderBook release,
        CancellationToken cancellationToken, ref long remaining)
    {
        if (chapter.Pages.Count > MaxChapterPages || release.Pages.Count > MaxReleasePages || chapter.Pages.Count > release.Pages.Count)
            return null;
        var candidates = new List<int>();
        for (var first = 0; first <= release.Pages.Count - chapter.Pages.Count; first++)
        {
            var compatible = true;
            for (var page = 0; compatible && page < chapter.Pages.Count; page++)
            {
                var source = chapter.Pages[page];
                var target = release.Pages[first + page];
                compatible = source.Width == target.Width && source.Height == target.Height &&
                    (source.Length == 0 || target.Length == 0 || source.Length == target.Length) &&
                    (!source.Checksum.HasValue || !target.Checksum.HasValue || source.Checksum == target.Checksum);
            }
            if (compatible) candidates.Add(first);
            if (candidates.Count > 8) return null;
        }
        if (candidates.Count == 0) return null;

        var hashes = new List<byte[]>(chapter.Pages.Count);
        foreach (var page in chapter.Pages)
        {
            var hash = ReadPageHash(chapterId, chapter, page, cancellationToken, ref remaining);
            if (hash is null) return null;
            hashes.Add(hash);
        }
        int? match = null;
        foreach (var first in candidates)
        {
            var equal = true;
            for (var index = 0; equal && index < hashes.Count; index++)
            {
                var hash = ReadPageHash(releaseId, release, release.Pages[first + index], cancellationToken, ref remaining);
                if (hash is null) return null;
                equal = hash.AsSpan().SequenceEqual(hashes[index]);
            }
            if (!equal) continue;
            if (match.HasValue) return null;
            match = first;
        }
        return match;
    }

    private byte[]? ReadPageHash(string id, ReaderBook book, ArchivePage page, CancellationToken cancellationToken, ref long remaining)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (remaining <= 0 || page.Length > remaining) { remaining = 0; return null; }
        var image = Page(id, page, cancellationToken, book.Source.RootId);
        if (image is null) return null;
        remaining -= image.Bytes.Length;
        return remaining >= 0 ? SHA256.HashData(image.Bytes) : null;
    }
}
