namespace MangaOrganizer.Server;

internal static class ProviderModules
{
    // The order preserves the existing default metadata preferences.
    // New providers register once here; their root module owns its capabilities.
    internal static readonly IProviderModule[] All =
    [
        new AniListProvider(),
        new MangaUpdatesProvider(),
        new MangaBakaProvider(),
        new ComicInfoProvider(),
        new MangaDexProvider(),
        new EHentaiProvider(),
    ];

    internal static void AddProviderModules(this IServiceCollection services)
    {
        foreach (var module in All) services.AddProviderModule(module);
        services.AddSingleton<ProviderRegistry>();
    }
}
