namespace MangaOrganizer.Server;

internal interface IRemoteMetadataProvider : IProviderCapability
{
    bool IsValidId(string id);
    Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive);
    Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive);
    Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) => Read(id, cancellationToken, priority);

    // Providers may override this with a narrow upstream query. The default
    // reuses normal metadata lookup; callers apply only publication summary fields.
    async Task<MetadataSourceReading?> ReadPublicationSummary(string id, CancellationToken cancellationToken)
    {
        if (await Read(id, cancellationToken) is not { Id: { } returned } match ||
            ProviderIdentities.Normalize(match.Provider, returned) != ProviderIdentities.Normalize(Id, id)) return null;
        return new(match.Metadata, match.ListingOrigin);
    }
}
