namespace MangaOrganizer.Server;

internal sealed record ReaderReleaseMatch(ReaderWindow Window, int? ExactIndex);
internal sealed record ReaderCanonicalPosition(string Chapter, string Content, string Manifest, int First, int Last, int? Index);

internal sealed partial class BookReader
{
    public ReaderReleaseMatch? FindReleaseMatch(ReaderBook anchor, string content, ReaderWindowRequest? origin,
        PhysicalReleasePage position, string release, CancellationToken cancellationToken, ReaderWindow? verifiedOrigin = null)
    {
        if (ReadReaderLayoutPlan(anchor.Source, release) is not { } target) return null;
        var sharedPage = Array.FindIndex(target.Pages, page => page.Physical == position);
        var canonical = ReadCanonicalSwitchPosition(anchor, content, origin, position, cancellationToken, verifiedOrigin);
        var verified = canonical is null ? [] : ReadVerifiedReleasePortions(anchor.Source, target.Edition, cancellationToken);
        var candidates = verified.Where(portion => portion.ChapterId == canonical?.Chapter).ToArray();
        if (canonical?.Index is { } index)
        {
            var exact = candidates.Where(portion => portion.ContentId == canonical.Content && portion.Manifest == canonical.Manifest &&
                portion.SpanFirst == canonical.First && portion.SpanLast == canonical.Last && portion.First <= index && portion.Last >= index &&
                portion.Occurrences.Length == portion.Last - portion.First + 1).ToArray();
            if (exact is [var portion])
            {
                var segment = target.Segments.FirstOrDefault(item => item.Id == portion.Node);
                if (segment is not null)
                {
                    var occurrence = portion.Occurrences[index - portion.First];
                    var offset = Array.FindIndex(target.Pages, segment.First, segment.Count, page => page.Occurrence == occurrence);
                    if (offset >= 0 && OpenMatch(portion.Node, offset - segment.First) is { } match) return match;
                }
            }
        }
        if (sharedPage >= 0)
        {
            var segment = target.Segments.First(item => item.First <= sharedPage && item.First + item.Count > sharedPage);
            var sharedPortion = target.Pages[sharedPage].Occurrence is { } occurrence
                ? verified.FirstOrDefault(portion => portion.Occurrences.Contains(occurrence, StringComparer.Ordinal)) : null;
            if (sharedPortion is null || canonical is not null && sharedPortion.ChapterId == canonical.Chapter &&
                (canonical.Index is not { } canonicalIndex || sharedPortion.ContentId != canonical.Content ||
                 sharedPortion.Manifest != canonical.Manifest || sharedPortion.First <= canonicalIndex && sharedPortion.Last >= canonicalIndex))
            {
                if (OpenMatch(segment.Id, sharedPage - segment.First) is { } match) return match;
            }
        }
        return candidates.Select(portion => portion.Node).Distinct(StringComparer.Ordinal).ToArray() is [var unique]
            ? OpenMatch(unique, null) : null;

        ReaderReleaseMatch? OpenMatch(string node, int? exactIndex)
        {
            var window = ResolveReaderWindow(anchor, content, new(null, null, release, node), cancellationToken);
            return window is not null && ReadWindowPages(window, cancellationToken) is not null ? new(window, exactIndex) : null;
        }
    }

    private ReleaseChapterPortion[] ReadVerifiedReleasePortions(ReaderSource source, ReleaseLayoutEdition edition,
        CancellationToken cancellationToken)
    {
        if (edition.Layout.Correspondence is not { Length: > 0 } portions) return [];
        var verified = ReadReleaseOverview(source.RootId, source.SeriesKey, edition, cancellationToken)
            .Correspondence.Where(review => review.Verified).Select(review => review.Id).ToHashSet(StringComparer.Ordinal);
        return portions.Where(portion => verified.Contains(portion.Id)).ToArray();
    }

    public ReaderWindow? FindCompleteReleaseFallback(ReaderBook anchor, string content, ReaderWindow original, ReaderReleasePolicy policy,
        CancellationToken cancellationToken)
    {
        if (original.Canonical is not { } canonical || policy.ReleaseId is null) return null;
        var candidates = policy.Fallback switch
        {
            "priority" => policy.Priority ?? [],
            "verified" => store.ReadReaderLayoutChoices(anchor.Source.RootId, anchor.Source.SeriesKey).Select(choice => choice.Id).ToArray(),
            _ => [],
        };
        foreach (var release in candidates.Where(id => id != policy.ReleaseId))
        {
            if (ReadReaderLayoutPlan(anchor.Source, release) is not { } plan) continue;
            var reviews = ReadVerifiedReleasePortions(anchor.Source, plan.Edition, cancellationToken);
            var matching = reviews.Where(portion => portion.ChapterId == canonical).Select(portion => portion.Node)
                .Distinct(StringComparer.Ordinal);
            ReaderWindow? candidate = null;
            var ambiguous = false;
            foreach (var node in matching)
            {
                var portions = reviews.Where(portion => portion.Node == node).ToArray();
                if (portions.Any(portion => portion.ChapterId != canonical) || !portions
                    .GroupBy(portion => (portion.ContentId, portion.Manifest, portion.SpanFirst, portion.SpanLast)).Any(CoversSpan)) continue;
                var window = ResolveReaderWindow(anchor, content, new(null, null, release, node), cancellationToken);
                var occurrences = portions.SelectMany(portion => portion.Occurrences).ToHashSet(StringComparer.Ordinal);
                if (window is null || !window.Pages.All(page => page.Occurrence is { } occurrence && occurrences.Contains(occurrence)) ||
                    ReadWindowPages(window, cancellationToken) is null) continue;
                if (candidate is not null) { ambiguous = true; break; }
                candidate = window;
            }
            if (!ambiguous && candidate is not null) return candidate;
        }
        return null;
    }

    private ReaderCanonicalPosition? ReadCanonicalSwitchPosition(ReaderBook anchor, string content,
        ReaderWindowRequest? origin, PhysicalReleasePage position, CancellationToken cancellationToken, ReaderWindow? verifiedOrigin)
    {
        if (origin?.Release is { } release)
        {
            if ((verifiedOrigin ?? ResolveReaderWindow(anchor, content, origin, cancellationToken)) is not { } window ||
                window.Pages.FirstOrDefault(page => page.Physical == position)?.Occurrence is not { } occurrence ||
                ReadReaderLayoutPlan(anchor.Source, release) is not { } plan || plan.Edition.Revision != window.Sequence?.Revision) return null;
            var portion = plan.Edition.Layout.Correspondence?.FirstOrDefault(item => item.Node == window.Segment &&
                item.Occurrences.Contains(occurrence, StringComparer.Ordinal));
            if (portion is null || !ReadVerifiedReleasePortions(anchor.Source, plan.Edition, cancellationToken)
                .Any(review => review.Id == portion.Id)) return null;
            int? index = portion.Occurrences.Length == portion.Last - portion.First + 1
                ? portion.First + Array.IndexOf(portion.Occurrences, occurrence) : null;
            return new(portion.ChapterId, portion.ContentId, portion.Manifest, portion.SpanFirst, portion.SpanLast, index);
        }

        if (position.ContentId != content || position.Manifest != anchor.Manifest.Fingerprint) return null;
        var matching = ReadLayoutSourceSpans(anchor, content, cancellationToken)
            .Where(span => position.Index >= span.FirstPage && position.Index <= span.LastPage).ToArray();
        return matching is [var span]
            ? new(span.ChapterId, content, position.Manifest, span.FirstPage, span.LastPage, position.Index) : null;
    }

    public ReaderEnding? ReturnToLayout(ReaderBook anchor, ReaderWindow temporary, string release, CancellationToken cancellationToken)
    {
        var match = FindReleaseMatch(anchor, temporary.Anchor, temporary.Route, temporary.Pages[^1].Physical, release, cancellationToken);
        if (match?.ExactIndex is not { } index) return null;
        if (index + 1 >= match.Window.Pages.Length) return new(NextLayoutWindow(match.Window), false, [], [], false);
        var position = match.Window.Pages[index + 1].Physical;
        var source = match.Window.Source;
        return new(new(temporary.Anchor, source.FileId, source.RootId, source.SeriesKey, match.Window.Route.Volume,
            match.Window.Route.Chapter, false, release, match.Window.Route.Node, match.Window.Label, position), false, [], [], false);
    }
}
