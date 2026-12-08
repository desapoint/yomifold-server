namespace MangaOrganizer.Server;

internal interface IRemoteMetadataProvider : IProviderCapability
{
    bool IsValidId(string id);
    Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive);
    Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive);
    // Search may omit optional enrichment requiring additional upstream requests.
    // Explicit review/read retains full detail.
    Task<CatalogMetadataMatch?> ReadForSearch(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) => Read(id, cancellationToken, priority);
    Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) => Read(id, cancellationToken, priority);

    // Each adapter must project only the publication summary fields. Use
    // narrow upstream requests when supported; never fetch chapter/volume maps.
    Task<PublicationSummary?> ReadPublicationSummary(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive);
}
