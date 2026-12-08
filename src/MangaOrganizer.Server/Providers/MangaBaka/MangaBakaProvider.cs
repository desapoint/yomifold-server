namespace MangaOrganizer.Server;

internal sealed class MangaBakaProvider : IMetadataProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("mangabaka", "MangaBaka",
        "https://mangabaka.org/", "https://mangabaka.org/about/data-license");

    public ProviderDescriptor Descriptor => Definition;
    public MetadataProviderPolicy MetadataPolicy { get; } = new(ExternalLinks: ["anilist", "mangaupdates", "myanimelist", "kitsu", "animeplanet", "shikimori"],
        CoverUrlValidator: MangaBakaPolicies.ValidateCover, NormalizeIdentity: id => ProviderIdentityRules.PositiveNumber(id), ListingUrlTemplate: "https://mangabaka.org/manga/{id}");

    public void Register(ProviderBuilder builder)
    {
        builder.AddShared(services => new MangaBakaClient(
            services.GetRequiredService<IConfiguration>()["MANGA_ORGANIZER_MANGABAKA_SERVICE_URL"]));
        builder.AddCapability<IRemoteMetadataProvider>(MetadataProviderCapabilities.Remote,
            services => new MangaBakaMetadataProvider(services.GetRequiredService<MangaBakaClient>()),
            MetadataProviderCapabilities.SeriesCoverUrls, MetadataProviderCapabilities.PublicationSummaryRefresh);
    }
}
