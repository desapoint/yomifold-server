namespace MangaOrganizer.Server;

internal interface IRemoteMetadataProvider : IProviderCapability
{
    bool IsValidId(string id);
    Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken);
    async Task<IReadOnlyList<CatalogMetadataMatch>?> SearchQueued(string title, CancellationToken cancellationToken) =>
        await Search(title, cancellationToken);
    Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken);
    Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh) => Read(id, cancellationToken);

    // Providers may override this with a narrow upstream query. The default
    // reuses normal metadata lookup; callers apply only publication summary fields.
    async Task<MetadataSourceReading?> ReadPublicationSummary(string id, CancellationToken cancellationToken)
    {
        if (await Read(id, cancellationToken) is not { Id: { } returned } match ||
            ProviderIdentities.Normalize(match.Provider, returned) != ProviderIdentities.Normalize(Id, id)) return null;
        return new(match.Metadata, match.ListingOrigin);
    }
}
