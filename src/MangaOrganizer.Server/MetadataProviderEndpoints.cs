using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal static class MetadataProviderEndpoints
{
    public static void MapMetadataProviders(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/metadata/providers").RequireAuthorization();
        group.MapGet("", (LibraryStore store) => Settings(store.ReadMetadataProviderPreferences()));
        group.MapPut("", async (MetadataProviderSettingsChange change, LibraryStore store, HttpContext context,
            IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !MetadataProviderSettings.IsValid(change.Providers))
                return Results.BadRequest();
            var preferences = change.Providers!.OfType<MetadataProviderPreference>().ToArray();
            store.SaveMetadataProviderPreferences(preferences);
            return Settings(preferences);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        group.MapGet("/search", async (string? title, Guid? root, string? seriesKey, bool? published,
            LibraryStore store, RankedMetadataCatalog catalog, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(title) || title.Length > 300 || (root.HasValue != (seriesKey is not null)) ||
                (seriesKey is not null && !LibraryEndpoints.IsSeriesKey(seriesKey))) return Results.BadRequest();

            var preferences = store.ReadMetadataProviderPreferences();
            ReaderDetectionSource[] archives = [];
            if (root is { } rootId && seriesKey is not null)
            {
                var evidence = store.ReadProviderArchives(rootId, seriesKey.ToLowerInvariant(), published == true,
                    preferences.Any(provider => provider.Id == "comicinfo" && provider.Enabled));
                if (evidence is null) return Results.NotFound();
                archives = evidence;
            }
            return Results.Ok(await catalog.Search(title.Trim(), preferences, archives, cancellationToken));
        });

        group.MapGet("/{provider}/{id}", async (string provider, string id, LibraryStore store,
            RankedMetadataCatalog catalog, CancellationToken cancellationToken) =>
        {
            if (catalog.Find(provider) is not { } agent ||
                !store.ReadMetadataProviderPreferences().Any(entry => entry.Id == provider && entry.Enabled)) return Results.NotFound();
            if (!agent.IsValidId(id)) return Results.BadRequest();
            try
            {
                return await agent.Read(id, cancellationToken) is { } match ? Results.Ok(match) : Results.NotFound();
            }
            catch (MetadataLookupException error)
            {
                return Results.Json(new { message = error.Message, error.RetryAt }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
    }

    private static IResult Settings(MetadataProviderPreference[] preferences) => Results.Ok(new
    {
        MainProvider = preferences.FirstOrDefault(provider => provider.Enabled)?.Id,
        Providers = preferences.Select(preference =>
        {
            var provider = MetadataProviderSettings.Providers.Single(provider => provider.Id == preference.Id);
            return new { provider.Id, provider.Label, preference.Enabled, provider.Website, provider.Terms };
        }),
    });
}
