namespace MangaOrganizer.Server;

internal sealed class AniListProvider : IMetadataProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("anilist", "AniList",
        "https://anilist.co/", "https://docs.anilist.co/guide/terms-of-use");

    public ProviderDescriptor Descriptor => Definition;
    public MetadataProviderPolicy MetadataPolicy { get; } = new(DefaultEnabled: true, ExternalLinks: ["myanimelist"]);

    public void Register(ProviderBuilder builder)
    {
        builder.AddShared(services => new AniListClient(
            services.GetRequiredService<IConfiguration>()["MANGA_ORGANIZER_METADATA_SERVICE_URL"]));
        // MetadataAgent is still used by the existing series and cover workflows.
        // It owns their mapping/cache, not the underlying GraphQL transport.
        builder.AddShared(services => new MetadataAgent(services.GetRequiredService<AniListClient>(),
            services.GetRequiredService<ILogger<MetadataAgent>>()));
        builder.AddCapability<IRemoteMetadataProvider>(MetadataProviderCapabilities.Remote,
            services => new AniListCatalogProvider(services.GetRequiredService<MetadataAgent>()),
            MetadataProviderCapabilities.SeriesCoverUrls,
            MetadataProviderCapabilities.PrioritizedQueuedSearch, MetadataProviderCapabilities.LightweightReleaseProgress);
    }
}
