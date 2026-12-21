using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record ReaderMappedQuery(string ContentId, string MappingRevision, Guid Root, string Series, string File,
    string? Chapter, string? Volume, string? Release, string? Node, bool? ReviewedWhole)
{
    public ReaderWindowRequest Scope() => new(Chapter, Volume, Release, Node, ReviewedWhole == true);
}

internal sealed record ReaderMappedOpening(ReaderWindow? Window, ArchivePage[]? Pages, ReadingProgress Progress, bool Fallback,
    bool CanFinishFromResume = false);

internal static class ReaderMappedEndpoints
{
    public static void MapMappedReader(this RouteGroupBuilder reader)
    {
        var mapped = reader.MapGroup("/{contentId}/mapped/{mappingRevision}");
        mapped.MapGet("/pages/{index:int}", ([AsParameters] ReaderMappedQuery query, int index, HttpContext context,
            BookReader books, LibraryStore store, CancellationToken cancellation) =>
        {
            var scope = query.Scope();
            if (!Valid(query, scope, out var content) ||
                books.ReadMappedPageWindow(query.Root, query.Series, query.File, content, scope, query.MappingRevision, cancellation) is not { } window)
                return Changed();
            if (index < 0 || index >= window.Pages.Length) return Results.NotFound();
            if (window.Sequence is { } key)
                return ReaderEndpoints.ReadReleasePage(context, books, store, key, window.First + index, cancellation);
            var page = window.Pages[index].Physical;
            return ReaderEndpoints.ReadPage(context, books, store, page.ContentId, page.Index, null, cancellation,
                publishedRoot: window.Source.RootId, virtualManifest: page.Manifest);
        });

        mapped.MapGet("/position/{index:int}", ([AsParameters] ReaderMappedQuery query, int index,
            BookReader books, CancellationToken cancellation) =>
        {
            if (Resolve(query, books, cancellation) is not { } current) return Changed();
            return index < 0 || index >= current.Window.Pages.Length
                ? Results.NotFound() : Results.Ok(current.Window.Pages[index].Physical);
        });

        mapped.MapGet("/release-switch/{index:int}", ([AsParameters] ReaderMappedQuery query, int index, string target,
            HttpContext context, LibraryStore store, BookReader books, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!ReleaseLayout.IsId(target, 32)) return Results.BadRequest();
            var scope = query.Scope();
            if (!Valid(query, scope, out var content) || !store.IsLayoutSource(query.Root, query.Series, query.File, content))
                return Changed();

            // Verify the published archive as in the physical release-switch route, then resolve the displayed window.
            if (books.Open(content, cancellation, query.File, query.Root, query.Series, query.Root) is not { } book ||
                book.Source.FileId != query.File) return Results.NotFound();
            if (books.ResolveReaderWindow(book, content, scope, cancellation) is not { } window ||
                window.Revision != query.MappingRevision) return Changed();
            if (index < 0 || index >= window.Pages.Length) return Results.NotFound();

            var review = ReaderEndpoints.ReviewReleaseSwitch(owner, book, content, window.Route, window.Pages[index].Physical,
                target, store, books, cancellation, window);
            return window.Sequence is { } source &&
                store.ReadActiveReaderLayoutRevision(source.Root, source.Series, source.Release) != source.Revision ? Changed() : review;
        });

        mapped.MapGet("/ending", ([AsParameters] ReaderMappedQuery query, string? returnRelease, HttpContext context, LibraryStore store,
            BookReader books, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (Resolve(query, books, cancellation) is not { } current) return Changed();
            var (window, book) = current;
            if (returnRelease is not null && window.Sequence is not null)
            {
                if (!ReleaseLayout.IsId(returnRelease, 32)) return Results.BadRequest();
                return Results.Ok(books.ReturnToLayout(book, window, returnRelease, cancellation) ?? new ReaderEnding(null, true, [], [], true));
            }
            if (window.Sequence is not null)
                return Results.Ok(new ReaderEnding(books.NextLayoutWindow(window), false, [], [], false));
            if (window.Following is { } following)
                return Results.Ok(store.ReadBoundedChapterEnding(window, following, owner));
            var next = books.ReadLayoutSourceSpans(book, query.ContentId, cancellation)
                .FirstOrDefault(span => span.FirstPage > window.Pages[^1].Physical.Index);
            if (next is not null)
            {
                var source = book.Source;
                var continuation = new ReaderContinuation(window.Anchor, source.FileId, source.RootId, source.SeriesKey,
                    next.Volume.Length == 0 ? null : next.Volume, next.Chapter, false, Label: $"Chapter {next.Chapter}");
                return Results.Ok(store.ReadBoundedChapterEnding(window, continuation, owner));
            }
            return Results.Ok(store.ReadReaderEnding(book.Source.RootId, book.Source.SeriesKey, book.Source.FileId, window.Anchor, owner,
                published: true, candidate => books.Open(candidate.ContentId, cancellation, candidate.FileId, candidate.RootId,
                    candidate.SeriesKey, candidate.RootId)?.Source.FileId == candidate.FileId));
        });

        mapped.MapPut("/progress", async ([AsParameters] ReaderMappedQuery query, ReadingChange change, HttpContext context,
            IAntiforgery antiforgery, LibraryStore store, BookReader books, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || change.UpdateId == Guid.Empty || change.BaseRevision < 0 ||
                change.PageIndex < 0 || change.ScrollOffset is < 0 or > 1000) return Results.BadRequest();
            if (Resolve(query, books, cancellation) is not { } current) return Changed();
            var (window, book) = current;
            if (change.PageIndex >= window.Pages.Length ||
                (change.Completed == true || change.FinishBoundary) &&
                (change.Completed != true || change.PageIndex != window.Pages.Length - 1)) return Results.BadRequest();
            var page = window.Pages[change.PageIndex].Physical;
            if (window.Sequence is { } sequence &&
                store.ReadReleasePosition(sequence, window.First + change.PageIndex)?.Page != page) return Changed();
            if (books.Page(page.ContentId, page.Index, cancellation, out _, out _, window.Source.RootId, page.Manifest) is null)
                return ReaderEndpoints.Unavailable();
            if (window.Route.ReviewedWhole)
            {
                var chapters = books.ReadLayoutSourceSpans(book, window.Anchor, cancellation);
                var translated = change with { PageIndex = page.Index };
                var physical = store.SaveProgress(owner, window.Anchor, translated, book.Pages.Count, book.Manifest.Fingerprint,
                    book.Source, chapters);
                var visible = ProjectPosition(window, physical.Progress);
                return physical.Conflict ? Results.Conflict(visible) : Results.Ok(visible);
            }
            var completed = change.Completed == true;
            if (completed && books.ReadWindowPages(window, cancellation) is null) return ReaderEndpoints.Unavailable();
            var canonical = completed ? books.WindowCompletions(window, cancellation) : [];
            var result = store.SaveMappedReading(owner, window, change, LegacyWindowProgress(store, owner, window, book), canonical);
            return result.Conflict ? Results.Conflict(result.Progress) : Results.Ok(result.Progress);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    internal static ReaderMappedOpening Open(BookReader books, LibraryStore store, ReaderBook book, string content, Guid owner,
        ReaderWindowRequest? request, string? fallbackWindow, ReaderContinuity? continuity,
        PhysicalReleasePage? switchPosition, CancellationToken cancellation, ReadingProgress? physicalProgress = null)
    {
        if (fallbackWindow is null && request is not null && books.ResolveReaderWindow(book, content, request, cancellation, switchPosition) is { } window &&
            books.ReadWindowPages(window, cancellation) is { } pages)
        {
            var saved = store.ReadMappedReading(owner, window.Id);
            var index = saved is null ? -1 : window.FindPosition(saved.Page);
            if (saved is null || index >= 0)
            {
                var progress = saved is not null ? saved.Progress with
                    {
                        PageIndex = index,
                        Completed = saved.Progress.Completed && saved.MappingRevision == window.Revision,
                        ScrollOffset = window.Pages[index].Physical == saved.Page.Physical ? saved.Progress.ScrollOffset : null,
                    }
                    : LegacyWindowProgress(store, owner, window, book);
                var synced = switchPosition is not null ? Array.FindIndex(window.Pages, page => page.Physical == switchPosition) : -1;
                if (synced < 0 && request.Release is null && continuity is { VerifiedSwitch: true, Resume: { } aligned } && switchPosition is not null)
                    synced = Array.FindIndex(window.Pages, page => page.Physical.Index == aligned.PageIndex);
                if (synced >= 0) progress = progress with { PageIndex = synced, ScrollOffset = null };
                return new(window, pages, progress, false,
                    saved?.MappingRevision == window.Revision && (synced < 0 || synced == index));
            }
        }

        var fallback = request is not null || fallbackWindow is not null;
        var legacy = physicalProgress ?? store.ReadProgress(owner, content);
        if (fallback && store.ReadPreviousMappedAnchor(owner, book.Source, content, request, fallbackWindow) is { } last &&
            last.Page.Physical is var physical && physical.ContentId == content && physical.Manifest == book.Manifest.Fingerprint &&
            physical.Index < book.Pages.Count)
            legacy = legacy with { PageIndex = physical.Index, ScrollOffset = last.Progress.ScrollOffset };
        else if (request is { Release: null, Chapter: { } chapter })
        {
            var entry = continuity?.ChapterEntryPage ?? books.ReviewedChapterEntry(book, content,
                BookNumbers.ChapterLabel(chapter), request.Volume is null ? null : BookNumbers.Canonical(request.Volume))?.FirstPage;
            if (entry is >= 0 && entry < book.Pages.Count)
                legacy = legacy with { PageIndex = entry.Value, ScrollOffset = null };
        }
        return new(null, null, legacy, fallback);
    }

    internal static ReaderMappedOpening ApplyPageVisibility(BookReader books, ReaderBook book, string content,
        ReaderMappedOpening opening, CancellationToken cancellation)
    {
        if (opening.Window is not null ||
            books.ResolveReaderWindow(book, content, new(null, null, null, null, ReviewedWhole: true), cancellation) is not { } window)
            return opening;
        var pages = window.Pages.Select(page => book.Pages[page.Physical.Index]).ToArray();
        var progress = ProjectPosition(window, opening.Progress);
        return new(window, pages, progress, opening.Fallback, progress.Revision > 0 && progress.PageIndex == pages.Length - 1);
    }

    private static ReadingProgress ProjectPosition(ReaderWindow window, ReadingProgress position)
    {
        var index = window.ClosestVisiblePage(position.PageIndex);
        return position with
        {
            PageIndex = index,
            ScrollOffset = window.Pages[index].Physical.Index == position.PageIndex ? position.ScrollOffset : null,
        };
    }

    private static ReadingProgress LegacyWindowProgress(LibraryStore store, Guid owner, ReaderWindow window, ReaderBook anchor)
    {
        if (window.Sequence is not null && store.ReadLegacyReleasePosition(owner, window) is { } mapped &&
            window.FindPosition(mapped.Page) is var inherited && inherited >= 0)
            return new(inherited, 0, false, mapped.Progress.ScrollOffset);
        var physical = store.ReadVerifiedPhysicalProgress(owner, window.Anchor, anchor.Manifest.Fingerprint);
        var index = physical.Revision > 0 ? Array.FindIndex(window.Pages, page =>
            page.Physical.ContentId == window.Anchor && page.Physical.Manifest == anchor.Manifest.Fingerprint &&
            page.Physical.Index == physical.PageIndex) : -1;
        return index >= 0 ? new(index, 0, false, physical.ScrollOffset) : new(0, 0, false);
    }

    private static (ReaderWindow Window, ReaderBook Book)? Resolve(ReaderMappedQuery query, BookReader books, CancellationToken cancellation)
    {
        var scope = query.Scope();
        if (!Valid(query, scope, out var content) || books.ReadMappedAnchor(query.Root, query.Series, content, query.File) is not { } book ||
            books.ResolveReaderWindow(book, content, scope, cancellation) is not { } window ||
            window.Revision != query.MappingRevision) return null;
        return (window, book);
    }

    private static bool Valid(ReaderMappedQuery query, ReaderWindowRequest scope, out string content) =>
        ReaderEndpoints.TryContentId(query.ContentId, out content) && ReleaseLayout.IsId(query.File, 32) &&
        LibraryEndpoints.IsSeriesKey(query.Series) && ReleaseLayout.IsId(query.MappingRevision, 64) && scope.IsValid();

    private static IResult Changed() => Results.Conflict(new { MappingChanged = true });
}
