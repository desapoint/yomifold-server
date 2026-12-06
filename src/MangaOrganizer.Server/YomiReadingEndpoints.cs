using Microsoft.AspNetCore.Antiforgery;
using System.Net.Http.Headers;

namespace MangaOrganizer.Server;

internal static class YomiReadingEndpoints
{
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
            if (context.User.Identity?.IsAuthenticated != true && !IsReaderRequest(context))
                return ValueTask.FromResult<object?>(Results.Unauthorized());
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

        reading.MapGet("/series/{root:guid}/{key}", (Guid root, string key, LibraryStore store, CancellationToken cancellation) =>
        {
            if (ReadPublishedSeries(store, root, key, includeCoverRevision: true) is not { } series) return Results.NotFound();
            var chapters = ReadItems(store, root, series.Key, cancellation)
                .Select(item => new { item.ContentId, item.Title, item.Chapter });
            var metadata = store.ReadPublishedMetadata(root, series.Key);
            return Results.Ok(new
            {
                series.Title, series.HasCover, series.CoverRevision, Chapters = chapters,
                Author = metadata?.Author, Artist = metadata?.Artist, Description = metadata?.Summary,
            });
        });

        reading.MapGet("/series/{root:guid}/{key}/cover", async (Guid root, string key, LibraryStore store, MetadataAgent agent,
            HttpContext context, CancellationToken cancellation) =>
        {
            if (ReadPublishedSeries(store, root, key) is not { CoverSeriesKey: { } coverKey } ||
                store.ReadCover(root, coverKey) is not { } cover)
                return LibraryEndpoints.CoverResult(context, null);
            var data = cover.Data;
            if (data is null && cover is { ProviderUrl: { } providerUrl, Provider: { } provider })
                data = (await agent.DownloadCover(null, providerUrl, cancellation, null, provider))?.Encoded;
            return LibraryEndpoints.CoverResult(context, data);
        });

        reading.MapGet("/chapters/{root:guid}/{contentId}", (Guid root, string contentId, BookReader books, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryContentId(contentId, out var content)) return Results.NotFound();
            return books.Open(content, cancellation, publishedRoot: root) is { } book
                ? Results.Ok(new { PageCount = book.Pages.Count, BookReader.PageRevision }) : ReaderEndpoints.Unavailable();
        });

        reading.MapGet("/chapters/{root:guid}/{contentId}/pages/{index:int}", (Guid root, string contentId, int index,
            string? revision, BookReader books, LibraryStore store, HttpContext context, CancellationToken cancellation) =>
            ReaderEndpoints.ReadPage(context, books, store, contentId, index, revision, cancellation, publishedRoot: root));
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

    private static IReadOnlyList<ReadingItem> ReadItems(LibraryStore store, Guid root, string key, CancellationToken cancellation)
    {
        const int pageSize = 500;
        var items = new Dictionary<string, ReadingItem>(StringComparer.Ordinal);
        for (var offset = 0; ; offset += pageSize)
        {
            cancellation.ThrowIfCancellationRequested();
            var page = store.ReadFiles(root, offset, pageSize, key, "", null, "library", includeCoverage: true);
            foreach (var file in page.Items)
            {
                if (file.ContentId is null || file.Extension is not ("cbz" or "zip" or "cbr" or "rar") || file.PageCount == 0) continue;
                var chapters = file.Coverage?.Chapters ?? [];
                var volume = file.Coverage?.Volume ?? file.Volume;
                var name = Path.GetFileNameWithoutExtension(file.RelativePath);
                var title = file.Coverage?.MultipleVolumes == true ? name
                    : file.Coverage?.WholeVolume == true && volume is not null ? $"Volume {volume}"
                    : chapters is [var chapter] ? volume is null ? $"Chapter {chapter}" : $"Vol. {volume}, Chapter {chapter}"
                    : volume is not null ? $"Volume {volume}"
                    : chapters.Length != 0 ? $"Chapters {string.Join(", ", chapters)}" : name;
                items.TryAdd(file.ContentId, new(file.ContentId, title == name ? name : $"{title} · {name}", volume,
                    volume is null && file.Coverage?.MultipleVolumes != true && chapters is [var single] ? single : null,
                    chapters.OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).FirstOrDefault()));
            }
            if (page.Items.Count < pageSize || offset + page.Items.Count >= page.Total) break;
        }

        // Mihon expects newest items first. Whole volumes remain a single readable archive.
        var volumeOrder = items.Values.All(item => item.Volume is not null);
        return items.Values.OrderByDescending(item => volumeOrder && item.Volume is { } volume ? BookNumbers.SortKey(volume) : "", StringComparer.Ordinal)
            .ThenByDescending(item => item.FirstChapter is not null)
            .ThenByDescending(item => (item.FirstChapter ?? item.Volume) is { } label ? BookNumbers.SortKey(label) : "", StringComparer.Ordinal)
            .ThenByDescending(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ContentId, StringComparer.Ordinal)
            .ToList();
    }
}
