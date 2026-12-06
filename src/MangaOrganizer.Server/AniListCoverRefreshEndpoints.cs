using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

// Route compatibility only. All artwork verification and approval are provider-neutral.
internal static class AniListCoverRefreshEndpoints
{
    public static void MapAniListCoverRefresh(this RouteGroupBuilder series)
    {
        var refresh = series.MapGroup("/cover-preference/anilist");
        refresh.MapPost("", async (Guid root, string seriesKey, LibraryStore store, RankedMetadataCatalog catalog, MetadataAgent agent,
            HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
            var identity = store.ReadSeriesProviderLinks(root, seriesKey.ToLowerInvariant())?.Links.FirstOrDefault(link => link.Provider == "anilist");
            return identity is null ? Results.NotFound() : await ProviderCoverEndpoints.CheckArtwork(root, seriesKey, identity.Provider,
                identity.Id, store, catalog, agent, context, antiforgery, cancellationToken);
        });
        refresh.MapPut("", async (Guid root, string seriesKey, ProviderCoverEndpoints.ReviewedArtwork reviewed, LibraryStore store,
            RankedMetadataCatalog catalog, MetadataAgent agent, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
            var identity = store.ReadSeriesProviderLinks(root, seriesKey.ToLowerInvariant())?.Links.FirstOrDefault(link => link.Provider == "anilist");
            return identity is null ? Results.NotFound() : await ProviderCoverEndpoints.ConfirmArtwork(root, seriesKey, identity.Provider,
                identity.Id, reviewed, store, catalog, agent, context, antiforgery, cancellationToken);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }
}
