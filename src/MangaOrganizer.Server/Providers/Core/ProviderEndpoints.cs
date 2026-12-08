namespace MangaOrganizer.Server;

internal static class ProviderEndpoints
{
    internal static void MapProviderRegistry(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/providers").RequireAuthorization();
        group.MapGet("", (ProviderRegistry registry) => Results.Ok(new { registry.Providers }));
        group.MapGet("/{providerId}", (string providerId, ProviderRegistry registry) =>
            registry.Find(providerId) is { } provider ? Results.Ok(provider) : Results.NotFound());
    }
}
