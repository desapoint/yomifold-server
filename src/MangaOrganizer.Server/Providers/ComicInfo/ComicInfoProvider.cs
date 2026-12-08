namespace MangaOrganizer.Server;

internal sealed class ComicInfoProvider : IMetadataProviderModule
{
    internal static readonly ProviderDescriptor Definition = new("comicinfo", "ComicInfo",
        "https://anansi-project.github.io/docs/comicinfo/intro");

    public ProviderDescriptor Descriptor => Definition;
    public MetadataProviderPolicy MetadataPolicy { get; } = new(DefaultEnabled: true);

    public void Register(ProviderBuilder builder)
    {
        builder.AddCapability<IEmbeddedMetadataProvider>(MetadataProviderCapabilities.Embedded,
            _ => new LibraryComicInfoMetadata());
        // The embedded adapter owns an idempotently disposed request gate; expose the same
        // instance to the existing library metadata review workflow.
        builder.AddShared<ILibraryMetadataSource>(services =>
            services.GetServices<IEmbeddedMetadataProvider>().Single(adapter => adapter.Id == Definition.Id));
    }
}
