namespace MangaOrganizer.Server;

internal sealed class EHentaiProvider : IMetadataProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("e-hentai", "E-Hentai", "https://e-hentai.org/");

    public ProviderDescriptor Descriptor => Definition;
    public MetadataProviderPolicy MetadataPolicy { get; } = new(LinkOnly: true);

    public void Register(ProviderBuilder builder)
    {
        builder.AddShared(services => new EHentaiClient(
            services.GetRequiredService<IConfiguration>()["MANGA_ORGANIZER_GALLERY_SERVICE_URL"]));
        builder.AddCapability<IGalleryMetadataProvider>(MetadataProviderCapabilities.Gallery,
            services => new GalleryMetadataProvider(services.GetRequiredService<EHentaiClient>()));
    }
}
