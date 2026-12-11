using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record GalleryLookupRequest(string? Url);

internal static class MetadataProviderEndpoints
{
    public static void MapMetadataProviders(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/providers/metadata").RequireAuthorization();
        group.MapGet("/settings", (LibraryStore store) => Settings(store.ReadMetadataProviderConfiguration()));
        group.MapPut("/settings", async (MetadataProviderSettingsChange change, LibraryStore store, HttpContext context,
            IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !MetadataProviderSettings.IsValid(change.Providers) || change.Mode is not (null or "single" or "combined") ||
                change.TitleOrder is { } order && !MetadataTitlePreferences.IsValid(order))
                return Results.BadRequest();
            var preferences = change.Providers!.OfType<MetadataProviderPreference>()
                .Select(entry => entry with { Usage = entry.EffectiveUsage, Enabled = entry.AllowsManual }).ToArray();
            var current = store.ReadMetadataProviderConfiguration();
            var configuration = new MetadataProviderConfiguration(preferences, change.Mode ?? current.Mode, change.CombineLists ?? current.CombineLists, change.TitleOrder ?? current.PreferredTitles);
            store.SaveMetadataProviderConfiguration(configuration);
            return Settings(configuration);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        group.MapGet("/search", async (string? title, Guid? root, string? seriesKey, bool? published, string? exclude, string? provider, string? id,
            LibraryStore store, RankedMetadataCatalog catalog, HttpContext context, bool? stream, string? resume, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(title ?? id) || title is { Length: > 300 } || id is { Length: > 64 } || provider is { Length: > 32 } || exclude is { Length: > 512 } || (root.HasValue != (seriesKey is not null)) ||
                (seriesKey is not null && !LibraryEndpoints.IsSeriesKey(seriesKey))) return Results.BadRequest();

            if (resume is not null && (stream != true || resume.Length != 32 || string.IsNullOrWhiteSpace(provider)))
                return Results.BadRequest();
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            var configuration = store.ReadMetadataProviderConfiguration();
            var preferences = configuration.Providers;
            if (exclude is not null)
            {
                var excluded = exclude.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
                preferences = preferences.Where(provider => !excluded.Contains(provider.Id)).ToArray();
            }
            var query = (id ?? title!).Trim();
            var separator = query.IndexOf(':');
            if (id is null && separator > 0 && catalog.Find(query[..separator].ToLowerInvariant()) is not null)
            {
                var qualified = query[..separator].ToLowerInvariant();
                if (provider is not null && provider != qualified)
                    return Results.BadRequest(new { message = "The provider in the ID does not match the selected provider." });
                provider = qualified;
                query = query[(separator + 1)..].Trim();
                id = query;
            }
            if (provider is null && (id is not null || query.All(char.IsAsciiDigit)))
                return Results.BadRequest(new { message = "Choose a provider or enter a provider-qualified ID (provider:id)." });
            if (provider is null)
            {
                var recognized = ProviderModules.All.OfType<IMetadataProviderModule>()
                    .Where(module => preferences.Any(item => item.Id == module.Descriptor.Id && item.AllowsManual) &&
                        module.MetadataPolicy.RecognizesUnqualifiedIdentity?.Invoke(query) == true)
                    .Select(module => module.Descriptor.Id).ToArray();
                if (recognized.Length == 1) provider = recognized[0];
            }
            if (provider is not null)
            {
                preferences = preferences.Where(item => item.Id == provider && item.AllowsManual).ToArray();
                if (preferences.Length == 0) return Results.BadRequest(new { message = "Choose an available metadata provider." });
                var adapter = catalog.Find(provider);
                var normalized = ProviderIdentities.Normalize(provider, query);
                var lookup = adapter is not null && normalized is not null && adapter.IsValidId(normalized.Id) &&
                    (id is not null || query.All(char.IsAsciiDigit) || Guid.TryParseExact(query, "D", out _));
                if (lookup)
                {
                    if (stream == true)
                    {
                        var lookupProvider = provider!;
                        return StreamSearch(context, catalog, new(owner, root, seriesKey?.ToLowerInvariant(), published == true, normalized!.Id, true),
                            resume, lookupProvider, cancellationToken, async publish =>
                        {
                            await publish(new RankedMetadataResult([], []), [lookupProvider]);
                            var result = await catalog.SearchExact(adapter!, normalized!.Id, configuration.PreferredTitles, cancellationToken);
                            await publish(result, []);
                        });
                    }
                    try
                    {
                        var match = await adapter!.ReadForSearch(normalized!.Id, cancellationToken);
                        return Results.Ok(new RankedMetadataResult(match is null ? [] : [MetadataTitlePreferences.Apply(match, configuration.PreferredTitles)], []));
                    }
                    catch (MetadataLookupException error) { return LookupFailure(error); }
                }
                if (id is not null) return Results.BadRequest(new { message = "Enter a valid ID for the selected provider." });
            }

            ReaderDetectionSource[] archives = [];
            if (root is { } rootId && seriesKey is not null)
            {
                var evidence = store.ReadProviderArchives(rootId, seriesKey.ToLowerInvariant(), published == true,
                    preferences.Any(provider => provider.AllowsManual && catalog.FindEmbedded(provider.Id) is not null));
                if (evidence is null) return Results.NotFound();
                archives = evidence;
            }
            if (stream != true) return Results.Ok(await catalog.Search(query, preferences, archives, cancellationToken));
            return StreamSearch(context, catalog, new(owner, root, seriesKey?.ToLowerInvariant(), published == true, query, false),
                resume, provider, cancellationToken, async publish =>
            {
                await catalog.Search(query, preferences, archives, cancellationToken, onProgress: publish);
            });
        });

        group.MapGet("/cover-preview", async (string? url, bool? action, LibraryStore store, ProviderArtworkService artwork,
            HttpContext context, CancellationToken cancellationToken) =>
        {
            if (url is null or { Length: > 2048 } || ProviderArtworkUrls.Resolve(url) is not { } source)
                return Results.BadRequest();
            if (!MetadataProviderSettings.IsEnabled(store, source.Provider)) return Results.NotFound();
            var result = await artwork.DownloadCoverDetailed(null, source.Url, cancellationToken, null, source.Provider,
                priority: action == true ? ProviderRequestPriority.Interactive : ProviderRequestPriority.Display);
            return ArtworkResponse(context, result);
        });

        group.MapPost("/{providerId}/gallery", async (string providerId, GalleryLookupRequest request, HttpContext context,
            IAntiforgery antiforgery, LibraryStore store, IEnumerable<IGalleryMetadataProvider> adapters,
            ProviderRegistry registry, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            var provider = adapters.SingleOrDefault(adapter => adapter.Id == providerId);
            if (provider is null || !MetadataProviderSettings.IsEnabled(store, provider.Id)) return Results.NotFound();
            if (!provider.TryReadGalleryLink(request.Url, out var id, out var token))
                return Results.BadRequest(new { message = $"Enter a public {registry.Find(providerId)?.Descriptor.Label ?? providerId} gallery URL." });
            try
            {
                return await provider.ReadGallery(id, token, cancellationToken) is { } preview ? Results.Ok(preview) : Results.NotFound();
            }
            catch (MetadataLookupException error)
            {
                return LookupFailure(error);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        group.MapGet("/{provider}/{id}", async (string provider, string id, LibraryStore store,
            RankedMetadataCatalog catalog, CancellationToken cancellationToken) =>
        {
            if (catalog.Find(provider) is not { } agent ||
                !MetadataProviderSettings.IsEnabled(store, provider)) return Results.NotFound();
            if (!agent.IsValidId(id)) return Results.BadRequest();
            try
            {
                return await agent.Read(id, cancellationToken) is { } match
                    ? Results.Ok(MetadataTitlePreferences.Apply(match, store.ReadMetadataProviderConfiguration().PreferredTitles)) : Results.NotFound();
            }
            catch (MetadataLookupException error)
            {
                return LookupFailure(error);
            }
        });
    }

    private static IResult StreamSearch(HttpContext context, RankedMetadataCatalog catalog, MetadataSearchScope scope,
        string? resume, string? provider, CancellationToken cancellationToken, Func<Func<RankedMetadataResult, string[], Task>, Task> search)
    {
        var previous = resume is not null && provider is not null ? catalog.ResumeSearch(resume, scope, provider) : null;
        if (resume is not null && previous is null)
            return Results.Conflict(new { message = "This search has expired or changed. Start a new search to refresh all providers." });
        var continuation = Guid.NewGuid().ToString("N");
        string[]? providers = previous?.Providers;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        return Results.Stream(async output =>
        {
            var options = context.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
            await search(async (snapshot, pending) =>
            {
                providers ??= pending.ToArray();
                var result = previous is null ? snapshot : RankedMetadataCatalog.MergeRetry(previous, provider!, snapshot);
                catalog.RememberSearch(continuation, new(scope, providers, result));
                await JsonSerializer.SerializeAsync(output, new { result, pending, continuation }, options, cancellationToken);
                await output.WriteAsync(new byte[] { 10 }, cancellationToken);
                await output.FlushAsync(cancellationToken);
            });
        }, "application/x-ndjson");
    }

    internal static IResult ArtworkResponse(HttpContext context, ProviderArtworkResult result)
    {
        if (result.Failure is { } failure)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (failure.RetryAt is { } retry)
                context.Response.Headers["Retry-After"] = Math.Max(0, (long)Math.Ceiling((retry - DateTimeOffset.UtcNow).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return LookupFailure(failure);
        }
        return LibraryEndpoints.CoverResult(context, result.Image?.Encoded, result.Image?.ETag);
    }

    internal static IResult LookupFailure(MetadataLookupException error) =>
        Results.Json(new { message = error.Message, error.RetryAt, error.Kind }, statusCode: StatusCodes.Status502BadGateway);

    private static IResult Settings(MetadataProviderConfiguration configuration) => Results.Ok(new
    {
        configuration.Mode,
        configuration.CombineLists,
        TitleOrder = configuration.PreferredTitles,
        TitleOptions = MetadataTitlePreferences.Options.Select(option => new { option.Value, option.Label }),
        MainProvider = configuration.Providers.FirstOrDefault(preference => preference.AllowsManual &&
            MetadataProviderSettings.Providers.Any(provider => provider.Id == preference.Id && !provider.LinkOnly))?.Id,
        Providers = configuration.Providers.Select(preference =>
        {
            var provider = MetadataProviderSettings.Providers.Single(provider => provider.Id == preference.Id);
            return new { provider.Id, provider.Label, Enabled = preference.AllowsManual, Usage = preference.EffectiveUsage,
                provider.Website, provider.Terms, provider.LinkOnly, provider.Links,
                Features = MetadataProviderPresentation.Features(provider.Id) };
        }),
    });
}
