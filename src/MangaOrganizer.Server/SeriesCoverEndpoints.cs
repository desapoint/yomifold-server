using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record SeriesCoverChange(string? CandidateId);
internal sealed record ReviewedCoverChoice(string? Kind, string? CandidateId = null, string? Source = null, string? Id = null)
{
    public bool IsValid() => Kind switch
    {
        "automatic" => CandidateId is null && Source is null && Id is null,
        "local" => CandidateId is { } id && LibraryEndpoints.IsSeriesKey(id) && Source is null && Id is null,
        "provider" => CandidateId is null && Source is { Length: > 0 and <= 32 } && Id is { Length: > 0 and <= 64 },
        _ => false,
    };

    public async Task<(PreparedSeriesCover? Cover, IResult? Error)> Prepare(ProviderArtworkService agent,
        CancellationToken cancellationToken, ReviewedProviderCover[]? reviewedCovers = null)
    {
        if (Kind != "provider") return (new(CandidateId, null), null);
        var selected = reviewedCovers?.FirstOrDefault(cover => cover.Provider == Source && cover.Id == Id);
        return selected is null ? (null, Results.Conflict(new { message = "The provider cover changed. Review the match again." })) :
            await selected.Prepare(agent, cancellationToken);
    }
}

internal static class SeriesCoverEndpoints
{
    public static void MapSeriesCovers(this RouteGroupBuilder library)
    {
        var series = library.MapGroup("/{root:guid}/series/{seriesKey}");
        series.MapProviderCovers();
        series.MapGet("/cover-options", (Guid root, string seriesKey, bool? published, int? offset, int? limit, string? fileId, LibraryStore store) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !LibraryEndpoints.IsValidPage(offset, limit) || (fileId is not null && !LibraryEndpoints.IsFileId(fileId))) return Results.BadRequest();
            return store.ReadCoverChoices(root, seriesKey.ToLowerInvariant(), published == true, offset ?? 0, limit ?? 20, fileId?.ToLowerInvariant()) is { } options
                ? Results.Ok(options) : Results.NotFound();
        });

        series.MapGet("/cover-options/{candidate}", (Guid root, string seriesKey, string candidate, bool? published, LibraryStore store,
            HttpContext context) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !LibraryEndpoints.IsSeriesKey(candidate)) return Results.NotFound();
            var cover = store.ReadCoverCandidate(root, seriesKey.ToLowerInvariant(), candidate, published == true,
                LibraryEndpoints.KnownCoverTags(context));
            return LibraryEndpoints.CoverResult(context, cover?.Data, cover?.ETag);
        });

        series.MapPut("/cover-preference", async (Guid root, string seriesKey, bool? published, SeriesCoverChange change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                change.CandidateId is not { } candidate || !LibraryEndpoints.IsSeriesKey(candidate)) return Results.BadRequest();
            return store.SetSeriesCover(root, seriesKey.ToLowerInvariant(), published == true, candidate)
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
