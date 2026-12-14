using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using System.Net.Http.Headers;

namespace MangaOrganizer.Server;

internal static class YomiReadingEndpoints
{
    private static readonly object MihonRequest = new();

    public static void MapYomiReading(this RouteGroupBuilder api, Guid serverId)
    {
        var token = api.MapGroup("/yomi/reader-token").RequireAuthorization();
        token.MapGet("", (LibraryStore store) => Results.Ok(new { Configured = store.HasYomiReaderToken() }));
        token.MapPost("", async (LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            return store.CreateYomiReaderToken() is { } value ? Results.Ok(new { Token = value }) : Results.Conflict();
        });
        token.MapDelete("", async (LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            store.RevokeYomiReaderToken();
            return Results.NoContent();
        });
        api.MapGet("/yomi/virtual-chapters/{root:guid}/audit", (Guid root, int? offset, int? limit, LibraryStore store) =>
            LibraryEndpoints.IsValidPage(offset, limit)
                ? Results.Ok(store.ReadYomiRegistryAudit(root, offset ?? 0, limit ?? 50)) : Results.BadRequest())
            .RequireAuthorization();

        var reading = api.MapGroup("/yomi/v1").AddEndpointFilter((invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (context.User.Identity?.IsAuthenticated != true)
            {
                if (!IsReaderRequest(context)) return ValueTask.FromResult<object?>(Results.Unauthorized());
                context.Items[MihonRequest] = true;
            }
            if (context.Request.Query.TryGetValue("server", out var expected) &&
                (!Guid.TryParse(expected, out var requestedServer) || requestedServer != serverId))
                return ValueTask.FromResult<object?>(Results.Conflict());
            return next(invocation);
        });
        reading.MapGet("", () => Results.Ok(new { id = serverId }));

        reading.MapGet("/series", (int? offset, int? limit, string? search, LibraryStore store) =>
            ReadSeries(store, offset, limit, SeriesFilters.FromInput(search, false, [], [])));
        reading.MapGet("/series/filter", (int? offset, int? limit, string? search, HttpContext context, LibraryStore store) =>
        {
            if (YomiCatalogFilters.Parse(context.Request.Query, search) is not { } filters) return Results.BadRequest();
            return ReadSeries(store, offset, limit, filters.Series, filters.Sort, filters);
        });
        reading.MapGet("/series/latest", (int? offset, int? limit, LibraryStore store) =>
            ReadSeries(store, offset, limit, SeriesFilters.Empty, sort: "added"));

        reading.MapGet("/series/{root:guid}/{key}", (Guid root, string key, bool? nativeLayouts, LibraryStore store, BookReader books, HttpContext context,
            CancellationToken cancellation) =>
        {
            if (ReadPublishedSeries(store, root, key, includeCoverRevision: true) is not { } series) return Results.NotFound();
            var preferred = nativeLayouts == true && ReaderEndpoints.TryOwner(context, out var owner)
                ? store.ReadReleasePolicy(owner, root, series.Key)?.ReleaseId : null;
            var metadata = store.ReadPublishedMetadata(root, series.Key);
            if (preferred is not null && books.ReadNativeReleaseCatalog(root, series.Key, preferred, cancellation) is { Count: > 0 } nativeChapters)
                return Results.Ok(new
                {
                    series.Title, series.HasCover, series.CoverRevision,
                    Chapters = Array.Empty<MihonReleaseEntry>(),
                    NativeChapters = nativeChapters,
                    Author = metadata?.Author, Artist = metadata?.Artist, Description = metadata?.Summary,
                });
            var exported = context.Items.ContainsKey(MihonRequest) ? store.ReadMihonReleaseEntries(root, series.Key) : null;
            var chapters = exported is { Count: > 0 } ? exported : books.ReadYomiCatalog(root, series.Key, cancellation);
            if (chapters is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            return Results.Ok(new
            {
                series.Title, series.HasCover, series.CoverRevision, Chapters = chapters,
                Author = metadata?.Author, Artist = metadata?.Artist, Description = metadata?.Summary,
            });
        });

        var layouts = reading.MapGroup("/series/{root:guid}/{series}/layout-reader");
        layouts.MapGet("", (Guid root, string series, string? release, bool? chapters, LibraryStore store, BookReader books,
            HttpContext context, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!LibraryEndpoints.IsSeriesKey(series) || release is not null && !ReleaseLayout.IsId(release, 32)) return Results.BadRequest();
            series = series.ToLowerInvariant();
            if (store.ReadReleasePolicy(owner, root, series) is not { } policy) return Results.NotFound();
            var choices = store.ReadReaderLayoutChoices(root, series);
            if (release is not null && !choices.Any(choice => choice.Id == release)) return Results.NotFound();
            var active = release ?? policy.ReleaseId;
            return Results.Ok(new { Preferred = policy.ReleaseId, Releases = choices, Release = active,
                Chapters = active is not null && chapters == true
                    ? books.ReadNativeReleaseCatalog(root, series, active, cancellation).Reverse().ToArray() : [] });
        });
        layouts.MapPut("", async (Guid root, string series, ReaderReleasePolicy change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(series) ||
                !change.IsValid() || change.Fallback is not null || change.Priority is not null) return Results.BadRequest();
            return store.SaveReleasePolicy(owner, root, series.ToLowerInvariant(), change) ? Results.NoContent() : Results.Conflict();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        var native = reading.MapGroup("/layouts/{root:guid}/{series}/{release}/{node}");
        native.MapGet("", (Guid root, string series, string release, string node, BookReader books, HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            return ValidLayout(series, release, node) && books.ReadNativeReleaseSegment(root, series, release, node) is { } segment
                ? Results.Ok(new { PageCount = segment.Count, segment.PageRevision }) : ReaderEndpoints.Unavailable();
        });
        native.MapGet("/pages/{index:int}", (Guid root, string series, string release, string node, int index, long revision,
            BookReader books, LibraryStore store, HttpContext context, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!ValidLayout(series, release, node) || books.ReadNativeReleaseSegment(root, series, release, node) is not { } segment)
                return ReaderEndpoints.Unavailable();
            if (revision != segment.PageRevision) return Results.Conflict();
            return index >= 0 && index < segment.Count ? ReaderEndpoints.ReadReleasePage(context, books, store,
                segment.Key, segment.First + index, cancellation) : Results.NotFound();
        });
        native.MapGet("/switch", (Guid root, string series, string release, string node, string target, int page, long revision,
            BookReader books, HttpContext context, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!ValidLayout(series, release, node) || !ReleaseLayout.IsId(target, 32) || page < 0) return Results.BadRequest();
            if (books.ReadNativeReleaseSegment(root, series, release, node) is not { } segment) return Results.NotFound();
            if (segment.PageRevision != revision) return Results.Conflict();
            return Results.Ok(new { Match = books.ReadNativeReleaseSwitch(segment, node, target, page, cancellation) });
        });

        reading.MapGet("/series/{root:guid}/{key}/cover", async (Guid root, string key, LibraryStore store, ProviderArtworkService agent,
            HttpContext context, CancellationToken cancellation) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(key) ||
                store.ReadCover(root, key.ToLowerInvariant(), publishedOnly: true, knownTags: LibraryEndpoints.KnownCoverTags(context)) is not { } cover)
                return LibraryEndpoints.CoverResult(context, null);
            if (cover.Data is not null || cover.ETag is not null) return LibraryEndpoints.CoverResult(context, cover.Data, cover.ETag);
            var image = cover is { ProviderUrl: { } providerUrl, Provider: { } provider }
                ? await agent.DownloadCover(null, providerUrl, cancellation, null, provider) : null;
            return LibraryEndpoints.CoverResult(context, image?.Encoded, image?.ETag);
        });

        reading.MapGet("/chapters/{root:guid}/{contentId}", (Guid root, string contentId, BookReader books,
            LibraryStore store, HttpContext context, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryContentId(contentId, out var content)) return Results.NotFound();
            if (!store.IsYomiPublishedRoot(root)) return ReaderEndpoints.Unavailable();
            if (context.Items.ContainsKey(MihonRequest) && store.ReadMihonLayoutIdentity(root, content) is { } layout)
            {
                var key = new ReleaseSequenceKey(root, layout.SeriesKey, layout.ReleaseId, layout.Revision, layout.Node, false);
                var sequence = books.OpenReleaseSequence(key, cancellation);
                return sequence is { Available: true, PageCount: > 0 } && layout.PageRevision is { } revision
                    ? Results.Ok(new { sequence.PageCount, PageRevision = revision }) : ReaderEndpoints.Unavailable();
            }
            var (known, chapter) = books.ResolveYomiVirtual(root, content, cancellation);
            if (known)
            {
                if (chapter is null) return ReaderEndpoints.Unavailable();
                var span = chapter.Span;
                if (span.Sequence is not null)
                    return books.ReadYomiSimpleJoin(root, chapter) is { } joined
                        ? Results.Ok(new { PageCount = joined.VisibleCount, PageRevision = chapter.Revision }) : ReaderEndpoints.Unavailable();
                var source = books.Open(span.Content, cancellation, root: root, series: chapter.Series, publishedRoot: root);
                if (source?.Manifest.Fingerprint != span.Manifest || span.First > source.Pages.Count - span.Count) return ReaderEndpoints.Unavailable();
                return VisibleManifest(store.ReadCurrentPageVisibility(span.Content), span.First, span.Count, chapter.Revision);
            }
            var book = books.Open(content, cancellation, publishedRoot: root);
            if (book is null) return ReaderEndpoints.Unavailable();
            return VisibleManifest(store.ReadCurrentPageVisibility(content), 0, book.Pages.Count, BookReader.PageRevision);
        });

        reading.MapGet("/chapters/{root:guid}/{contentId}/pages/{index:int}", (Guid root, string contentId, int index,
            string? revision, BookReader books, LibraryStore store, HttpContext context, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryContentId(contentId, out var content) || index < 0) return Results.NotFound();
            if (!store.IsYomiPublishedRoot(root)) return ReaderEndpoints.Unavailable();
            if (context.Items.ContainsKey(MihonRequest) && store.ReadMihonLayoutIdentity(root, content) is { } layout)
            {
                if (layout.PageRevision is not { } active ||
                    revision != active.ToString(System.Globalization.CultureInfo.InvariantCulture)) return Results.Conflict();
                return ReaderEndpoints.ReadReleasePage(context, books, store,
                    new(root, layout.SeriesKey, layout.ReleaseId, layout.Revision, layout.Node, false), index, cancellation);
            }
            var (known, chapter) = books.ResolveYomiVirtual(root, content, cancellation);
            if (!known)
            {
                var visibility = store.ReadCurrentPageVisibility(content);
                if (visibility is null)
                    return int.TryParse(revision, out var obsolete) && obsolete >= 1_000_000_000
                        ? Results.Conflict() : ReaderEndpoints.ReadPage(context, books, store, content, index, revision, cancellation, publishedRoot: root);
                return VisiblePage(context, books, store, root, content, visibility.Manifest, visibility, 0, visibility.PhysicalCount,
                    BookReader.PageRevision, index, revision, cancellation);
            }
            if (chapter is null) return ReaderEndpoints.Unavailable();
            var span = chapter.Span;
            if (span.Sequence is not null)
            {
                if (!chapter.Accepts(revision)) return Results.Conflict();
                if (books.ReadYomiSimpleJoin(root, chapter) is not { } joined) return ReaderEndpoints.Unavailable();
                return joined.Page(index) is { } page ? ReaderEndpoints.ReadPage(context, books, store, page.ContentId,
                    page.Index, null, cancellation, publishedRoot: root, virtualManifest: page.Manifest) : Results.NotFound();
            }
            var review = store.ReadCurrentPageVisibility(span.Content);
            if (review is not null)
                return VisiblePage(context, books, store, root, span.Content, span.Manifest, review, span.First, span.Count,
                    chapter.Revision, index, revision, cancellation);
            if (!chapter.Accepts(revision)) return Results.Conflict();
            if (index >= span.Count) return Results.NotFound();
            return ReaderEndpoints.ReadPage(context, books, store, span.Content, span.First + index, null, cancellation,
                publishedRoot: root, virtualManifest: span.Manifest);
        });
    }

    private static int VisibleRevision(ReaderPageVisibility review, int revision)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{review.Revision}:{revision}"));
        return 1_000_000_000 + (int)(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000_000);
    }

    private static IResult VisibleManifest(ReaderPageVisibility? review, int first, int count, int revision)
    {
        if (review is null) return Results.Ok(new { PageCount = count, PageRevision = revision });
        var visible = review.Count(first, count);
        return visible == 0 ? ReaderEndpoints.Unavailable()
            : Results.Ok(new { PageCount = visible, PageRevision = VisibleRevision(review, revision) });
    }

    private static IResult VisiblePage(HttpContext context, BookReader books, LibraryStore store, Guid root, string content,
        string manifest, ReaderPageVisibility review, int first, int count, int revision, int index, string? requestedRevision,
        CancellationToken cancellation)
    {
        if (review.Manifest != manifest || requestedRevision != VisibleRevision(review, revision).ToString(System.Globalization.CultureInfo.InvariantCulture))
            return Results.Conflict();
        if (review.PhysicalPage(first, count, index) is not { } physical) return Results.NotFound();
        return ReaderEndpoints.ReadPage(context, books, store, content, physical, null, cancellation,
            publishedRoot: root, virtualManifest: manifest);
    }

    private static bool ValidLayout(string series, string release, string node) =>
        LibraryEndpoints.IsSeriesKey(series) && ReleaseLayout.IsId(release, 32) && ReleaseLayout.IsId(node, 32);

    private static bool IsReaderRequest(HttpContext context) => HttpMethods.IsGet(context.Request.Method) &&
        AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header) &&
        header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && header.Parameter is { } token &&
        context.RequestServices.GetRequiredService<LibraryStore>().IsYomiReaderToken(token);

    private static IResult ReadSeries(LibraryStore store, int? offset, int? limit, SeriesFilters? filters, string? sort = null, YomiCatalogFilters? readerFilters = null)
    {
        if (filters is null || !LibraryEndpoints.IsValidPage(offset, limit)) return Results.BadRequest();
        var page = store.ReadSeries(null, offset ?? 0, limit ?? 50, filters, sort, view: "library", includeCoverRevision: true, readerFilters: readerFilters);
        return Results.Ok(new { page.Total, Items = page.Items.Select(item => new
        {
            item.RootId, item.Key, item.Title, item.HasCover, item.CoverRevision,
        }) });
    }

    private static CatalogSeries? ReadPublishedSeries(LibraryStore store, Guid root, string key, bool includeCoverRevision = false) =>
        LibraryEndpoints.IsSeriesKey(key) && store.IsYomiPublishedRoot(root) ? store.ReadSeries(root, 0, 1, SeriesFilters.Empty, seriesKey: key.ToLowerInvariant(),
            view: "library", includeCoverRevision: includeCoverRevision).Items.FirstOrDefault() : null;
}
