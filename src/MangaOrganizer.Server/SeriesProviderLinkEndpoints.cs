using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record ProviderLinkEditRequest(ProviderLinkEdit?[]? Edits);
internal sealed record SeriesProviderLinkRequest(string? Provider, string? Id);

internal static class SeriesProviderLinkEndpoints
{
    public static void MapSeriesProviderLinks(this RouteGroupBuilder series)
    {
        var group = series.MapGroup("/provider-links");
        group.MapGet("", (Guid root, string seriesKey, bool? published, bool? allowEmpty, LibraryStore store) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || store.ReadSeriesProviderLinks(root, seriesKey.ToLowerInvariant(), published != false, allowEmpty == true) is not { } work)
                return Results.NotFound();
            return Results.Ok(work.Links);
        });

        group.MapMethods("", ["PATCH"], async (Guid root, string seriesKey, ProviderLinkEditRequest request,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery, IDataProtectionProvider protection) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                request.Edits is not { Length: >= 1 and <= 60 } edits) return Results.BadRequest();
            var key = seriesKey.ToLowerInvariant();
            var validated = edits.OfType<ProviderLinkEdit>().ToArray();
            if (validated.Length != edits.Length || validated.Select(edit => edit.Provider).Distinct().Count() != validated.Length)
                return Results.BadRequest();
            try
            {
                foreach (var edit in validated)
                {
                    if (edit.Provider is not { Length: > 0 and <= 64 } || !edit.Provider.All(char.IsAsciiLetterOrDigit) ||
                        edit.Expected is { Length: > 2048 }) return Results.BadRequest();
                    if (edit.Id is null) continue;
                    if (edit.Id.Length > 2048 || edit.Review is not { Length: > 0 and <= 262144 } review) return Results.BadRequest();
                    var document = JsonSerializer.Deserialize<MetadataReviewDocument>(MetadataCompositionEndpoints.Protector(protection).Unprotect(review));
                    if (document is null || document.Root != root || document.Key != key ||
                        document.Links.GetValueOrDefault(edit.Provider)?.Id != edit.Id) return Results.BadRequest();
                }
            }
            catch (Exception error) when (error is JsonException or CryptographicException) { return Results.BadRequest(); }
            return store.SaveEditedProviderLinks(root, key, validated) is { } saved ? Results.Ok(saved) :
                Results.Conflict(new { message = "A link changed or already belongs to another series." });
        }).WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024));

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
