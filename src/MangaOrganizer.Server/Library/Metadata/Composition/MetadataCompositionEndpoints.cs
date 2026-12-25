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
        var listings = series.MapGroup("/metadata/provider-values");
        listings.MapGet("", (Guid root, string seriesKey, [FromQuery(Name = "link")] string[] links, bool? published,
            LibraryStore store, RankedMetadataCatalog catalog, IDataProtectionProvider protection, HttpContext context) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || links.Length is < 1 or > 60 ||
                links.Any(link => link.Length is < 3 or > 97)) return Results.BadRequest();
            var key = seriesKey.ToLowerInvariant();
            var configuration = store.ReadMetadataProviderConfiguration();
            if (store.ReadProviderArchives(root, key, published == true, false) is null) return Results.NotFound();

            var requested = new Dictionary<string, ProviderIdentity>(StringComparer.Ordinal);
            foreach (var link in links.Distinct(StringComparer.Ordinal))
            {
                var separator = link.IndexOf('/');
                if (separator is < 1 or > 32 || separator == link.Length - 1) return Results.BadRequest();
                if (FindListing(catalog, configuration, link[..separator], link[(separator + 1)..]) is { } listing)
                    requested.Add(link, listing.Identity);
            }

            var cached = store.ReadCachedProviderMetadata(requested.Values.Distinct().ToArray());
            var reviews = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (link, identity) in requested)
                if (cached.TryGetValue(identity, out var reading))
                    reviews.Add(link, ReviewPayload(ListingReview(root, key, reading, [identity], configuration.PreferredTitles), protection));
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(reviews);
        });
        listings.MapGet("/{provider}/{id}", (Guid root, string seriesKey, string provider, string id, bool? published,
            LibraryStore store, RankedMetadataCatalog catalog, IDataProtectionProvider protection) =>
        {
            var key = seriesKey.ToLowerInvariant();
            var configuration = store.ReadMetadataProviderConfiguration();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || FindListing(catalog, configuration, provider, id) is not { } listing ||
                store.ReadProviderArchives(root, key, published == true, false) is null) return Results.NotFound();
            return store.ReadCachedProviderMetadata(listing.Identity) is { } reading
                ? ReviewResponse(ListingReview(root, key, reading, [listing.Identity], configuration.PreferredTitles), protection)
                : Results.NoContent();
        });
        listings.MapPost("/{provider}/{id}/refresh", async (Guid root, string seriesKey, string provider, string id, bool? published,
            LibraryStore store, RankedMetadataCatalog catalog, IDataProtectionProvider protection, HttpContext context,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            var key = seriesKey.ToLowerInvariant();
            var configuration = store.ReadMetadataProviderConfiguration();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || FindListing(catalog, configuration, provider, id) is not { } listing ||
                store.ReadProviderArchives(root, key, published == true, false) is null) return Results.NotFound();
            try
            {
                var reading = await LinkedCatalogMetadata.RefreshListing(store, listing.Adapter, listing.Identity, cancellationToken);
                return reading is null ? Results.NotFound() :
                    ReviewResponse(ListingReview(root, key, reading, [listing.Identity], configuration.PreferredTitles), protection);
            }
            catch (MetadataLookupException error) { return MetadataProviderEndpoints.LookupFailure(error); }
        });

        series.MapPost("/metadata/review-provider-links", ReviewProviderLinks).WithMetadata(new RequestSizeLimitAttribute(8192));
        series.MapPost("/metadata/compose", async (Guid root, string seriesKey, bool? published, bool? display, MetadataCompositionRequest request,
            LibraryStore store, RankedMetadataCatalog catalog, IDataProtectionProvider protection, HttpContext context,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                request.Lead is not { } lead || request.Candidates is not { Length: <= 6 } candidates ||
                request.Mode is not (null or "single" or "combined")) return Results.BadRequest();
            var priority = display == true ? ProviderRequestPriority.Display : ProviderRequestPriority.Interactive;
            var configuration = store.ReadMetadataProviderConfiguration();
            var mode = request.Mode ?? configuration.Mode;
            var preferences = configuration.Providers.Where(preference => preference.AllowsManual).ToArray();
            var requested = candidates.Prepend(lead).OfType<MetadataCandidateRef>().Distinct().ToArray();
            if (requested.Any(reference => reference.Provider is not { Length: > 0 and <= 32 } ||
                !preferences.Any(preference => preference.Id == reference.Provider) ||
                (catalog.FindEmbedded(reference.Provider) is not null ? reference.Id is not null :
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
            var localSources = mode == "combined" ? preferences.Select(item => catalog.FindEmbedded(item.Id))
                .OfType<IEmbeddedMetadataProvider>().ToArray() : [];
            var archives = store.ReadProviderArchives(root, key, published == true,
                localSources.Length != 0 || requested.Any(reference => catalog.FindEmbedded(reference.Provider) is not null));
            if (archives is null) return Results.NotFound();
            try
            {
                if (request.RefreshCandidates is not null)
                    return await ExtendReview(root, key, request, requested, archives, store, catalog, protection, cancellationToken);
                var matches = await Task.WhenAll(requested.Select(async reference =>
                {
                    if (catalog.FindEmbedded(reference.Provider) is { } source)
                    {
                        var local = await source.ReadArchivesAsync(archives, cancellationToken, priority);
                        return local is null ? null : new CatalogMetadataMatch(source.Id, null, null, local.Metadata, local.Origin);
                    }
                    try { return await catalog.Find(reference.Provider)!.Read(reference.Id!, cancellationToken, priority); }
                    catch (MetadataLookupException) when (mode == "single" && reference != lead) { return null; }
                }));
                if (matches[0] is not { } primary || mode == "combined" && matches.Any(match => match is null))
                    return Results.NotFound(new { message = "A selected metadata source is no longer available." });
                var usable = matches.OfType<CatalogMetadataMatch>().ToList();
                if (mode == "single")
                {
                    var group = MetadataCandidateGroups.Group(usable.ToArray()).First(item => item.Members.Contains(primary));
                    usable = group.Members.ToList();
                }
                foreach (var source in localSources.Where(source => !requested.Any(reference => reference.Provider == source.Id)))
                    if (await source.ReadArchivesAsync(archives, cancellationToken, priority) is { } local)
                        usable.Add(new(source.Id, null, null, local.Metadata, local.Origin));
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
                            var linked = await provider.Read(identity.Id, cancellationToken, priority);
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
                    coverPriority: preferences, titleOrder: configuration.PreferredTitles), protection);
            }
            catch (MetadataLookupException error)
            {
                return MetadataProviderEndpoints.LookupFailure(error);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(8192));
    }

    private static (IRemoteMetadataProvider Adapter, ProviderIdentity Identity)? FindListing(RankedMetadataCatalog catalog,
        MetadataProviderConfiguration configuration, string provider, string id) =>
        !string.IsNullOrEmpty(provider) && configuration.Providers.Any(item => item.Id == provider && item.AllowsManual) &&
        catalog.Find(provider) is { } adapter && id.Length <= 64 && adapter.IsValidId(id) &&
        ProviderIdentities.Normalize(provider, id) is { } identity ? (adapter, identity) : null;

    private static async Task<IResult> ReviewProviderLinks(Guid root, string seriesKey, bool? published, MetadataCompositionRequest request,
        LibraryStore store, RankedMetadataCatalog catalog, IDataProtectionProvider protection, HttpContext context,
        IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
            request.Lead is not { Id: not null } lead || request.Candidates is not { Length: > 0 and <= 60 } candidates)
            return Results.BadRequest();
        var key = seriesKey.ToLowerInvariant();
        var configuration = store.ReadMetadataProviderConfiguration();
        if (FindListing(catalog, configuration, lead.Provider, lead.Id) is not { } primary ||
            store.ReadProviderArchives(root, key, published == true, false) is null) return Results.NotFound();
        var requested = candidates.Select(item => item is { Provider.Length: > 0, Id: { Length: <= 64 } id }
            ? ProviderIdentities.Normalize(item.Provider, id) : null).OfType<ProviderIdentity>().ToArray();
        if (requested.Length != candidates.Length || !MetadataCandidateGroups.Compatible(requested)) return Results.BadRequest();

        // The client sends just the additions/replacements the user approved.
        // Use verified upstream IDs for link-only providers without doing unrelated lookups.
        requested = requested.Distinct().ToArray();
        var verified = new Dictionary<ProviderIdentity, MetadataSourceReading>();
        try
        {
            foreach (var identity in requested.Where(identity => catalog.Find(identity.Provider) is not null))
            {
                if (FindListing(catalog, configuration, identity.Provider, identity.Id) is not { } listing ||
                    await LinkedCatalogMetadata.RefreshListing(store, listing.Adapter, listing.Identity, cancellationToken) is not { } reading)
                    return Results.NotFound(new { message = "A selected provider did not return metadata for this link." });
                verified[identity] = reading;
            }
        }
        catch (MetadataLookupException error) { return MetadataProviderEndpoints.LookupFailure(error); }

        var anchor = verified.GetValueOrDefault(primary.Identity) ?? store.ReadCachedProviderMetadata(primary.Identity);
        var related = verified.Values.Append(anchor).OfType<MetadataSourceReading>()
            .SelectMany(reading => ProviderIdentities.From(reading.Metadata.ProviderIdentities)).ToHashSet();
        if (requested.Any(identity => !verified.ContainsKey(identity) && !related.Contains(identity)))
            return Results.Conflict(new { message = "Refresh the source listing before adding its related provider links." });
        var result = anchor ?? verified.Values.FirstOrDefault();
        return result is null ? Results.NotFound() : ReviewResponse(ListingReview(root, key, result, requested, configuration.PreferredTitles), protection);
    }

    private static MetadataReviewDocument ListingReview(Guid root, string key, MetadataSourceReading reading, ProviderIdentity[] links, string[] titleOrder)
    {
        var metadata = MetadataRefreshPlan.Compose([reading], false, titleOrder);
        return new(root, key, metadata, metadata.FieldOrigins!, metadata.Staff,
            links.ToDictionary(link => link.Provider, link => new MetadataSourceIdentity(link.Id, null)),
            reading.Cover is { } cover ? [cover] : []);
    }

    private static async Task<IResult> ExtendReview(Guid root, string key, MetadataCompositionRequest request,
        MetadataCandidateRef[] requested, ReaderDetectionSource[] archives, LibraryStore store, RankedMetadataCatalog catalog,
        IDataProtectionProvider protection, CancellationToken cancellationToken)
    {
        if (request.RefreshCandidates is not { Length: > 0 and <= 6 } fresh || fresh.Any(item => item is null || !requested.Contains(item)))
            return Results.BadRequest();
        MetadataReviewDocument? prior = null;
        if (request.PriorReview is { } token)
        {
            if (token.Length > 256 * 1024) return Results.BadRequest();
            try { prior = JsonSerializer.Deserialize<MetadataReviewDocument>(Protector(protection).Unprotect(token)); }
            catch (Exception error) when (error is JsonException or System.Security.Cryptography.CryptographicException)
            { return Results.BadRequest(new { message = "Reopen the current draft before adding a provider." }); }
            if (prior is null || prior.Root != root || prior.Key != key) return Results.BadRequest();
        }
        var previous = requested.Except(fresh).ToArray();
        var keepsPrior = prior is not null && previous.Any(reference => reference.Id is not null &&
            prior.Links.GetValueOrDefault(reference.Provider)?.Id == reference.Id);
        var sources = new List<MetadataSourceReading>();
        var links = new List<ProviderIdentity>();
        var covers = new List<ReviewedProviderCover>();
        if (keepsPrior)
        {
            sources.Add(new(prior!.Restore(), new("saved"), prior.Covers?.FirstOrDefault()));
            links.AddRange(ProviderIdentities.From(prior.Links));
            covers.AddRange(prior.Covers ?? []);
        }
        foreach (var reference in requested)
        {
            if (keepsPrior && previous.Contains(reference) && (reference.Id is null || prior!.Links.GetValueOrDefault(reference.Provider)?.Id == reference.Id))
                continue;
            if (catalog.FindEmbedded(reference.Provider) is { } embedded)
            {
                if (await embedded.ReadArchivesAsync(archives, cancellationToken) is { } local) sources.Add(local);
                continue;
            }
            if (reference.Id is null || ProviderIdentities.Normalize(reference.Provider, reference.Id) is not { } identity ||
                catalog.Find(reference.Provider) is not { } adapter) return Results.BadRequest();
            var reading = fresh.Contains(reference) ? await LinkedCatalogMetadata.RefreshListing(store, adapter, identity, cancellationToken)
                : store.ReadCachedProviderMetadata(identity);
            if (reading is null) return Results.Conflict(new { message = "Could not load a selected provider. Review the current sources and try again." });
            sources.Add(reading);
            links.Add(identity);
            links.AddRange(ProviderIdentities.From(reading.Metadata.ProviderIdentities));
            if (reading.Cover is { } cover) covers.Add(cover);
        }
        if (sources.Count == 0 || !MetadataCandidateGroups.Compatible(links))
            return Results.Conflict(new { message = "The selected providers do not identify the same work." });
        var metadata = MetadataRefreshPlan.Compose(sources.ToArray(), request.CombineLists == true);
        return ReviewResponse(new(root, key, metadata, metadata.FieldOrigins!, metadata.Staff,
            links.Distinct().ToDictionary(link => link.Provider, link => new MetadataSourceIdentity(link.Id, null)),
            covers.DistinctBy(cover => (cover.Provider, cover.Id)).ToArray()), protection);
    }

    // The same field selection, provenance, list-merging and cover rules apply to live and cached matches.
    internal static MetadataReviewDocument CreateReview(Guid root, string key, CatalogMetadataMatch[] ordered,
        string mode, bool combineLists, string? suggestionRevision = null, MetadataProviderPreference[]? coverPriority = null, string[]? titleOrder = null)
    {
        var sources = mode == "single" ? ordered.Take(1) : ordered;
        if (titleOrder is not null) sources = sources.Select(match => MetadataTitlePreferences.Apply(match, titleOrder));
        var metadata = MetadataRefreshPlan.Compose(sources.Select(match => new MetadataSourceReading(match.Metadata, match.ListingOrigin)).ToArray(),
            mode == "combined" && combineLists, titleOrder);
        var links = ordered.SelectMany(MetadataCandidateGroups.Identities).Distinct().ToDictionary(identity => identity.Provider,
            identity => new MetadataSourceIdentity(identity.Id, null));
        var covers = ordered.Select(ReviewedProviderCover.From).OfType<ReviewedProviderCover>()
            .OrderBy(cover => coverPriority is null ? 0 : Array.FindIndex(coverPriority, preference => preference.Id == cover.Provider)).ToArray();
        return new(root, key, metadata, metadata.FieldOrigins!, metadata.Staff, links, covers,
            suggestionRevision, suggestionRevision is null ? null : ordered.Select(item => item.Provider).Distinct().ToArray());
    }

    internal static MetadataSuggestionPreview Preview(MetadataReviewDocument document, string mode, bool combineLists, bool automaticOnly)
    {
        var coverSource = document.Origins.GetValueOrDefault("cover") is { } artwork &&
            ProviderArtworkUrls.Validate(artwork.Source, document.Metadata.ProviderDetails?.CoverUrl) is not null ? artwork.Source : null;
        return new(document.Metadata,
            document.Links.Select(link => new ProviderIdentity(link.Key, link.Value.Id)).ToArray(),
            (document.Covers ?? []).Select(cover => cover.Option).ToArray(), coverSource, mode, combineLists, automaticOnly);
    }

    private static IResult ReviewResponse(MetadataReviewDocument document, IDataProtectionProvider protection) =>
        Results.Ok(ReviewPayload(document, protection));

    private static object ReviewPayload(MetadataReviewDocument document, IDataProtectionProvider protection)
    {
        var preview = Preview(document, "single", false, false);
        return new
        {
            preview.Metadata, document.Origins, preview.Links, preview.Covers, preview.CoverSource,
            Reference = Protector(protection).Protect(JsonSerializer.Serialize(document)),
        };
    }
}
