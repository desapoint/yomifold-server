namespace MangaOrganizer.Server;

// Local archive metadata is not a remote title-search or ID-lookup service.
internal interface IEmbeddedMetadataProvider : IProviderCapability, ILibraryMetadataSource
{
    Task<MetadataSourceReading?> ReadArchivesAsync(ReaderDetectionSource[] archives, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive);
}
