namespace MangaOrganizer.Server;

// This is publication metadata, not a user's reading progress or an external tracking update.
internal enum ProviderProgressResult { Refreshed, Unlinked, NoValues, Unavailable, Changed }

internal sealed class ProviderProgressSync(LibraryStore store, RankedMetadataCatalog catalog)
{
    public async Task<ProviderProgressResult> Refresh(Guid root, string key, bool published, CancellationToken cancellationToken)
    {
        if (store.ReadReleaseProgressWork(root, key, published) is not { } original) return ProviderProgressResult.Unlinked;
        var preferences = store.ReadMetadataProviderPreferences().Where(item => item.AllowsManual).ToArray();
        var identities = preferences.Select(preference => original.ProviderLinks?.FirstOrDefault(link => link.Provider == preference.Id))
            .OfType<ProviderIdentity>().Where(identity => catalog.Find(identity.Provider) is not null).ToArray();
        if (identities.Length == 0) return ProviderProgressResult.Unlinked;
        var results = await Task.WhenAll(identities.Select(Read));
        var sources = results.Select(result => result.Source).OfType<MetadataSourceReading>().ToArray();
        var choices = new Dictionary<string, MetadataSourceReading>();
        foreach (var source in sources)
        {
            if (source.Metadata.Status is { Length: > 0 }) choices.TryAdd("status", source);
            if (source.Metadata.TotalChapters is > 0) choices.TryAdd("chapters", source);
            if (source.Metadata.TotalVolumes is > 0) choices.TryAdd("volumes", source);
        }
        if (choices.Count == 0) return results.Any(result => result.Failed) ? ProviderProgressResult.Unavailable : ProviderProgressResult.NoValues;
        cancellationToken.ThrowIfCancellationRequested();
        return store.SaveProviderReleaseProgress(root, key, published, original, choices)
            ? ProviderProgressResult.Refreshed : ProviderProgressResult.Changed;

        async Task<(MetadataSourceReading? Source, bool Failed)> Read(ProviderIdentity identity)
        {
            var adapter = catalog.Find(identity.Provider);
            if (adapter is null || !adapter.IsValidId(identity.Id)) return (null, false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                if (await adapter.Read(identity.Id, deadline.Token) is not { Id: { } id } match ||
                    ProviderIdentities.Normalize(match.Provider, id) != identity) return (null, false);
                return (new(match.Metadata, match.ListingOrigin), false);
            }
            catch (MetadataLookupException) { return (null, true); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return (null, true); }
        }
    }
}
