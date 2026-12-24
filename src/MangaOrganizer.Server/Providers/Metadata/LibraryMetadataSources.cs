namespace MangaOrganizer.Server;

internal sealed class LinkedCatalogMetadata(IRemoteMetadataProvider provider, string label, LibraryStore store) : ILibraryMetadataSource
{
    public LibraryMetadataSourceInfo Info { get; } = new(provider.Id, label, "Use the linked listing or choose a match during review.", CanLink: true, CanRefresh: true);

    public async ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, MetadataProviderConfiguration configuration,
        CancellationToken cancellationToken, bool refresh = false, ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        if (current.ProviderLinks?.FirstOrDefault(link => link.Provider == provider.Id) is not { } linked) return null;
        return await ReadLinked(store, provider, linked, configuration.PreferredTitles, refresh, cancellationToken, priority);
    }

    internal static async Task<MetadataSourceReading?> ReadLinked(LibraryStore store, IRemoteMetadataProvider provider,
        ProviderIdentity linked, string[] titleOrder, bool refresh, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        if (!provider.IsValidId(linked.Id)) return null;
        var reading = (refresh ? null : store.ReadCachedProviderMetadata(linked)) ??
            await RefreshListing(store, provider, linked, cancellationToken, priority);
        return reading is null ? null : reading with { Metadata = MetadataTitlePreferences.Apply(reading.Metadata, titleOrder) };
    }

    internal static async Task<MetadataSourceReading?> RefreshListing(LibraryStore store, IRemoteMetadataProvider provider,
        ProviderIdentity linked, CancellationToken cancellationToken, ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var observed = DateTimeOffset.UtcNow;
        if (await provider.ReadForRefresh(linked.Id, cancellationToken, refresh: true, priority: priority) is not { Id: { } id } candidate ||
            ProviderIdentities.Normalize(candidate.Provider, id) != linked) return null;
        var observedAt = candidate.ListingOrigin.ObservedAt ?? observed;
        var reading = ToReading(candidate with { Origin = candidate.ListingOrigin with { ObservedAt = observedAt } });
        store.CacheProviderMetadata(linked, reading, observedAt);
        return reading;
    }

    internal static MetadataSourceReading ToReading(CatalogMetadataMatch candidate) =>
        new(candidate.Metadata with { ProviderIdentities = candidate.Upstream }, candidate.ListingOrigin, ReviewedProviderCover.From(candidate));
}

internal sealed class CombinedLibraryMetadata(LibraryStore store, RankedMetadataCatalog catalog) : ILibraryMetadataSource
{
    public LibraryMetadataSourceInfo Info { get; } =
        new("combined", "Combined metadata", "Use the enabled linked providers in Settings order.", CanRefresh: true);

    public ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, MetadataProviderConfiguration configuration,
        CancellationToken cancellationToken, bool refresh = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        ReadWithLead(current, configuration, null, cancellationToken, refresh, priority);

    internal async ValueTask<MetadataSourceReading?> ReadWithLead(LinkedMetadata current, MetadataProviderConfiguration configuration,
        string? lead, CancellationToken cancellationToken, bool refresh = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive, bool cachedOnly = false)
    {
        var sources = new List<MetadataSourceReading>();
        MetadataLookupException? failure = null;
        foreach (var preference in configuration.Providers.Where(item => item.AllowsManual).OrderByDescending(item => item.Id == lead))
        {
            if (catalog.FindEmbedded(preference.Id) is { } embedded)
            {
                if (await embedded.ReadArchivesAsync(current.Archives, cancellationToken, priority) is { } local) sources.Add(local);
                continue;
            }
            var link = current.ProviderLinks?.FirstOrDefault(link => link.Provider == preference.Id);
            if (link is null || catalog.Find(preference.Id) is not { } provider || !provider.IsValidId(link.Id)) continue;
            try
            {
                var reading = cachedOnly ? store.ReadCachedProviderMetadata(link)
                    : await LinkedCatalogMetadata.ReadLinked(store, provider, link, configuration.PreferredTitles, refresh, cancellationToken, priority);
                if (reading is not null)
                    sources.Add(reading);
            }
            catch (MetadataLookupException error) { failure ??= error; }
        }
        if (sources.Count == 0 && failure is not null) throw failure;
        return sources.Count == 0 ? null : Compose(sources.ToArray(), configuration.CombineLists, configuration.PreferredTitles);
    }

    internal static MetadataSourceReading Compose(MetadataSourceReading[] sources, bool combineLists, string[] titleOrder) =>
        new(MetadataRefreshPlan.Compose(sources, combineLists, titleOrder), new("combined"),
            sources.Select(source => source.Cover).OfType<ReviewedProviderCover>().FirstOrDefault())
        {
            EmbeddedReadings = sources.Where(source => MetadataProviderCapabilities.IsEmbedded(source.Origin.Source)).ToArray(),
        };
}
