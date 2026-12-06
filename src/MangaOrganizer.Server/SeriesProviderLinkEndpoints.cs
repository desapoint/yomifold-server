using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record SeriesProviderLinkRequest(string? Provider, string? Id);

internal static class SeriesProviderLinkEndpoints
{
    public static void MapSeriesProviderLinks(this RouteGroupBuilder series)
    {
        var group = series.MapGroup("/provider-links");
        group.MapGet("", (Guid root, string seriesKey, LibraryStore store) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || store.ReadSeriesProviderLinks(root, seriesKey.ToLowerInvariant()) is not { } work)
                return Results.NotFound();
            return Results.Ok(work.Links);
        });

        group.MapPost("", async (Guid root, string seriesKey, SeriesProviderLinkRequest request, HttpContext context,
            IAntiforgery antiforgery, LibraryStore store, RankedMetadataCatalog catalog, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) ||
                request.Provider is not { Length: > 0 and <= 64 } provider || request.Id is not { Length: > 0 and <= 64 } id ||
                catalog.Find(provider) is not { } agent || !agent.IsValidId(id)) return Results.BadRequest();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !MetadataProviderSettings.IsEnabled(store, provider) ||
                store.ReadSeriesProviderLinks(root, seriesKey.ToLowerInvariant()) is not { } work) return Results.NotFound();

            try
            {
                var match = await agent.Read(id, cancellationToken);
                if (match?.Id is not { } found || ProviderIdentities.Normalize(provider, found) is not { } primary)
                    return Results.NotFound();

                return store.SaveSeriesProviderLinks(root, seriesKey.ToLowerInvariant(), work.SeriesId, primary, match.Upstream)
                    is { } saved ? Results.Ok(saved) : Results.Conflict(new
                    {
                        message = "This provider already has a different link, the ID belongs to another series, or this series changed.",
                    });
            }
            catch (MetadataLookupException error)
            {
                return MetadataProviderEndpoints.LookupFailure(error);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }
}
