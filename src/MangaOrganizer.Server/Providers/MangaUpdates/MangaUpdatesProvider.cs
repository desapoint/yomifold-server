namespace MangaOrganizer.Server;

internal sealed class MangaUpdatesProvider : IMetadataProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("mangaupdates", "MangaUpdates",
        "https://www.mangaupdates.com/", "https://mangaupdates.apidocumentation.com/");

    public ProviderDescriptor Descriptor => Definition;
    public MetadataProviderPolicy MetadataPolicy { get; } = new(
        CoverUrlValidator: MangaUpdatesPolicies.ValidateCover, NormalizeIdentity: MangaUpdatesPolicies.NormalizeIdentity, ListingUrlTemplate: "https://www.mangaupdates.com/series.html?id={id}");

    public void Register(ProviderBuilder builder)
    {
        builder.AddShared(services => new MangaUpdatesClient(
            services.GetRequiredService<IConfiguration>()["MANGA_ORGANIZER_MANGAUPDATES_SERVICE_URL"]));
        builder.AddCapability<IRemoteMetadataProvider>(MetadataProviderCapabilities.Remote,
            services => new MangaUpdatesMetadataProvider(services.GetRequiredService<MangaUpdatesClient>()),
            MetadataProviderCapabilities.SeriesCoverUrls, MetadataProviderCapabilities.PublicationSummaryRefresh);
    }
}
