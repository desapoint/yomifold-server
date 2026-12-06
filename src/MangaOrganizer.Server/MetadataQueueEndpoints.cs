using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record MetadataQueueRefresh(MetadataQueueLocation[]? Items);
internal sealed record MetadataSuggestionConfirmation(string? Revision, int? ProviderId = null, SeriesFileReview[]? ReviewFiles = null,
    ReviewedCoverChoice? Cover = null, long? ImportRevision = null, string? DraftRevision = null,
    MetadataCandidateRef? Lead = null, MetadataCandidateRef?[]? Candidates = null, string? Mode = null, bool? CombineLists = null,
    bool AutomaticOnly = false);

internal static class MetadataQueueEndpoints
{
    public static void MapMetadataQueue(this RouteGroupBuilder api)
    {
        var queue = api.MapGroup("/metadata-suggestions").RequireAuthorization();
        queue.MapGet("", (Guid? root, string? search, int? offset, int? limit, LibraryStore store) =>
            LibraryEndpoints.IsValidPage(offset, limit) && (search?.Length ?? 0) <= 160
                ? Results.Ok(store.ReadMetadataQueue(root, search?.Trim() ?? "", offset ?? 0, limit ?? 50))
                : Results.BadRequest());

        queue.MapPost("/refresh", async (MetadataQueueRefresh request, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || request.Items is not { Length: > 0 and <= 50 } items ||
                items.Any(item => item?.SeriesKey is not { } key || !LibraryEndpoints.IsSeriesKey(key)))
                return Results.BadRequest();
            var normalized = items.Select(item => item with { SeriesKey = item.SeriesKey.ToLowerInvariant() }).Distinct().ToArray();
            return Results.Accepted(value: new { queued = store.RefreshMetadataSuggestions(normalized) });
        }).WithMetadata(new RequestSizeLimitAttribute(16 * 1024));

        queue.MapPost("/{root:guid}/{series}", async (Guid root, string series, MetadataSuggestionConfirmation input,
            LibraryStore store, MetadataAgent agent, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            // Accept provider-qualified identities. Numeric IDs are accepted only for older clients.
            var lead = input.Lead ?? (input.ProviderId is > 0 ? new MetadataCandidateRef("anilist",
                input.ProviderId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) : null);
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(series) ||
                input.Revision is not { Length: 32 } revision || !revision.All(char.IsAsciiHexDigit) ||
                lead is null || input.Lead is not null && input.ProviderId is not null ||
                input.Candidates is { Length: > 6 } || input.Mode is not (null or "single" or "combined") ||
                !SeriesFileReview.IsValid(input.ReviewFiles))
                return Results.BadRequest(new { message = "Could not verify this confirmation. Refresh the page and try again." });
            try
            {
                var key = series.ToLowerInvariant();
                var reviewedRevision = revision.ToLowerInvariant();
                var request = new MetadataCompositionRequest(lead, input.Lead is null ? [] : input.Candidates,
                    input.Lead is null ? "single" : input.Mode, input.CombineLists, AutomaticOnly: input.AutomaticOnly);
                var review = store.ReadCachedSuggestionReview(root, key, reviewedRevision, request);
                if (review is null) return Results.Conflict(new { message = "This match or series changed. Refresh the list and review the current suggestion." });
                var metadata = review.Restore();
                PreparedSeriesCover? cover = null;
                if (input.Cover is { } selection)
                {
                    if (!selection.IsValid(metadata.ProviderId, reviewed: true)) return Results.BadRequest();
                    if (selection.Kind == "anilist")
                        selection = new("provider", Source: "anilist", Id: selection.ProviderId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var preparation = await selection.Prepare(metadata, agent, cancellationToken, review.Covers);
                    if (preparation.Error is { } error) return error;
                    cover = preparation.Cover;
                }
                var saved = store.SaveMetadata(root, key, metadata, published: false, useProviderTags: false, linkOnly: false,
                    removeAniListLink: false, expectedAniListId: null, input.ReviewFiles, cover, providerReference: null,
                    input.ImportRevision, input.DraftRevision, composedReview: true,
                    suggestionRevision: reviewedRevision, suggestionProviders: review.SuggestionProviders, confirmSuggestion: true);
                return saved is not null ? Results.Ok(saved) :
                    Results.Conflict(new { message = "This match or series changed. Refresh the list and review the current suggestion." });
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            {
                return Results.Json(new { message = "The catalog is finishing another update. Try confirming again in a moment." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024));
    }
}
