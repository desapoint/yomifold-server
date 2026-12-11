using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record ReleaseLayoutSave(long Revision, ReleaseLayout? Layout);
internal sealed record ReleaseLayoutMutation(string Id, long Revision, ReleaseLayout? Layout)
{
    public bool IsValid() => ReleaseLayout.IsId(Id, 32) && Revision is >= 0 and < long.MaxValue && Layout?.IsValid() == true;
}
internal sealed record MihonExportChange(MihonReleaseExport? Export);

internal static class ReleaseLayoutEndpoints
{
    public static void MapReleaseLayouts(this RouteGroupBuilder library)
    {
        var releases = library.MapGroup("/{root:guid}/series/{seriesKey}/release-layouts");
        releases.MapGet("", (Guid root, string seriesKey, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey) && store.ReadReleaseLayouts(root, seriesKey.ToLowerInvariant()) is { } layouts
                ? Results.Ok(layouts) : Results.NotFound());

        releases.MapGet("/mihon", (Guid root, string seriesKey, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey)
                ? Results.Ok(new { Export = store.ReadMihonReleaseExport(root, seriesKey.ToLowerInvariant()) }) : Results.NotFound());

        releases.MapPut("/mihon", async (Guid root, string seriesKey, MihonExportChange change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) || change.Export?.IsValid() == false)
                return Results.BadRequest();
            return store.SaveMihonReleaseExport(root, seriesKey.ToLowerInvariant(), change.Export)
                ? Results.NoContent() : Results.Conflict(new { message = "Choose a saved release layout with mapped pages." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        releases.MapGet("/source/{contentId}", (Guid root, string seriesKey, string contentId, string file,
            BookReader books, LibraryStore store, CancellationToken cancellationToken) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !ReleaseLayout.IsId(contentId, 32) || !ReleaseLayout.IsId(file, 32))
                return Results.NotFound();
            var series = seriesKey.ToLowerInvariant();
            if (!store.IsLayoutSource(root, series, file, contentId)) return Results.NotFound();
            var book = books.Open(contentId, cancellationToken, file, root, series, root);
            if (book?.Source.FileId != file) return Results.NotFound();
            return Results.Ok(new { ManifestFingerprint = book.Manifest.Fingerprint, PageCount = book.Pages.Count,
                Spans = books.ReadLayoutSourceSpans(book, contentId, cancellationToken) });
        });

        releases.MapGet("/{id}", (Guid root, string seriesKey, string id, long? revision, LibraryStore store, BookReader books,
            CancellationToken cancellationToken) =>
        {
            if (!Valid(seriesKey, id) || revision < 0) return Results.NotFound();
            var series = seriesKey.ToLowerInvariant();
            var layout = store.ReadReleaseLayout(root, series, id, revision);
            if (layout is { IsDefault: true, Revision: 0 })
                layout = books.PreviewDefaultRelease(root, series, layout, cancellationToken);
            return layout is null ? Results.NotFound() : Results.Ok(layout);
        });

        releases.MapGet("/{id}/history", (Guid root, string seriesKey, string id, LibraryStore store) =>
            Valid(seriesKey, id) && store.ReadReleaseLayoutHistory(root, seriesKey.ToLowerInvariant(), id) is { } history
                ? Results.Ok(history) : Results.NotFound());

        releases.MapPut("", async (Guid root, string seriesKey, ReleaseLayoutMutation?[] changes,
            LibraryStore store, BookReader books, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                changes.Length is < 1 or > 50 || changes.Any(change => change?.IsValid() != true) ||
                changes.Select(change => change!.Id).Distinct(StringComparer.Ordinal).Count() != changes.Length)
                return Results.BadRequest();
            var batch = changes.Select(change => change!).ToArray();
            if (!VerifySources(root, batch, books, cancellationToken)) return LayoutChanged();
            return store.SaveReleaseLayouts(root, seriesKey.ToLowerInvariant(), owner, batch) is { } saved
                ? Results.Ok(saved) : LayoutChanged();
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));

        releases.MapPut("/{id}", async (Guid root, string seriesKey, string id, ReleaseLayoutSave change,
            LibraryStore store, BookReader books, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !Valid(seriesKey, id) ||
                change.Revision < 0 || change.Revision == long.MaxValue || change.Layout?.IsValid() != true)
                return Results.BadRequest();
            ReleaseLayoutMutation[] batch = [new(id, change.Revision, change.Layout)];
            if (!VerifySources(root, batch, books, cancellationToken)) return LayoutChanged();
            return store.SaveReleaseLayouts(root, seriesKey.ToLowerInvariant(), owner, batch) is { } saved
                ? Results.Ok(saved[0]) : LayoutChanged();
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));

        releases.MapDelete("/{id}", async (Guid root, string seriesKey, string id, long revision,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !Valid(seriesKey, id) || revision <= 0)
                return Results.BadRequest();
            return store.RetireReleaseLayout(root, seriesKey.ToLowerInvariant(), id, revision)
                ? Results.NoContent() : Results.Conflict(new { message = "This release changed, is the current Default, or is selected for Mihon export." });
        });

        releases.MapGet("/{id}/sequence", ([AsParameters] ReleaseSequenceRequest query, LibraryStore store) =>
            ValidSequence(query) && store.ReadReleasePageCount(query.Root, query.SeriesKey.ToLowerInvariant(), query.Id,
                query.Revision, query.Node, query.Extras == true) is { } count
                ? Results.Ok(new { PageCount = count }) : Results.NotFound());

        releases.MapGet("/{id}/sequence/{index:int}", ([AsParameters] ReleaseSequenceRequest query, int index,
            LibraryStore store, BookReader books, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!ValidSequence(query) || index < 0 ||
                store.ReadReleasePage(query.Root, query.SeriesKey.ToLowerInvariant(), query.Id,
                    query.Revision, query.Node, query.Extras == true, index) is not { } page)
                return Results.NotFound();
            return ReaderEndpoints.ReadPage(context, books, store, page.ContentId, page.Index, null, cancellationToken,
                publishedRoot: query.Root, virtualManifest: page.Manifest);
        });

        releases.MapGet("/{id}/cover", (Guid root, string seriesKey, string id, long revision, LibraryStore store,
            BookReader books, HttpContext context, CancellationToken cancellationToken) =>
            Valid(seriesKey, id) && revision > 0 &&
            store.ReadReleasePage(root, seriesKey.ToLowerInvariant(), id, revision, ReleaseLayout.CoverPages, false, 0) is { } cover
                ? ReaderEndpoints.ReadPage(context, books, store, cover.ContentId, cover.Index, null, cancellationToken,
                    publishedRoot: root, virtualManifest: cover.Manifest)
                : Results.NotFound());
    }

    private static bool VerifySources(Guid root, IReadOnlyList<ReleaseLayoutMutation> batch, BookReader books, CancellationToken cancellationToken) =>
        batch.SelectMany(change => change.Layout!.ReferencedPages()).Select(page => page.ContentId).Distinct(StringComparer.Ordinal)
            .All(content => books.VerifyArchive(content, cancellationToken, root));

    private static IResult LayoutChanged() => Results.Conflict(new
    {
        message = "A layout or one of its source files changed. Review the current layouts and source pages before saving.",
    });

    private static bool Valid(string series, string id) =>
        LibraryEndpoints.IsSeriesKey(series) && ReleaseLayout.IsId(id, 32);

    private static bool ValidSequence(ReleaseSequenceRequest query) =>
        Valid(query.SeriesKey, query.Id) && query.Revision > 0 && (query.Node is null || ReleaseLayout.IsId(query.Node, 32));
}

internal sealed record ReleaseSequenceRequest(Guid Root, string SeriesKey, string Id, long Revision, string? Node, bool? Extras);
