namespace MangaOrganizer.Server;

internal sealed class LinkedCatalogMetadata(IRemoteMetadataProvider provider, string label, LibraryStore store) : ILibraryMetadataSource
{
    public LibraryMetadataSourceInfo Info { get; } = new(provider.Id, label, "Use the linked listing or choose a match during review.", CanLink: true, CanRefresh: true);

    public async ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, CancellationToken cancellationToken,
        bool refresh = false)
    {
        if (!MetadataProviderSettings.IsEnabled(store, provider.Id) ||
            current.ProviderLinks?.FirstOrDefault(link => link.Provider == provider.Id) is not { } linked) return null;
        return await ReadLinked(store, provider, current.Id, linked, refresh, cancellationToken);
    }

    internal static async Task<MetadataSourceReading?> ReadLinked(LibraryStore store, IRemoteMetadataProvider provider,
        string seriesId, ProviderIdentity linked, bool refresh, CancellationToken cancellationToken)
    {
        if (!provider.IsValidId(linked.Id)) return null;
        var observed = DateTimeOffset.UtcNow;
        var titleOrder = store.ReadMetadataProviderConfiguration().PreferredTitles;
        if (!refresh && store.ReadRecentProviderMetadata(seriesId, linked, observed) is { Metadata.TitleVariants: not null } cached)
            return cached with { Metadata = MetadataTitlePreferences.Apply(cached.Metadata, titleOrder) };
        if (await provider.ReadForRefresh(linked.Id, cancellationToken, refresh) is not { Id: { } id } candidate ||
            ProviderIdentities.Normalize(candidate.Provider, id) != linked) return null;
        var observedAt = candidate.ListingOrigin.ObservedAt ?? observed;
        var reading = ToReading(candidate with { Origin = candidate.ListingOrigin with { ObservedAt = observedAt } });
        store.CacheProviderMetadata(seriesId, linked, reading, observedAt);
        return reading with { Metadata = MetadataTitlePreferences.Apply(reading.Metadata, titleOrder) };
    }

    internal static MetadataSourceReading ToReading(CatalogMetadataMatch candidate) =>
        new(candidate.Metadata, candidate.ListingOrigin, ReviewedProviderCover.From(candidate));
}

internal sealed class CombinedLibraryMetadata(LibraryStore store, RankedMetadataCatalog catalog) : ILibraryMetadataSource
{
    public LibraryMetadataSourceInfo Info { get; } =
        new("combined", "Combined metadata", "Use the enabled linked providers in Settings order.", CanRefresh: true);

    public ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, CancellationToken cancellationToken, bool refresh = false) =>
        ReadWithLead(current, null, cancellationToken, refresh);

    internal async ValueTask<MetadataSourceReading?> ReadWithLead(LinkedMetadata current, string? lead, CancellationToken cancellationToken, bool refresh = false)
    {
        var configuration = store.ReadMetadataProviderConfiguration();
        var sources = new List<MetadataSourceReading>();
        MetadataLookupException? failure = null;
        foreach (var preference in configuration.Providers.Where(item => item.AllowsManual).OrderByDescending(item => item.Id == lead))
        {
            if (catalog.FindEmbedded(preference.Id) is { } embedded)
            {
                if (embedded.ReadArchives(current.Archives, cancellationToken) is { } local) sources.Add(local);
                continue;
            }
            var link = current.ProviderLinks?.FirstOrDefault(link => link.Provider == preference.Id);
            if (link is null || catalog.Find(preference.Id) is not { } provider || !provider.IsValidId(link.Id)) continue;
            try
            {
                if (await LinkedCatalogMetadata.ReadLinked(store, provider, current.Id, link, refresh, cancellationToken) is { } reading)
                    sources.Add(reading);
            }
            catch (MetadataLookupException error) { failure ??= error; }
        }
        if (sources.Count == 0 && failure is not null) throw failure;
        return sources.Count == 0 ? null : Compose(sources.ToArray(), configuration.CombineLists, configuration.PreferredTitles);
    }

    internal static MetadataSourceReading Compose(MetadataSourceReading[] sources, bool combineLists, string[] titleOrder) =>
        new(MetadataRefreshPlan.Compose(sources, combineLists, titleOrder), new("combined"),
            sources.Select(source => source.Cover).OfType<ReviewedProviderCover>().FirstOrDefault());
}
