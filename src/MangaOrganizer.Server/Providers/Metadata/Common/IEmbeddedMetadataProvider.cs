namespace MangaOrganizer.Server;

// Local archive metadata is not a remote title-search or ID-lookup service.
internal interface IEmbeddedMetadataProvider : IProviderCapability, ILibraryMetadataSource
{
    MetadataSourceReading? ReadArchives(ReaderDetectionSource[] archives, CancellationToken cancellationToken);
}
