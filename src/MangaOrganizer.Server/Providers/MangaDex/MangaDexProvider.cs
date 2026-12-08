namespace MangaOrganizer.Server;

internal sealed class MangaDexProvider : IMetadataProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("mangadex", "MangaDex",
        "https://mangadex.org/");

    public ProviderDescriptor Descriptor => Definition;
    public MetadataProviderPolicy MetadataPolicy { get; } = new(ExternalLinks: ["anilist", "mangaupdates", "myanimelist", "kitsu", "animeplanet", "bookwalker"],
        CoverUrlValidator: MangaDexPolicies.ValidateCover, NormalizeIdentity: MangaDexPolicies.NormalizeIdentity,
        RecognizesUnqualifiedIdentity: MangaDexPolicies.RecognizesIdentity, ListingUrlTemplate: "https://mangadex.org/title/{id}");

    public void Register(ProviderBuilder builder)
    {
        builder.AddShared(services =>
        {
            var configuration = services.GetRequiredService<IConfiguration>();
            return new MangaDexPersonalClient(configuration["MANGA_ORGANIZER_MANGADEX_USERNAME"],
                configuration["MANGA_ORGANIZER_MANGADEX_PASSWORD"], configuration["MANGA_ORGANIZER_MANGADEX_CLIENT_ID"],
                configuration["MANGA_ORGANIZER_MANGADEX_CLIENT_SECRET"]);
        });
        builder.AddShared(services => new MangaDexClient(
            services.GetRequiredService<IConfiguration>()["MANGA_ORGANIZER_MANGADEX_SERVICE_URL"],
            services.GetRequiredService<MangaDexPersonalClient>()));
        builder.AddCapability<IRemoteMetadataProvider>(MetadataProviderCapabilities.Remote,
            services => new MangaDexMetadataProvider(services.GetRequiredService<MangaDexClient>()),
            MetadataProviderCapabilities.SeriesCoverUrls, MetadataProviderCapabilities.PublicationSummaryRefresh);
    }
}
