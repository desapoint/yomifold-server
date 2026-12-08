using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record MetadataProviderFailure(string Provider, DateTimeOffset? RetryAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Deferred = false);
internal sealed record RankedMetadataResult(CatalogMetadataMatch[] Matches, MetadataProviderFailure[] Failures)
{
    public MetadataCandidateGroup[] Groups => MetadataCandidateGroups.Group(Matches);
}

internal sealed class RankedMetadataCatalog(IEnumerable<IRemoteMetadataProvider> adapters,
    IEnumerable<IEmbeddedMetadataProvider> embeddedAdapters, LibraryStore store)
{
    private readonly Dictionary<string, IRemoteMetadataProvider> remote = adapters.ToDictionary(adapter => adapter.Id);
    private readonly Dictionary<string, IEmbeddedMetadataProvider> embedded = embeddedAdapters.ToDictionary(adapter => adapter.Id);

    public async Task<RankedMetadataResult> Search(string title, MetadataProviderPreference[] preferences,
        ReaderDetectionSource[] archives, CancellationToken cancellationToken, bool queued = false)
    {
        var titleOrder = store.ReadMetadataProviderConfiguration().PreferredTitles;
        var titleKey = SeriesSuggestions.Key("", title);
        var results = await Task.WhenAll(preferences.Where(preference => preference.AllowsManual &&
                (embedded.ContainsKey(preference.Id) || remote.ContainsKey(preference.Id)))
            .Select(preference => SearchProvider(preference.Id)));

        return new(results.SelectMany(result => result.Matches).ToArray(),
            results.SelectMany(result => result.Failures).ToArray());

        async Task<RankedMetadataResult> SearchProvider(string id)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(13));
            try
            {
                var priority = queued ? ProviderRequestPriority.Background : ProviderRequestPriority.Interactive;
                if (FindEmbedded(id) is { } source)
                {
                    var reading = await source.ReadArchivesAsync(archives, deadline.Token, priority);
                    if (reading is null) return new([], []);
                    var metadata = reading.Metadata with
                    {
                        SavedStaff = reading.Metadata.Staff.Select(credit => credit with { Origin = reading.Origin }).ToArray(),
                    };
                    return new([new(id, null, null, metadata, reading.Origin)], []);
                }
                var matches = await remote[id].Search(title, deadline.Token, priority);
                return new(matches.DistinctBy(match => match.Id).Select(match => MetadataTitlePreferences.Apply(match, titleOrder)).OrderByDescending(match => MatchRank(match.Metadata, titleKey)).ToArray(), []);
            }
            catch (ProviderRequestDeferredException deferred)
            {
                return new([], [new(id, deferred.RetryAt, Deferred: true)]);
            }
            catch (MetadataLookupException error)
            {
                return new([], [new(id, error.RetryAt)]);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new([], [new(id, null)]);
            }
        }
    }

    internal IRemoteMetadataProvider? Find(string provider) => remote.GetValueOrDefault(provider);
    internal IEmbeddedMetadataProvider? FindEmbedded(string provider) => embedded.GetValueOrDefault(provider);

    private static int MatchRank(SeriesMetadata metadata, string title) =>
        title.Length != 0 && (SeriesSuggestions.Key("", metadata.Title) == title ||
            metadata.AlternateTitles.Any(alias => SeriesSuggestions.Key("", alias) == title)) ? 1 : 0;
}
