using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record RemoteCoverOption(string Provider, string Id, string Label, string Thumbnail, string? Large);
internal sealed record ReviewedProviderCover(string Provider, string Id, string Thumbnail, string? Large, string? Intermediate,
    MetadataFieldOrigin Origin)
{
    public string Label => MetadataProviderSettings.Providers.FirstOrDefault(item => item.Id == Provider)?.Label ?? Provider;
    public RemoteCoverOption Option => new(Provider, Id, Label, Thumbnail, Large);

    internal static ReviewedProviderCover? From(CatalogMetadataMatch item)
    {
        if (item.Id is not { } id || item.Metadata.ProviderDetails is not { } details) return null;
        var large = MetadataAgent.ReviewedArtworkUrl(item.Provider, details.CoverLargeUrl);
        var intermediate = MetadataAgent.ReviewedArtworkUrl(item.Provider, details.CoverIntermediateUrl);
        var thumbnail = MetadataAgent.ReviewedArtworkUrl(item.Provider, details.CoverUrl) ?? intermediate ?? large;
        return thumbnail is null ? null : new(item.Provider, id, thumbnail, large, intermediate, item.Origin);
    }

    internal async Task<(PreparedSeriesCover? Cover, IResult? Error)> Prepare(MetadataAgent agent, CancellationToken cancellationToken)
    {
        var image = await agent.DownloadCover(Large, Thumbnail, cancellationToken, Intermediate, Provider);
        return image is null ? (null, Results.Json(new { message = "Could not save the reviewed provider cover. Try again." }, statusCode: 502)) :
            (new(null, new(image.Encoded, null, Label + " cover", image.SourceSha256), Origin: Origin), null);
    }
}

internal static class ProviderCoverEndpoints
{
    internal static void MapProviderCovers(this RouteGroupBuilder series)
    {
        series.MapGet("/provider-covers", async (Guid root, string seriesKey, LibraryStore store, RankedMetadataCatalog catalog,
            CancellationToken cancellationToken) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || store.ReadSeriesProviderLinks(root, seriesKey.ToLowerInvariant()) is not { } work)
                return Results.NotFound();
            var providers = store.ReadMetadataProviderPreferences().Where(item => item.AllowsManual);
            var covers = await Task.WhenAll(providers.Select(async provider =>
            {
                var identity = work.Links.FirstOrDefault(link => link.Provider == provider.Id);
                try { return identity is null ? null : await Read(catalog, identity, cancellationToken); }
                catch (MetadataLookupException) { return null; }
            }));
            return Results.Ok(covers.OfType<ReviewedProviderCover>().Select(cover => cover.Option));
        });

        series.MapPut("/provider-covers", async (Guid root, string seriesKey, SeriesProviderLinkRequest request, LibraryStore store,
            RankedMetadataCatalog catalog, MetadataAgent agent, IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                request.Provider is not { Length: > 0 and <= 32 } provider || request.Id is not { Length: > 0 and <= 64 } id)
                return Results.BadRequest();
            var key = seriesKey.ToLowerInvariant();
            var identity = new ProviderIdentity(provider, id);
            if (!MetadataProviderSettings.IsEnabled(store, provider) ||
                store.ReadSeriesProviderLinks(root, key) is not { } work || !work.Links.Contains(identity)) return Results.NotFound();

            try
            {
                if (await Read(catalog, identity, cancellationToken) is not { } cover) return Results.NotFound();
                var prepared = await cover.Prepare(agent, cancellationToken);
                if (prepared.Error is { } error) return error;
                return store.SetLinkedProviderCover(root, key, work.SeriesId, identity, prepared.Cover!)
                    ? Results.NoContent() : Results.Conflict(new { message = "The series or its provider link changed. Reopen cover options." });
            }
            catch (MetadataLookupException error) { return MetadataProviderEndpoints.LookupFailure(error); }
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    internal static async Task<ReviewedProviderCover?> Read(RankedMetadataCatalog catalog, ProviderIdentity identity,
        CancellationToken cancellationToken)
    {
        if (catalog.Find(identity.Provider) is not { } adapter || !adapter.IsValidId(identity.Id) ||
            await adapter.Read(identity.Id, cancellationToken) is not { Id: { } id } match ||
            ProviderIdentities.Normalize(match.Provider, id) != identity) return null;
        return ReviewedProviderCover.From(match);
    }
}
