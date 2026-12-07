namespace MangaOrganizer.Server;

internal sealed class MangaBakaProvider : IProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("mangabaka", "MangaBaka",
        "https://mangabaka.org/", "https://mangabaka.org/about/data-license");

    public ProviderDescriptor Descriptor => Definition;

    public void Register(ProviderBuilder builder)
    {
        builder.AddShared(services => new MangaBakaClient(
            services.GetRequiredService<IConfiguration>()["MANGA_ORGANIZER_MANGABAKA_SERVICE_URL"]));
        builder.AddCapability<IRemoteMetadataProvider>(MetadataProviderCapabilities.Remote,
            services => new MangaBakaMetadataProvider(services.GetRequiredService<MangaBakaClient>()),
            MetadataProviderCapabilities.SeriesCoverUrls);
    }
}
