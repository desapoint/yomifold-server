namespace MangaOrganizer.Server;

internal sealed record LibraryMetadataSourceInfo(string Id, string Label, string Description, bool CanLink = false, bool CanRefresh = false);
internal interface ILibraryMetadataSource
{
    LibraryMetadataSourceInfo Info { get; }
    ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, MetadataProviderConfiguration configuration,
        CancellationToken cancellationToken, bool refresh = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive);
}
