namespace MangaOrganizer.Server;

internal interface IRemoteMetadataProvider
{
    string Id { get; }
    bool IsValidId(string id);
    Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken);
    async Task<IReadOnlyList<CatalogMetadataMatch>?> SearchQueued(string title, CancellationToken cancellationToken) =>
        await Search(title, cancellationToken);
    Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken);
    Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh) => Read(id, cancellationToken);

    async Task<MetadataSourceReading?> ReadProgress(string id, CancellationToken cancellationToken)
    {
        if (await Read(id, cancellationToken) is not { Id: { } returned } match ||
            ProviderIdentities.Normalize(match.Provider, returned) != ProviderIdentities.Normalize(Id, id)) return null;
        return new(match.Metadata, match.ListingOrigin);
    }
}
