using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record GalleryLookupRequest(string? Url);

internal static class MetadataProviderEndpoints
{
    public static void MapMetadataProviders(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/metadata/providers").RequireAuthorization();
        group.MapGet("", (LibraryStore store) => Settings(store.ReadMetadataProviderConfiguration()));
        group.MapPut("", async (MetadataProviderSettingsChange change, LibraryStore store, HttpContext context,
            IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !MetadataProviderSettings.IsValid(change.Providers) || change.Mode is not (null or "single" or "combined"))
                return Results.BadRequest();
            var preferences = change.Providers!.OfType<MetadataProviderPreference>()
                .Select(entry => entry with { Usage = entry.EffectiveUsage, Enabled = entry.AllowsManual }).ToArray();
            var current = store.ReadMetadataProviderConfiguration();
            var configuration = new MetadataProviderConfiguration(preferences, change.Mode ?? current.Mode, change.CombineLists ?? current.CombineLists);
            store.SaveMetadataProviderConfiguration(configuration);
            return Settings(configuration);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        group.MapGet("/search", async (string? title, Guid? root, string? seriesKey, bool? published, string? exclude,
            LibraryStore store, RankedMetadataCatalog catalog, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(title) || title.Length > 300 || exclude is { Length: > 512 } || (root.HasValue != (seriesKey is not null)) ||
                (seriesKey is not null && !LibraryEndpoints.IsSeriesKey(seriesKey))) return Results.BadRequest();

            var preferences = store.ReadMetadataProviderPreferences();
            if (exclude is not null)
            {
                var excluded = exclude.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
                preferences = preferences.Where(provider => !excluded.Contains(provider.Id)).ToArray();
            }
            ReaderDetectionSource[] archives = [];
            if (root is { } rootId && seriesKey is not null)
            {
                var evidence = store.ReadProviderArchives(rootId, seriesKey.ToLowerInvariant(), published == true,
                    preferences.Any(provider => provider.Id == "comicinfo" && provider.AllowsManual));
                if (evidence is null) return Results.NotFound();
                archives = evidence;
            }
            return Results.Ok(await catalog.Search(title.Trim(), preferences, archives, cancellationToken));
        });

        group.MapGet("/mangadex/{id:guid}/chapters", async (Guid id, string? language, int? offset, LibraryStore store,
            MangaDexMetadataProvider provider, CancellationToken cancellationToken) =>
        {
            if (!MetadataProviderSettings.IsEnabled(store, provider.Id))
                return Results.Json(new { message = "Enable MangaDex in Metadata Providers." }, statusCode: 403);
            if (id == Guid.Empty || offset is < 0 or > (10_000 - MangaDexMetadataProvider.ReferencePageSize) ||
                (language is not null && (language.Length is < 2 or > 12 || !language.All(value => char.IsAsciiLetterLower(value) || value == '-'))))
                return Results.BadRequest();
            try
            {
                return await provider.Chapters(id, offset ?? 0, language, cancellationToken) is { } page
                    ? Results.Ok(page) : Results.NotFound();
            }
            catch (MetadataLookupException error)
            {
                return LookupFailure(error);
            }
        });

        group.MapPost("/e-hentai/gallery", async (GalleryLookupRequest request, HttpContext context,
            IAntiforgery antiforgery, LibraryStore store, GalleryMetadataProvider provider, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            if (!MetadataProviderSettings.IsEnabled(store, provider.Id)) return Results.NotFound();
            if (!GalleryMetadataProvider.TryReadGalleryLink(request.Url, out var id, out var token))
                return Results.BadRequest(new { message = "Enter a public E-Hentai gallery URL." });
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
                return await agent.Read(id, cancellationToken) is { } match ? Results.Ok(match) : Results.NotFound();
            }
            catch (MetadataLookupException error)
            {
                return LookupFailure(error);
            }
        });
    }

    internal static IResult LookupFailure(MetadataLookupException error) =>
        Results.Json(new { message = error.Message, error.RetryAt }, statusCode: StatusCodes.Status502BadGateway);

    private static IResult Settings(MetadataProviderConfiguration configuration) => Results.Ok(new
    {
        configuration.Mode,
        configuration.CombineLists,
        MainProvider = configuration.Providers.FirstOrDefault(preference => preference.AllowsManual &&
            MetadataProviderSettings.Providers.Any(provider => provider.Id == preference.Id && !provider.LinkOnly))?.Id,
        Providers = configuration.Providers.Select(preference =>
        {
            var provider = MetadataProviderSettings.Providers.Single(provider => provider.Id == preference.Id);
            string[] links = provider.Id switch
            {
                "anilist" => ["myanimelist"],
                "mangabaka" => ["anilist", "mangaupdates", "myanimelist", "kitsu", "animeplanet", "shikimori"],
                "mangadex" => ["anilist", "mangaupdates", "myanimelist", "kitsu", "animeplanet", "bookwalker"],
                _ => [],
            };
            return new { provider.Id, provider.Label, Enabled = preference.AllowsManual, Usage = preference.EffectiveUsage, provider.Website, provider.Terms, provider.LinkOnly, Links = links };
        }),
    });
}
