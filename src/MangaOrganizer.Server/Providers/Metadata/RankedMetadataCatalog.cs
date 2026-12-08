using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record MetadataProviderFailure(string Provider, DateTimeOffset? RetryAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Deferred = false, string Kind = "upstream");
internal sealed record RankedMetadataResult(CatalogMetadataMatch[] Matches, MetadataProviderFailure[] Failures)
{
    public MetadataCandidateGroup[] Groups => MetadataCandidateGroups.Group(Matches);
}

// Continuations retain server-produced matches only, scoped to the authenticated
// owner and original query. They are short-lived, bounded, and never persisted.
internal sealed record MetadataSearchScope(Guid Owner, Guid? Root, string? SeriesKey, bool Published, string Query, bool Exact);
internal sealed record MetadataSearchContinuation(MetadataSearchScope Scope, string[] Providers, RankedMetadataResult Result);

internal sealed class RankedMetadataCatalog(IEnumerable<IRemoteMetadataProvider> adapters,
    IEnumerable<IEmbeddedMetadataProvider> embeddedAdapters, LibraryStore store, ILogger<RankedMetadataCatalog> logger) : IDisposable
{
    private readonly MemoryCache continuations = new(new MemoryCacheOptions { SizeLimit = 32 });

    internal MetadataSearchContinuation? ResumeSearch(string token, MetadataSearchScope scope, string provider) =>
        Guid.TryParseExact(token, "N", out _) &&
        continuations.TryGetValue<MetadataSearchContinuation>(token, out var saved) && saved is not null &&
        saved.Scope == scope && saved.Providers.Contains(provider, StringComparer.Ordinal) ? saved : null;

    internal void RememberSearch(string token, MetadataSearchContinuation continuation) =>
        continuations.Set(token, continuation, new MemoryCacheEntryOptions
        {
            Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
        });

    internal static RankedMetadataResult MergeRetry(MetadataSearchContinuation previous, string provider, RankedMetadataResult update)
    {
        int Order(string id) => Array.IndexOf(previous.Providers, id);
        return new(previous.Result.Matches.Where(item => item.Provider != provider).Concat(update.Matches)
                .OrderBy(item => Order(item.Provider)).ToArray(),
            previous.Result.Failures.Where(item => item.Provider != provider).Concat(update.Failures)
                .OrderBy(item => Order(item.Provider)).ToArray());
    }

    public void Dispose() => continuations.Dispose();
    private readonly Dictionary<string, IRemoteMetadataProvider> remote = adapters.ToDictionary(adapter => adapter.Id);
    private readonly Dictionary<string, IEmbeddedMetadataProvider> embedded = embeddedAdapters.ToDictionary(adapter => adapter.Id);

    public async Task<RankedMetadataResult> Search(string title, MetadataProviderPreference[] preferences,
        ReaderDetectionSource[] archives, CancellationToken cancellationToken, bool queued = false, Func<RankedMetadataResult, string[], Task>? onProgress = null)
    {
        var titleOrder = store.ReadMetadataProviderConfiguration().PreferredTitles;
        var titleKey = SeriesSuggestions.Key("", title);
        var ids = preferences.Where(preference => preference.AllowsManual &&
                (embedded.ContainsKey(preference.Id) || remote.ContainsKey(preference.Id)))
            .Select(preference => preference.Id).ToArray();
        var results = new RankedMetadataResult?[ids.Length];
        RankedMetadataResult Snapshot() => new(results.OfType<RankedMetadataResult>().SelectMany(result => result.Matches).ToArray(),
            results.OfType<RankedMetadataResult>().SelectMany(result => result.Failures).ToArray());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = ids.Select((id, index) => (Index: index, Work: SearchProvider(id))).ToList();
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (onProgress is not null) await onProgress(Snapshot(), ids);
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending.Select(item => item.Work));
                var item = pending.First(entry => entry.Work == finished);
                results[item.Index] = await finished;
                pending.Remove(item);
                lifetime.Token.ThrowIfCancellationRequested();
                if (onProgress is not null) await onProgress(Snapshot(), pending.Select(entry => ids[entry.Index]).ToArray());
            }
            return Snapshot();
        }
        finally
        {
            // Cancel before draining; a failed write is not necessarily a client disconnect.
            lifetime.Cancel();
            try { await Task.WhenAll(pending.Select(item => item.Work)); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) { logger.LogWarning(error, "Failed to drain metadata search tasks."); }
        }

        async Task<RankedMetadataResult> SearchProvider(string id)
        {
            var priority = queued ? ProviderRequestPriority.Background : ProviderRequestPriority.Interactive;
            try
            {
                return await ProviderRequestTimeouts.RunAsync<RankedMetadataResult>(id, ProviderRequestTimeouts.SearchBudget(priority),
                    "overall-timeout", lifetime.Token, async token =>
                {
                if (FindEmbedded(id) is { } source)
                {
                    var reading = await source.ReadArchivesAsync(archives, token, priority);
                    if (reading is null) return new([], []);
                    var metadata = reading.Metadata with
                    {
                        SavedStaff = reading.Metadata.Staff.Select(credit => credit with { Origin = reading.Origin }).ToArray(),
                    };
                    return new([new(id, null, null, metadata, reading.Origin)], []);
                }
                var matches = await remote[id].Search(title, token, priority);
                return new(matches.DistinctBy(match => match.Id).Select(match => MetadataTitlePreferences.Apply(match, titleOrder)).OrderByDescending(match => MatchRank(match.Metadata, titleKey)).ToArray(), []);
                });
            }
            catch (ProviderRequestDeferredException deferred)
            {
                return new([], [new(id, deferred.RetryAt, Deferred: true, Kind: "deferred")]);
            }
            catch (MetadataLookupException error)
            {
                return new([], [new(id, error.RetryAt, Kind: error.Kind)]);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Metadata provider {Provider} failed unexpectedly.", id);
                return new([], [new(id, null, Kind: "upstream")]);
            }
        }
    }

    internal async Task<RankedMetadataResult> SearchExact(IRemoteMetadataProvider adapter, string id, string[] titleOrder,
        CancellationToken cancellationToken)
    {
        try
        {
            var match = await ProviderRequestTimeouts.RunAsync(adapter.Id, ProviderRequestTimeouts.InteractiveSearch,
                "overall-timeout", cancellationToken, token => adapter.ReadForSearch(id, token));
            return new(match is null ? [] : [MetadataTitlePreferences.Apply(match, titleOrder)], []);
        }
        catch (MetadataLookupException error)
        {
            return new([], [new(adapter.Id, error.RetryAt, Kind: error.Kind)]);
        }
        catch (ProviderRequestDeferredException error)
        {
            return new([], [new(adapter.Id, error.RetryAt, Deferred: true, Kind: "deferred")]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning(error, "Metadata provider {Provider} exact lookup failed unexpectedly.", adapter.Id);
            return new([], [new(adapter.Id, null, Kind: "upstream")]);
        }
    }

    internal IRemoteMetadataProvider? Find(string provider) => remote.GetValueOrDefault(provider);
    internal IEmbeddedMetadataProvider? FindEmbedded(string provider) => embedded.GetValueOrDefault(provider);

    private static int MatchRank(SeriesMetadata metadata, string title) =>
        title.Length != 0 && (SeriesSuggestions.Key("", metadata.Title) == title ||
            metadata.AlternateTitles.Any(alias => SeriesSuggestions.Key("", alias) == title)) ? 1 : 0;
}
