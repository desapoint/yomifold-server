namespace MangaOrganizer.Server;

internal sealed class MangaUpdatesProvider : IProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("mangaupdates", "MangaUpdates",
        "https://www.mangaupdates.com/", "https://mangaupdates.apidocumentation.com/");

    public ProviderDescriptor Descriptor => Definition;

    public void Register(ProviderBuilder builder)
    {
        builder.AddShared(services => new MangaUpdatesClient(
            services.GetRequiredService<IConfiguration>()["MANGA_ORGANIZER_MANGAUPDATES_SERVICE_URL"]));
        builder.AddCapability<IRemoteMetadataProvider>(MetadataProviderCapabilities.Remote,
            services => new MangaUpdatesMetadataProvider(services.GetRequiredService<MangaUpdatesClient>()),
            MetadataProviderCapabilities.SeriesCoverUrls);
    }
}
