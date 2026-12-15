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

        group.MapPost("/validate", async (Guid root, string seriesKey, bool? published, ProviderIdentity?[]? links,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                links is not { Length: <= 60 } || links.Any(link => link is null ||
                    link.Provider is not { Length: > 0 and <= 64 } || !link.Provider.All(char.IsAsciiLetterOrDigit) ||
                    link.Id is not { Length: > 0 and <= 2048 } || link.Id.Any(char.IsControl)))
                return Results.BadRequest(new { message = "Invalid provider identity. Review the selected provider and ID." });
            return store.ReadProviderLinkStatuses(root, seriesKey.ToLowerInvariant(), published != false,
                links.OfType<ProviderIdentity>().Distinct().ToArray()) is { } statuses ? Results.Ok(statuses) : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(256 * 1024));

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
            string? failure = null;
            return store.SaveEditedProviderLinks(root, key, validated, message => failure = message) is { } saved ? Results.Ok(saved) :
                Results.Conflict(new { message = failure ?? "The series association changed. Refresh the editor and review the links." });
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
                if (ProviderIdentities.Normalize(provider, id) is not { } primary ||
                    await LinkedCatalogMetadata.RefreshListing(store, agent, primary, cancellationToken) is not { } match)
                    return Results.NotFound();

                string? failure = null;
                return store.SaveSeriesProviderLinks(root, seriesKey.ToLowerInvariant(), work.SeriesId, primary, match.Metadata.ProviderIdentities, message => failure = message)
                    is { } saved ? Results.Ok(saved) : Results.Conflict(new
                    {
                        message = failure ?? "The series association changed. Refresh and review the provider link.",
                    });
            }
            catch (MetadataLookupException error)
            {
                return MetadataProviderEndpoints.LookupFailure(error);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }
}
