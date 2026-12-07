namespace MangaOrganizer.Server;

internal static class MetadataProviderCapabilities
{
    internal const string SeriesCoverUrls = "series-cover-urls";
    internal const string PrioritizedQueuedSearch = "prioritized-queued-search";
    internal const string LightweightReleaseProgress = "lightweight-release-progress";

    // Returning cover URLs as series metadata is not an independent artwork
    // capability. That requires its own operation contract and implementation.
    internal static readonly ProviderCapabilityContract<IGalleryMetadataProvider> Gallery =
        new("metadata", ["gallery-url-lookup"], []);

    internal static readonly ProviderCapabilityContract<IEmbeddedMetadataProvider> Embedded =
        new("metadata", ["embedded-metadata"], []);

    internal static readonly ProviderCapabilityContract<IRemoteMetadataProvider> Remote =
        new("metadata", ["title-search", "id-lookup", "refresh"], [SeriesCoverUrls, PrioritizedQueuedSearch, LightweightReleaseProgress]);
}
