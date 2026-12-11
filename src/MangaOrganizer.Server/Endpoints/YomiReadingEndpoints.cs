using Microsoft.AspNetCore.Antiforgery;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace MangaOrganizer.Server;

internal static class YomiReadingEndpoints
{
    private static readonly object MihonRequest = new();

    private sealed record ReadingItem(string ContentId, string Title, string? Volume, string? Chapter, string? FirstChapter);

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

        reading.MapGet("/series/{root:guid}/{key}", (Guid root, string key, LibraryStore store, BookReader books, HttpContext context,
            CancellationToken cancellation) =>
        {
            if (ReadPublishedSeries(store, root, key, includeCoverRevision: true) is not { } series) return Results.NotFound();
            var exported = context.Items.ContainsKey(MihonRequest) ? store.ReadMihonReleaseEntries(root, series.Key) : null;
            var chapters = exported ?? ReadItems(store, books, root, series.Key, cancellation)
                .Select(item => new MihonReleaseEntry(item.ContentId, item.Title, item.Chapter)).ToArray();
            var metadata = store.ReadPublishedMetadata(root, series.Key);
            return Results.Ok(new
            {
                series.Title, series.HasCover, series.CoverRevision, Chapters = chapters,
                Author = metadata?.Author, Artist = metadata?.Artist, Description = metadata?.Summary,
            });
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
            if (context.Items.ContainsKey(MihonRequest) && store.ReadMihonLayoutIdentity(root, content) is { } layout)
            {
                var count = store.ReadReleasePageCount(root, layout.SeriesKey, layout.ReleaseId, layout.Revision, layout.Node, extras: false);
                return count is > 0 && layout.PageRevision is { } revision
                    ? Results.Ok(new { PageCount = count, PageRevision = revision }) : ReaderEndpoints.Unavailable();
            }
            var slice = store.ReadYomiChapterSlice(root, content);
            var book = books.Open(slice?.ContentId ?? content, cancellation, publishedRoot: root);
            if (book is null) return ReaderEndpoints.Unavailable();
            return Results.Ok(new { PageCount = slice?.Matches(book.Manifest) == true ? slice.PageCount : book.Pages.Count, BookReader.PageRevision });
        });

        reading.MapGet("/chapters/{root:guid}/{contentId}/pages/{index:int}", (Guid root, string contentId, int index,
            string? revision, BookReader books, LibraryStore store, HttpContext context, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryContentId(contentId, out var content) || index < 0) return Results.NotFound();
            if (context.Items.ContainsKey(MihonRequest) && store.ReadMihonLayoutIdentity(root, content) is { } layout)
            {
                if (layout.PageRevision is not { } active ||
                    revision != active.ToString(System.Globalization.CultureInfo.InvariantCulture)) return Results.Conflict();
                var page = store.ReadReleasePage(root, layout.SeriesKey, layout.ReleaseId, layout.Revision, layout.Node, extras: false, index);
                return page is null ? Results.NotFound() : ReaderEndpoints.ReadPage(context, books, store, page.ContentId,
                    page.Index, null, cancellation, publishedRoot: root, virtualManifest: page.Manifest);
            }
            var slice = store.ReadYomiChapterSlice(root, content);
            if (slice is null) return ReaderEndpoints.ReadPage(context, books, store, content, index, revision, cancellation, publishedRoot: root);
            var manifest = books.CachedManifest(slice.ContentId) ?? books.Open(slice.ContentId, cancellation, publishedRoot: root)?.Manifest;
            if (manifest is null) return ReaderEndpoints.Unavailable();
            if (slice.Matches(manifest))
            {
                if (index >= slice.PageCount) return Results.NotFound();
                index += slice.FirstPage;
            }
            // A virtual chapter URL may now serve the full file. Always revalidate its cached pages.
            return ReaderEndpoints.ReadPage(context, books, store, slice.ContentId, index, null, cancellation, publishedRoot: root,
                virtualManifest: manifest.Fingerprint);
        });
    }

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
        LibraryEndpoints.IsSeriesKey(key) ? store.ReadSeries(root, 0, 1, SeriesFilters.Empty, seriesKey: key.ToLowerInvariant(),
            view: "library", includeCoverRevision: includeCoverRevision).Items.FirstOrDefault() : null;

    private static IReadOnlyList<ReadingItem> ReadItems(LibraryStore store, BookReader books, Guid root, string key, CancellationToken cancellation)
    {
        const int pageSize = 500;
        var items = new Dictionary<string, ReadingItem>(StringComparer.Ordinal);
        var volumes = new List<(CatalogEntry File, string Volume)>();
        var standalone = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; ; offset += pageSize)
        {
            cancellation.ThrowIfCancellationRequested();
            var page = store.ReadFiles(root, offset, pageSize, key, "", null, "library", includeCoverage: true);
            foreach (var file in page.Items)
            {
                if (file.ContentId is null || !ArchivePages.Supports(file.Extension) || file.PageCount == 0) continue;
                var chapters = file.Coverage?.Chapters ?? [];
                var volume = file.Coverage?.Volume ?? file.Volume;
                var name = Path.GetFileNameWithoutExtension(file.RelativePath);
                var title = file.Coverage?.MultipleVolumes == true ? name
                    : file.Coverage?.WholeVolume == true && volume is not null ? $"Volume {volume}"
                    : chapters is [var chapter] ? volume is null ? $"Chapter {chapter}" : $"Vol. {volume}, Chapter {chapter}"
                    : volume is not null ? $"Volume {volume}"
                    : chapters.Length != 0 ? $"Chapters {string.Join(", ", chapters)}" : name;
                if (volume is not null && file.Coverage?.MultipleVolumes != true &&
                    (file.Coverage?.WholeVolume == true || chapters.Length > 1))
                    volumes.Add((file, volume));
                else if (chapters.Length == 1 && file.Coverage?.MultipleVolumes != true)
                    standalone.Add(file.ContentId);
                items.TryAdd(file.ContentId, new(file.ContentId, title == name ? name : $"{title} · {name}", volume,
                    volume is null && file.Coverage?.MultipleVolumes != true && chapters is [var single] ? single : null,
                    chapters.OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).FirstOrDefault()));
            }
            if (page.Items.Count < pageSize || offset + page.Items.Count >= page.Total) break;
        }

        var chapterEntries = new HashSet<string>(StringComparer.Ordinal);
        var slices = new List<YomiChapterSlice>();
        foreach (var (file, volume) in volumes.DistinctBy(item => item.File.ContentId))
        {
            var content = file.ContentId!;
            var verified = store.ReadChapterAlignments(content);
            if (file.Coverage?.Chapters.Length is not > 0 && !verified.Any(item => item.ReleaseContentId == content)) continue;
            var book = books.ReadIndexedBook(content, file.Id, root);
            // Existing virtual links can predate the indexed manifest. Rebuild it once after verifying their source.
            if (book is null && store.HasYomiChapterSlices(root, content))
                book = books.Open(content, cancellation, file.Id, root, file.SeriesKey, root);
            if (book?.Source.FileId != file.Id) continue;
            var chapters = books.WholeVolumeChapters(book, content, volume, verified, standalone, cancellation);
            if (chapters.Count == 0) continue;

            items.Remove(content);
            foreach (var (span, proof) in chapters)
            {
                if (proof is not null && standalone.Contains(proof))
                {
                    chapterEntries.Add(proof);
                    continue;
                }
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
                    FormattableString.Invariant($"yomi-chapter:{content}:{span.ChapterId}:{BookReader.PageRevision}:{span.FirstPage}:{span.LastPage}")));
                var id = Convert.ToHexStringLower(hash.AsSpan(0, 16));
                chapterEntries.Add(id);
                if (items.TryAdd(id, new(id, $"Vol. {volume}, Chapter {span.Chapter} · {Path.GetFileNameWithoutExtension(file.RelativePath)}",
                    volume, null, span.Chapter)))
                    slices.Add(new(id, content, span.FirstPage, span.LastPage - span.FirstPage + 1, BookReader.PageRevision, book.Manifest.Fingerprint));
            }
        }
        store.SaveYomiChapterSlices(root, slices);

        var repeated = items.Values.Where(item => item.FirstChapter is not null)
            .GroupBy(item => item.FirstChapter, StringComparer.Ordinal)
            .Where(group => group.Select(item => item.Volume).Distinct().Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var id in chapterEntries)
            if (items.TryGetValue(id, out var item) && !repeated.Contains(item.FirstChapter))
                items[id] = item with { Chapter = item.FirstChapter };

        // Mihon expects newest items first.
        var volumeOrder = items.Values.All(item => item.Volume is not null);
        return items.Values.OrderByDescending(item => volumeOrder && item.Volume is { } volume ? BookNumbers.SortKey(volume) : "", StringComparer.Ordinal)
            .ThenByDescending(item => item.FirstChapter is not null)
            .ThenByDescending(item => (item.FirstChapter ?? item.Volume) is { } label ? BookNumbers.SortKey(label) : "", StringComparer.Ordinal)
            .ThenByDescending(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ContentId, StringComparer.Ordinal)
            .ToList();
    }
}
