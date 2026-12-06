using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal static class AniListCoverRefreshEndpoints
{
    private sealed record ReviewedArtwork(string? Revision, string? Digest);
    private sealed record LatestArtwork(LinkedMetadata Original, string Revision, MetadataSourceReading Source,
        ProviderCoverDownload Download, EncodedCoverFingerprint Fingerprint);

    public static void MapAniListCoverRefresh(this RouteGroupBuilder series)
    {
        var refresh = series.MapGroup("/cover-preference/anilist");
        refresh.MapPost("", async (Guid root, string seriesKey, LibraryStore store, MetadataAgent agent,
            HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
            var (latest, error) = await ReadLatest(root, seriesKey.ToLowerInvariant(), store, agent, cancellationToken);
            if (latest is null) return error!;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Cover-Revision"] = latest.Revision;
            context.Response.Headers["X-Cover-Digest"] = latest.Fingerprint.Sha256;
            context.Response.Headers["X-Cover-Width"] = latest.Fingerprint.Width.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers["X-Cover-Height"] = latest.Fingerprint.Height.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers["X-Cover-Matches"] = latest.Original.Cover?.Matches(latest.Download, latest.Fingerprint) == true ? "true" : "false";
            return Results.Bytes(latest.Download.Encoded, CoverCache.MediaType(latest.Download.Encoded));
        });
        refresh.MapPut("", async (Guid root, string seriesKey, ReviewedArtwork reviewed, LibraryStore store, MetadataAgent agent,
            HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                reviewed.Revision is null || !LibraryEndpoints.IsSeriesKey(reviewed.Revision) ||
                reviewed.Digest is null || !LibraryEndpoints.IsSeriesKey(reviewed.Digest)) return Results.BadRequest();
            var key = seriesKey.ToLowerInvariant();
            var (latest, error) = await ReadLatest(root, key, store, agent, cancellationToken, reviewed.Revision);
            if (latest is null) return error!;
            if (latest.Fingerprint.Sha256 != reviewed.Digest) return Changed();
            if (latest.Original.Cover?.Matches(latest.Download, latest.Fingerprint) == true) return Results.NoContent();
            var metadata = MetadataRefreshPlan.Apply(latest.Original.Metadata, new Dictionary<string, MetadataSourceReading> { ["cover"] = latest.Source });
            var picture = new SeriesCoverPicture(latest.Download.Encoded, null, "AniList cover", latest.Download.SourceSha256);
            return store.ApplyMetadataRefresh(root, key, latest.Original, metadata, replaceTags: false, picture, usesArchives: false)
                ? Results.NoContent() : Changed();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    private static async Task<(LatestArtwork? Latest, IResult? Error)> ReadLatest(Guid root, string key, LibraryStore store,
        MetadataAgent agent, CancellationToken cancellationToken, string? expectedRevision = null)
    {
        if (!MetadataProviderSettings.IsEnabled(store, "anilist")) return (null, Results.NotFound());
        if (store.ReadLibraryMetadata(root, key, readArchives: false, readArtwork: true).Linked is not { Metadata.ProviderId: { } providerId } original)
            return (null, Results.NotFound(new { message = "Link the series to AniList before checking its cover." }));
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { original.Id, original.Revision, original.Cover })));
        if (expectedRevision is not null && revision != expectedRevision) return (null, Changed());
        try
        {
            if (await agent.Read(providerId, cancellationToken) is not { } match || match.ProviderId != providerId ||
                MetadataAgent.CoverUrl(match.ProviderDetails.CoverUrl) is not { } thumbnail)
                return (null, Results.NotFound(new { message = "AniList did not provide a cover for this series." }));
            var fetchedAt = store.CacheAniListMetadata(original.Id, match, DateTimeOffset.UtcNow);
            var download = await agent.DownloadCover(match.ProviderDetails.CoverLargeUrl, thumbnail, cancellationToken, match.ProviderDetails.CoverIntermediateUrl);
            if (download is null || CoverCache.Fingerprint(download.Encoded) is not { } fingerprint)
                return (null, ProviderError("Could not download the latest AniList cover."));
            store.CacheAniListArtwork(original.Id, providerId, fetchedAt, new(Convert.ToHexStringLower(download.SourceSha256), fingerprint));
            return (new(original, revision, new(match.ToMetadata(), MetadataRefreshPlan.AniList(providerId, fetchedAt)), download, fingerprint), null);
        }
        catch (MetadataLookupException error)
        {
            return (null, ProviderError(error.Message));
        }
    }

    private static IResult Changed() => Results.Conflict(new { message = "The cover or series changed. Check for an updated cover again." });
    private static IResult ProviderError(string message) => Results.Json(new { message }, statusCode: StatusCodes.Status502BadGateway);
}
