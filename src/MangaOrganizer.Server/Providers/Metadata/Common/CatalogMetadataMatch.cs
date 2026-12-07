namespace MangaOrganizer.Server;

internal sealed record CatalogMetadataMatch(string Provider, string? Id, string? Url, SeriesMetadata Metadata,
    MetadataFieldOrigin Origin, IReadOnlyDictionary<string, MetadataSourceIdentity>? Upstream = null)
{
    internal MetadataFieldOrigin ListingOrigin => Origin with { Reference = Url ?? Origin.Reference };
}
internal sealed record MetadataSourceIdentity(string Id, string? Url);
