using System.Globalization;

namespace MangaOrganizer.Server;

internal abstract class RemoteMetadataProvider(Uri endpoint, string? localEndpoint)
    : MetadataProviderClient(endpoint, localEndpoint), IRemoteMetadataProvider
{
    public virtual bool IsValidId(string id) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;

    public abstract Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken);
    public Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken) => ReadListing(id, cancellationToken, false);
    public Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh) =>
        ReadListing(id, cancellationToken, refresh);
    protected abstract Task<CatalogMetadataMatch?> ReadListing(string id, CancellationToken cancellationToken, bool refresh);
}
