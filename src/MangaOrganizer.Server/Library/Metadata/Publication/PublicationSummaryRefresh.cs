namespace MangaOrganizer.Server;

// This is publication metadata, not a user's reading progress or an external tracking update.
internal enum PublicationSummaryRefreshResult { Refreshed, Unlinked, NoValues, Unavailable, Changed, ReviewRequired, ReviewBusy }

internal sealed class PublicationSummaryRefresh(LibraryStore store, RankedMetadataCatalog catalog, LibraryMetadataRefresh reviews)
{
    public async Task<(PublicationSummaryRefreshResult Result, MetadataRefreshStatus? Review)> Refresh(Guid owner, Guid root, string key, bool published, CancellationToken cancellationToken)
    {
        if (store.ReadReleaseProgressWork(root, key, published) is not { } original) return (PublicationSummaryRefreshResult.Unlinked, null);
        var preferences = store.ReadMetadataProviderPreferences().Where(item => item.AllowsManual).ToArray();
        var identities = preferences.Select(preference => original.ProviderLinks?.FirstOrDefault(link => link.Provider == preference.Id))
            .OfType<ProviderIdentity>().Where(identity => MetadataProviderCapabilities.CanRefreshPublication(identity.Provider) && catalog.Find(identity.Provider) is not null).ToArray();
        if (identities.Length == 0) return (PublicationSummaryRefreshResult.Unlinked, null);
        var results = await Task.WhenAll(identities.Select(Read));
        var sources = results.Select(result => result.Source).OfType<MetadataSourceReading>().ToArray();
        var choices = new Dictionary<string, MetadataSourceReading>();
        foreach (var source in sources)
        {
            if (source.Metadata.Status is { Length: > 0 }) choices.TryAdd("status", source);
            if (source.Metadata.TotalChapters is > 0) choices.TryAdd("chapters", source);
            if (source.Metadata.TotalVolumes is > 0) choices.TryAdd("volumes", source);
        }
        if (choices.Count == 0)
            return (results.Any(result => result.Failed) ? PublicationSummaryRefreshResult.Unavailable : PublicationSummaryRefreshResult.NoValues, null);
        cancellationToken.ThrowIfCancellationRequested();
        var fields = MetadataRefreshPlan.Compare(original, sources, fill: false, "", new Dictionary<string, MetadataArtworkProposal>(),
            publicationOnly: true);
        if (fields.Any(field => field.NeedsReview))
        {
            var readings = sources.ToDictionary(source => source.Origin.Source);
            var review = reviews.StartPublicationReview(owner, root, key, published, original, readings);
            return (review is null ? PublicationSummaryRefreshResult.ReviewBusy : PublicationSummaryRefreshResult.ReviewRequired, review);
        }
        var changed = fields.Select(field => field.Key).ToHashSet();
        var updates = choices.Where(choice => changed.Contains(choice.Key)).ToDictionary();
        return (updates.Count == 0 || store.SaveProviderReleaseProgress(root, key, published, original, updates)
            ? PublicationSummaryRefreshResult.Refreshed : PublicationSummaryRefreshResult.Changed, null);

        async Task<(MetadataSourceReading? Source, bool Failed)> Read(ProviderIdentity identity)
        {
            var adapter = catalog.Find(identity.Provider);
            if (adapter is null || !adapter.IsValidId(identity.Id)) return (null, false);
            try
            {
                var summary = await ProviderRequestTimeouts.RunAsync(identity.Provider, ProviderRequestTimeouts.PublicationSummary,
                    "overall-timeout", cancellationToken, token => adapter.ReadPublicationSummary(identity.Id, token));
                return (summary?.ToReading(), false);
            }
            catch (MetadataLookupException) { return (null, true); }
        }
    }
}
