using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record SeriesCoverChange(string? CandidateId, bool UseProvider, int? ProviderId = null);
internal sealed record ReviewedCoverChoice(string? Kind, string? CandidateId = null, int? ProviderId = null, string? Source = null, string? Id = null)
{
    public bool IsValid(int? providerId, bool reviewed = false) => ((Source is null && Id is null) || Kind == "provider") && Kind switch
    {
        "automatic" => CandidateId is null && ProviderId is null,
        "local" => CandidateId is { } id && LibraryEndpoints.IsSeriesKey(id) && ProviderId is null,
        "anilist" => CandidateId is null && ProviderId is > 0 && ProviderId == providerId,
        "provider" => reviewed && CandidateId is null && ProviderId is null && (Source is null || Source.Length is > 0 and <= 32) &&
            (Id is null || Source is not null && Id.Length is > 0 and <= 64),
        _ => false,
    };

    public async Task<(PreparedSeriesCover? Cover, IResult? Error)> Prepare(SeriesMetadata? metadata, MetadataAgent agent,
        CancellationToken cancellationToken, ReviewedProviderCover[]? reviewedCovers = null)
    {
        if (Kind == "provider")
        {
            if (Source is { } provider)
            {
                var selected = reviewedCovers?.FirstOrDefault(cover => cover.Provider == provider && (Id is null || cover.Id == Id));
                return selected is null ? (null, Results.Conflict(new { message = "The provider cover changed. Review the match again." })) :
                    await selected.Prepare(agent, cancellationToken);
            }
            var artwork = metadata?.ProviderDetails;
            if (metadata?.FieldOrigins?.GetValueOrDefault("cover") is not { } origin ||
                MetadataAgent.ReviewedArtworkUrl(origin.Source, artwork?.CoverUrl) is not { } source)
                return (null, Results.Conflict(new { message = "The provider cover changed. Review the match again." }));
            var image = await agent.DownloadCover(artwork?.CoverLargeUrl, source, cancellationToken, artwork?.CoverIntermediateUrl, origin.Source);
            if (image is null)
                return (null, Results.Json(new { message = "Could not save the reviewed provider cover. Try again." }, statusCode: 502));
            var label = origin.Source == "anilist" ? "AniList cover" : "MangaDex cover";
            return (new(null, new(image.Encoded, null, label, image.SourceSha256), Origin: origin), null);
        }
        if (Kind != "anilist") return (new(CandidateId, null), null);

        var details = metadata?.ProviderDetails;
        if (metadata?.ProviderId != ProviderId || MetadataAgent.CoverUrl(details?.CoverUrl) is not { } thumbnail)
            return (null, Results.Conflict(new { message = "The AniList cover changed. Review the match again." }));

        var large = MetadataAgent.CoverUrl(details?.CoverLargeUrl);
        var intermediate = MetadataAgent.CoverUrl(details?.CoverIntermediateUrl);
        var cover = await agent.DownloadCover(large, thumbnail, cancellationToken, intermediate);
        if (cover is null)
            return (null, Results.Json(new { message = "Could not save a local copy of the AniList cover. Try again." }, statusCode: 502));

        return (new(null, new(cover.Encoded, null, "AniList cover", cover.SourceSha256), ProviderId, thumbnail, large, intermediate), null);
    }
}

internal static class SeriesCoverEndpoints
{
    public static void MapSeriesCovers(this RouteGroupBuilder library)
    {
        var series = library.MapGroup("/{root:guid}/series/{seriesKey}");
        series.MapAniListCoverRefresh();
        series.MapProviderCovers();
        series.MapGet("/cover-options", (Guid root, string seriesKey, bool? published, int? offset, int? limit, string? fileId, LibraryStore store) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !LibraryEndpoints.IsValidPage(offset, limit) || (fileId is not null && !LibraryEndpoints.IsFileId(fileId))) return Results.BadRequest();
            return store.ReadCoverChoices(root, seriesKey.ToLowerInvariant(), published == true, offset ?? 0, limit ?? 20, fileId?.ToLowerInvariant()) is { } options
                ? Results.Ok(options) : Results.NotFound();
        });

        series.MapGet("/cover-options/{candidate}", (Guid root, string seriesKey, string candidate, bool? published, LibraryStore store,
            HttpContext context) =>
            LibraryEndpoints.IsSeriesKey(seriesKey) && LibraryEndpoints.IsSeriesKey(candidate)
                ? LibraryEndpoints.CoverResult(context, store.ReadCoverCandidate(root, seriesKey.ToLowerInvariant(), candidate, published == true))
                : Results.NotFound());

        series.MapPut("/cover-preference", async (Guid root, string seriesKey, bool? published, SeriesCoverChange change,
            LibraryStore store, MetadataAgent agent, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                (change.CandidateId is null ? !change.UseProvider : change.UseProvider || !LibraryEndpoints.IsSeriesKey(change.CandidateId)))
                return Results.BadRequest();

            var key = seriesKey.ToLowerInvariant();
            if (change.UseProvider)
            {
                if (!MetadataProviderSettings.IsEnabled(store, "anilist")) return Results.NotFound();
                if (store.ReadProviderCoverSource(root, key, published == true) is not { } source) return Results.NotFound();
                if (change.ProviderId is { } providerId && providerId != source.ProviderId)
                    return Results.Conflict(new { message = "The AniList link changed. Reopen the cover options." });
                var cover = await agent.DownloadCover(source.Large, source.Thumbnail, cancellationToken, source.Intermediate);
                if (cover is null)
                    return Results.Json(new { message = "Could not save a local copy of the AniList cover. Try again." }, statusCode: 502);

                return store.SetSeriesCover(root, key, published == true, upload: cover.Encoded, expectedProvider: source, sourceSha256: cover.SourceSha256)
                    ? Results.NoContent() : Results.Conflict(new { message = "The AniList cover changed while downloading. Reopen the cover options." });
            }
            return store.SetSeriesCover(root, key, published == true, change.CandidateId)
                ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapPut("/cover-upload", async (Guid root, string seriesKey, bool? published, LibraryStore store, HttpContext context,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
            if (context.Request.ContentLength is not { } length || length is < 24 or > RasterImage.MaxSourceCoverBytes)
                return Results.BadRequest(new { message = $"Choose a JPEG, PNG or WebP image up to {RasterImage.MaxSourceCoverMiB} MiB." });
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = RasterImage.MaxSourceCoverBytes;

            var buffer = new byte[(int)length];
            try
            {
                await context.Request.Body.ReadExactlyAsync(buffer, cancellationToken);
            }
            catch (EndOfStreamException)
            {
                return Results.BadRequest(new { message = "The image upload was incomplete." });
            }
            if (RasterImage.Inspect(buffer) is not { } image || CoverCache.Encode(image) is not { } encoded)
                return Results.BadRequest(new { message = "Choose a valid JPEG, PNG or WebP image within the supported dimensions." });

            return store.SetSeriesCover(root, seriesKey.ToLowerInvariant(), published == true, upload: encoded)
                ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(RasterImage.MaxSourceCoverBytes));

        series.MapDelete("/cover-preference", async (Guid root, string seriesKey, bool? published, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
            return store.SetSeriesCover(root, seriesKey.ToLowerInvariant(), published == true) ? Results.NoContent() : Results.NotFound();
        });

        series.MapPost("/refresh-automatic-cover", async (Guid root, string seriesKey, bool? published, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
            return store.RefreshSeriesAutomaticCover(root, seriesKey.ToLowerInvariant(), published == true)
                ? Results.NoContent() : Results.NotFound();
        });
    }
}
