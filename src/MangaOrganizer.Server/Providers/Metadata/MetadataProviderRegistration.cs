namespace MangaOrganizer.Server;

internal static class MetadataProviderRegistration
{
    internal static void AddMetadataProviderSources(this IServiceCollection services)
    {
        services.AddSingleton<RankedMetadataCatalog>();
        services.AddSingleton(provider =>
        {
            var configuration = provider.GetRequiredService<IConfiguration>();
            // Retain the legacy loopback fixture override; normal artwork
            // downloads use each provider's validated public URL directly.
            return new ProviderArtworkService(configuration["MANGA_ORGANIZER_ARTWORK_SERVICE_URL"] ??
                configuration["MANGA_ORGANIZER_METADATA_SERVICE_URL"], provider.GetRequiredService<ILogger<ProviderArtworkService>>(), configuration);
        });

        // Derive linked sources from actual registered metadata lookup
        // contracts, not a second hardcoded list of remote providers.
        var registered = services.Where(service => service.ServiceType == typeof(ProviderRegistration))
            .Select(service => service.ImplementationInstance).OfType<ProviderRegistration>().ToArray();
        foreach (var module in registered.Where(module => module.Capabilities.Any(capability =>
            capability.Id == MetadataProviderCapabilities.Remote.Id && capability.Features.Contains("id-lookup", StringComparer.Ordinal))))
        {
            var descriptor = module.Descriptor;
            services.AddSingleton<ILibraryMetadataSource>(provider => new LinkedCatalogMetadata(
                provider.GetRequiredService<RankedMetadataCatalog>().Find(descriptor.Id) ??
                    throw new InvalidOperationException($"Missing metadata lookup adapter for {descriptor.Id}."),
                descriptor.Label, provider.GetRequiredService<LibraryStore>()));
        }

        services.AddSingleton<ILibraryMetadataSource, CombinedLibraryMetadata>();
    }
}
