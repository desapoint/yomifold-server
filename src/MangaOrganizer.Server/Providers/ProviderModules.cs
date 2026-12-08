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

    // Compose once without constructing any clients. Static catalog/database
    // workflows and runtime discovery consult the same registered contracts.
    private static readonly ServiceDescriptor[] Registrations = Compose();

    private static ServiceDescriptor[] Compose()
    {
        var services = new ServiceCollection();
        foreach (var module in All) services.AddProviderModule(module);
        return services.ToArray();
    }

    internal static bool HasFeature(string provider, string capability, string feature) =>
        Registrations.Select(service => service.ImplementationInstance).OfType<ProviderRegistration>()
            .Any(module => module.Descriptor.Id == provider && module.Capabilities.Any(item =>
                item.Id == capability && item.Features.Contains(feature, StringComparer.Ordinal)));

    internal static void AddProviderModules(this IServiceCollection services)
    {
        foreach (var registration in Registrations) services.Add(registration);
        services.AddSingleton<ProviderRegistry>();
    }
}
