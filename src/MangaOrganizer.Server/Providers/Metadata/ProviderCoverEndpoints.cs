using System.Security.Cryptography;
using System.Text.Json;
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
        var large = ProviderArtworkUrls.Validate(item.Provider, details.CoverLargeUrl);
        var intermediate = ProviderArtworkUrls.Validate(item.Provider, details.CoverIntermediateUrl);
        var thumbnail = ProviderArtworkUrls.Validate(item.Provider, details.CoverUrl) ?? intermediate ?? large;
        return thumbnail is null ? null : new(item.Provider, id, thumbnail, large, intermediate, item.Origin);
    }

    internal async Task<(PreparedSeriesCover? Cover, IResult? Error)> Prepare(ProviderArtworkService agent, CancellationToken cancellationToken)
    {
        var result = await agent.DownloadCoverDetailed(Large, Thumbnail, cancellationToken, Intermediate, Provider, retryUnavailable: true);
        if (result.Failure is { } failure) return (null, MetadataProviderEndpoints.LookupFailure(failure));
        var image = result.Image;
        return image is null ? (null, Results.Json(new { message = "Could not save the reviewed provider cover. Try again." }, statusCode: 502)) :
            (new(null, new(image.Encoded, null, Label + " cover", image.SourceSha256, ETag: image.ETag), Origin: Origin), null);
    }
}

internal static class ProviderCoverEndpoints
{
    private sealed record RefreshedOption(RemoteCoverOption Cover, string Revision, string Digest, int Width, int Height, bool Matches);
    private sealed record ReviewedArtwork(string? Revision, string? Digest);
    private sealed record CoverReview(LinkedMetadata Work, ProviderIdentity Identity, string Revision,
        ReviewedProviderCover Cover, ProviderCoverDownload Download, EncodedCoverFingerprint Fingerprint);

    internal static void MapProviderCovers(this RouteGroupBuilder series)
    {
        series.MapPost("/provider-covers/refresh", CheckAllArtwork);
        var refresh = series.MapGroup("/provider-covers/{provider}/{id}/refresh");
        refresh.MapPost("", CheckArtwork);
        refresh.MapPut("", ConfirmArtwork).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapGet("/provider-covers", async (Guid root, string seriesKey, LibraryStore store, RankedMetadataCatalog catalog,
            CancellationToken cancellationToken) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || store.ReadSeriesProviderLinks(root, seriesKey.ToLowerInvariant()) is not { } work)
                return Results.NotFound();
            var providers = store.ReadMetadataProviderPreferences().Where(item => item.AllowsManual);
            var covers = await Task.WhenAll(providers.Select(async provider =>
            {
                var identity = work.Links.FirstOrDefault(link => link.Provider == provider.Id);
                try { return identity is null ? null : await Read(catalog, identity, cancellationToken, priority: ProviderRequestPriority.Display); }
                catch (MetadataLookupException) { return null; }
            }));
            return Results.Ok(covers.OfType<ReviewedProviderCover>().Select(cover => cover.Option));
        });

        series.MapPut("/provider-covers", async (Guid root, string seriesKey, SeriesProviderLinkRequest request, LibraryStore store,
            RankedMetadataCatalog catalog, ProviderArtworkService agent, IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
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

    private static async Task<IResult> CheckAllArtwork(Guid root, string seriesKey, LibraryStore store,
        RankedMetadataCatalog catalog, ProviderArtworkService agent, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
        var key = seriesKey.ToLowerInvariant();
        if (store.ReadLibraryMetadata(root, key, readArchives: false, readArtwork: true).Linked is not { } work)
            return Results.NotFound();

        var providers = store.ReadMetadataProviderPreferences().Where(provider => provider.AllowsManual)
            .Select(provider => (Provider: provider, Identity: work.ProviderLinks?.FirstOrDefault(link => link.Provider == provider.Id)))
            .Where(entry => entry.Identity is not null && catalog.Find(entry.Provider.Id) is not null);
        var results = await Task.WhenAll(providers.Select(async entry =>
        {
            var (review, _) = await ReadLatest(root, key, work, entry.Identity!, catalog, agent, cancellationToken);
            var option = review is null ? null : new RefreshedOption(review.Cover.Option with { Large = review.Download.Url },
                review.Revision, review.Fingerprint.Sha256, review.Fingerprint.Width, review.Fingerprint.Height,
                review.Work.Cover?.Matches(review.Download, review.Fingerprint) == true);
            return (entry.Provider.Id, Option: option);
        }));
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            Covers = results.Select(result => result.Option).OfType<RefreshedOption>(),
            Unavailable = results.Where(result => result.Option is null).Select(result => result.Id),
        });
    }

    private static async Task<IResult> CheckArtwork(Guid root, string seriesKey, string provider, string id, LibraryStore store,
        RankedMetadataCatalog catalog, ProviderArtworkService agent, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
        var (review, error) = await ReadLatest(root, seriesKey.ToLowerInvariant(), provider, id, store, catalog, agent, cancellationToken);
        if (review is null) return error!;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Cover-Revision"] = review.Revision;
        context.Response.Headers["X-Cover-Digest"] = review.Fingerprint.Sha256;
        context.Response.Headers["X-Cover-Width"] = review.Fingerprint.Width.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers["X-Cover-Height"] = review.Fingerprint.Height.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers["X-Cover-Matches"] = review.Work.Cover?.Matches(review.Download, review.Fingerprint) == true ? "true" : "false";
        return Results.Bytes(review.Download.Encoded, CoverCache.MediaType(review.Download.Encoded));
    }

    private static async Task<IResult> ConfirmArtwork(Guid root, string seriesKey, string provider, string id, ReviewedArtwork reviewed,
        LibraryStore store, RankedMetadataCatalog catalog, ProviderArtworkService agent, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
            reviewed.Revision is null || !LibraryEndpoints.IsSeriesKey(reviewed.Revision) ||
            reviewed.Digest is null || !LibraryEndpoints.IsSeriesKey(reviewed.Digest)) return Results.BadRequest();
        var key = seriesKey.ToLowerInvariant();
        var (review, error) = await ReadLatest(root, key, provider, id, store, catalog, agent, cancellationToken, reviewed.Revision);
        if (review is null) return error!;
        if (review.Fingerprint.Sha256 != reviewed.Digest) return Changed();
        var picture = new SeriesCoverPicture(review.Download.Encoded, null, review.Cover.Label + " cover", review.Download.SourceSha256,
            ETag: review.Download.ETag);
        return store.ApplyReviewedProviderCover(root, key, review.Work, review.Identity, picture, review.Cover.Origin)
            ? Results.NoContent() : Changed();
    }

    private static IResult Changed() => Results.Conflict(new { message = "The cover, provider link or series changed. Check for updated artwork again." });

    private static async Task<(CoverReview? Review, IResult? Error)> ReadLatest(Guid root, string key, string provider, string id,
        LibraryStore store, RankedMetadataCatalog catalog, ProviderArtworkService agent, CancellationToken cancellationToken, string? expectedRevision = null)
    {
        if (provider.Length > 32 || id.Length > 64 || ProviderIdentities.Normalize(provider, id) is not { } identity ||
            !MetadataProviderSettings.IsEnabled(store, identity.Provider) ||
            store.ReadLibraryMetadata(root, key, readArchives: false, readArtwork: true).Linked is not { } work ||
            work.ProviderLinks?.Contains(identity) != true)
            return (null, Results.NotFound(new { message = "Choose an enabled provider linked to this series." }));
        return await ReadLatest(root, key, work, identity, catalog, agent, cancellationToken, expectedRevision);
    }

    private static async Task<(CoverReview? Review, IResult? Error)> ReadLatest(Guid root, string key, LinkedMetadata work,
        ProviderIdentity identity, RankedMetadataCatalog catalog, ProviderArtworkService agent, CancellationToken cancellationToken,
        string? expectedRevision = null)
    {
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { root, key, work.Id, work.Revision, work.Cover, identity })));
        if (expectedRevision is not null && revision != expectedRevision) return (null, Changed());
        try
        {
            if (await Read(catalog, identity, cancellationToken, refresh: true) is not { } cover)
                return (null, Results.NotFound(new { message = "The linked provider did not supply a cover." }));
            var result = await agent.DownloadCoverDetailed(cover.Large, cover.Thumbnail, cancellationToken, cover.Intermediate, cover.Provider, refresh: true);
            if (result.Failure is { } failure) return (null, MetadataProviderEndpoints.LookupFailure(failure));
            var download = result.Image;
            if (download is null || CoverCache.Fingerprint(download.Encoded, download.ETag) is not { } fingerprint)
                return (null, Results.Json(new { message = "Could not download the updated provider cover." }, statusCode: 502));
            await agent.DownloadCover(null, cover.Thumbnail, cancellationToken, null, cover.Provider);
            return (new(work, identity, revision, cover, download, fingerprint), null);
        }
        catch (MetadataLookupException error) { return (null, MetadataProviderEndpoints.LookupFailure(error)); }
    }

    internal static async Task<ReviewedProviderCover?> Read(RankedMetadataCatalog catalog, ProviderIdentity identity,
        CancellationToken cancellationToken, bool refresh = false, ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        if (catalog.Find(identity.Provider) is not { } adapter || !adapter.IsValidId(identity.Id)) return null;
        var match = refresh
            ? await adapter.ReadForRefresh(identity.Id, cancellationToken, true, priority)
            : await adapter.Read(identity.Id, cancellationToken, priority);
        if (match is not { Id: { } id } ||
            ProviderIdentities.Normalize(match.Provider, id) != identity) return null;
        return ReviewedProviderCover.From(match);
    }
}
