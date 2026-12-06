using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal static class MetadataCompositionEndpoints
{
    internal static IDataProtector Protector(IDataProtectionProvider protection) =>
        protection.CreateProtector("Yomifold.MetadataReview.v1");

    internal static void MapMetadataComposition(this RouteGroupBuilder series)
    {
        series.MapPost("/metadata/compose", async (Guid root, string seriesKey, bool? published, MetadataCompositionRequest request,
            LibraryStore store, RankedMetadataCatalog catalog, IDataProtectionProvider protection, HttpContext context,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                request.Lead is not { } lead || request.Candidates is not { Length: <= 6 } candidates ||
                request.Mode is not (null or "single" or "combined")) return Results.BadRequest();
            var configuration = store.ReadMetadataProviderConfiguration();
            var mode = request.Mode ?? configuration.Mode;
            var preferences = configuration.Providers.Where(preference => preference.AllowsManual).ToArray();
            var requested = candidates.Prepend(lead).OfType<MetadataCandidateRef>().Distinct().ToArray();
            if (requested.Any(reference => reference.Provider is not { Length: > 0 and <= 32 } ||
                !preferences.Any(preference => preference.Id == reference.Provider) ||
                (reference.Provider == "comicinfo" ? reference.Id is not null :
                    reference.Id is not { Length: > 0 and <= 64 } id || catalog.Find(reference.Provider)?.IsValidId(id) != true)))
                return Results.BadRequest(new { message = "Choose an enabled metadata source." });

            var key = seriesKey.ToLowerInvariant();
            if (request.SuggestionRevision is { } revision)
            {
                if (published == true || revision is not { Length: 32 } || !revision.All(char.IsAsciiHexDigit))
                    return Results.BadRequest();
                var cached = store.ReadCachedSuggestionReview(root, key, revision.ToLowerInvariant(), request);
                return cached is null ? Results.Conflict(new { message = "The metadata suggestions changed. Review the current matches again." }) :
                    ReviewResponse(cached, protection);
            }
            var includeLocal = mode == "combined" && preferences.Any(item => item.Id == "comicinfo");
            var archives = store.ReadProviderArchives(root, key, published == true,
                includeLocal || requested.Any(reference => reference.Provider == "comicinfo"));
            if (archives is null) return Results.NotFound();
            try
            {
                var matches = await Task.WhenAll(requested.Select(async reference =>
                {
                    if (reference.Provider != "comicinfo")
                    {
                        try { return await catalog.Find(reference.Provider)!.Read(reference.Id!, cancellationToken); }
                        catch (MetadataLookupException) when (mode == "single" && reference != lead) { return null; }
                    }
                    var local = LibraryComicInfoMetadata.ReadArchives(archives, cancellationToken);
                    return local is null ? null : new CatalogMetadataMatch("comicinfo", null, null, local.Metadata, local.Origin);
                }));
                if (matches[0] is not { } primary || mode == "combined" && matches.Any(match => match is null))
                    return Results.NotFound(new { message = "A selected metadata source is no longer available." });
                var usable = matches.OfType<CatalogMetadataMatch>().ToList();
                if (mode == "single")
                {
                    var group = MetadataCandidateGroups.Group(usable.ToArray()).First(item => item.Members.Contains(primary));
                    usable = group.Members.ToList();
                }
                if (includeLocal && !requested.Any(reference => reference.Provider == "comicinfo") &&
                    LibraryComicInfoMetadata.ReadArchives(archives, cancellationToken) is { } local)
                    usable.Add(new("comicinfo", null, null, local.Metadata, local.Origin));
                var online = usable.Where(match => match.Id is not null).ToArray();
                if (!MetadataCandidateGroups.Compatible(online.SelectMany(MetadataCandidateGroups.Identities)) ||
                    (!request.Ordered && online.Length > 1 && MetadataCandidateGroups.Group(online).Length != 1))
                    return Results.Conflict(new { message = "The providers do not identify the same work." });
                var attempted = usable.Select(match => match.Provider).ToHashSet();
                for (var index = 0; index < usable.Count; index++)
                {
                    foreach (var identity in MetadataCandidateGroups.Identities(usable[index]))
                    {
                        if (!preferences.Any(item => item.Id == identity.Provider) || catalog.Find(identity.Provider) is not { } provider ||
                            !provider.IsValidId(identity.Id) || !attempted.Add(identity.Provider)) continue;
                        try
                        {
                            var linked = await provider.Read(identity.Id, cancellationToken);
                            if (linked?.Id is not { } id || ProviderIdentities.Normalize(linked.Provider, id) != identity ||
                                !MetadataCandidateGroups.Compatible(usable.SelectMany(MetadataCandidateGroups.Identities)
                                    .Concat(MetadataCandidateGroups.Identities(linked)))) continue;
                            usable.Add(linked);
                        }
                        catch (MetadataLookupException) { /* An optional linked source may be unavailable. */ }
                    }
                }
                online = usable.Where(match => match.Id is not null).ToArray();

                int Priority(CatalogMetadataMatch item) => Array.FindIndex(preferences, preference => preference.Id == item.Provider);
                var ordered = request.Ordered ? usable.ToArray() : usable.Take(1).Concat(usable.Skip(1).OrderBy(Priority)).ToArray();
                return ReviewResponse(CreateReview(root, key, ordered, mode, request.CombineLists ?? configuration.CombineLists,
                    coverPriority: preferences), protection);
            }
            catch (MetadataLookupException error)
            {
                return MetadataProviderEndpoints.LookupFailure(error);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(8192));
    }

    // The same field selection, provenance, list-merging and cover rules apply to live and cached matches.
    internal static MetadataReviewDocument CreateReview(Guid root, string key, CatalogMetadataMatch[] ordered,
        string mode, bool combineLists, string? suggestionRevision = null, MetadataProviderPreference[]? coverPriority = null)
    {
        var sources = mode == "single" ? ordered.Take(1) : ordered;
        var metadata = MetadataRefreshPlan.Compose(sources.Select(match => new MetadataSourceReading(match.Metadata, match.ListingOrigin)).ToArray(),
            mode == "combined" && combineLists);
        var links = ordered.SelectMany(MetadataCandidateGroups.Identities).Distinct().ToDictionary(identity => identity.Provider,
            identity => new MetadataSourceIdentity(identity.Id, null));
        // The legacy AniList field is a projection of the general provider links, not a selection mechanism.
        if (links.TryGetValue("anilist", out var aniList))
            metadata = metadata with { ProviderId = int.Parse(aniList.Id, CultureInfo.InvariantCulture) };
        var covers = ordered.Select(ReviewedProviderCover.From).OfType<ReviewedProviderCover>()
            .OrderBy(cover => coverPriority is null ? 0 : Array.FindIndex(coverPriority, preference => preference.Id == cover.Provider)).ToArray();
        return new(root, key, metadata, metadata.FieldOrigins!, metadata.Staff, links, covers,
            suggestionRevision, suggestionRevision is null ? null : ordered.Select(item => item.Provider).Distinct().ToArray());
    }

    internal static MetadataSuggestionPreview Preview(MetadataReviewDocument document, string mode, bool combineLists, bool automaticOnly)
    {
        var coverSource = document.Origins.GetValueOrDefault("cover") is { } artwork &&
            MetadataAgent.ReviewedArtworkUrl(artwork.Source, document.Metadata.ProviderDetails?.CoverUrl) is not null ? artwork.Source : null;
        return new(document.Metadata with { ProviderId = null },
            document.Links.Select(link => new ProviderIdentity(link.Key, link.Value.Id)).ToArray(),
            (document.Covers ?? []).Select(cover => cover.Option).ToArray(), coverSource, mode, combineLists, automaticOnly);
    }

    private static IResult ReviewResponse(MetadataReviewDocument document, IDataProtectionProvider protection)
    {
        var preview = Preview(document, "single", false, false);
        return Results.Ok(new
        {
            preview.Metadata, document.Origins, preview.Links, preview.Covers, preview.CoverSource,
            Reference = Protector(protection).Protect(JsonSerializer.Serialize(document)),
        });
    }
}
