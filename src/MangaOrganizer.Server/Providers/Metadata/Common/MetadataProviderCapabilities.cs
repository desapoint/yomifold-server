namespace MangaOrganizer.Server;

internal static class MetadataProviderCapabilities
{
    internal const string SeriesCoverUrls = "series-cover-urls";

    // Returning cover URLs as series metadata is not an independent artwork
    // capability. That requires its own operation contract and implementation.
    internal static readonly ProviderCapabilityContract<IRemoteMetadataProvider> Remote =
        new("metadata", ["title-search", "id-lookup", "refresh"], [SeriesCoverUrls]);
}
