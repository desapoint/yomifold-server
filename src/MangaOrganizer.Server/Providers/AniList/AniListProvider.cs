namespace MangaOrganizer.Server;

internal sealed class AniListProvider : IMetadataProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("anilist", "AniList",
        "https://anilist.co/", "https://docs.anilist.co/guide/terms-of-use");

    public ProviderDescriptor Descriptor => Definition;
    public MetadataProviderPolicy MetadataPolicy { get; } = new(DefaultEnabled: true, ExternalLinks: ["myanimelist"],
        CoverUrlValidator: AniListArtworkUrls.Validate, NormalizeIdentity: id => ProviderIdentityRules.PositiveNumber(id, int.MaxValue), ListingUrlTemplate: "https://anilist.co/manga/{id}");

    public void Register(ProviderBuilder builder)
    {
        builder.AddShared(services => new AniListClient(
            services.GetRequiredService<IConfiguration>()["MANGA_ORGANIZER_METADATA_SERVICE_URL"]));
        builder.AddShared(services => new AniListMetadataAgent(services.GetRequiredService<AniListClient>()));
        builder.AddCapability<IRemoteMetadataProvider>(MetadataProviderCapabilities.Remote,
            services => new AniListCatalogProvider(services.GetRequiredService<AniListMetadataAgent>()),
            MetadataProviderCapabilities.SeriesCoverUrls,
            MetadataProviderCapabilities.PublicationSummaryRefresh);
    }
}
