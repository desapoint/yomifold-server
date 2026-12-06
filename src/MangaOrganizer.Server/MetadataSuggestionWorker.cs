using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed class MetadataSuggestionWorker(LibraryStore store, MetadataAgent agent, RankedMetadataCatalog catalog, ILogger<MetadataSuggestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextCacheCleanup = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (now >= nextCacheCleanup)
                {
                    store.RemoveExpiredProviderMetadata(now);
                    nextCacheCleanup = now.AddMinutes(15);
                }
                if (store.NextMetadataSuggestion() is { } work)
                    await LookUp(work, stoppingToken);
            }
            catch (SqliteException error)
            {
                logger.LogWarning("Could not update the metadata suggestion queue (SQLite error {ErrorCode}).", error.SqliteErrorCode);
            }

            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    private async Task LookUp(MetadataWork work, CancellationToken stoppingToken)
    {
        var preferences = store.ReadMetadataProviderPreferences()
            .Where(preference => work.RequestedByOwner ? preference.AllowsManual : preference.AllowsAutomatic)
            .ToArray();
        var alternatives = preferences.Where(preference => preference.Id is not ("anilist" or "comicinfo")).ToArray();
        var ranked = await catalog.Search(work.Title, alternatives, [], stoppingToken);
        var proposals = ranked.Matches.Select(match => new MetadataProposal(null, null, RankedMatch: match)).ToList();
        try
        {
            if (preferences.Any(preference => preference.Id == "anilist"))
            {
                var title = SeriesSuggestions.Key("", work.Title);
                var matches = await agent.SearchQueued(work.Title, stoppingToken);
                if (matches is null && proposals.Count == 0) return;
                var fetchedAt = DateTimeOffset.UtcNow;
                proposals.AddRange((matches ?? []).DistinctBy(match => match.ProviderId).Select(match => new MetadataProposal(match,
                    match.LookupTitles.FirstOrDefault(candidate => SeriesSuggestions.Key("", candidate) == title), fetchedAt))
                    .OrderByDescending(candidate => candidate.MatchingTitle is not null));
            }
            var retry = proposals.Count == 0 ? ranked.Failures.Select(failure => failure.RetryAt).Min() : null;
            store.FinishMetadataSuggestion(work, proposals, proposals.Count == 0 && ranked.Failures.Length > 0
                ? "A metadata provider is temporarily unavailable." : null, retry);
        }
        catch (MetadataLookupException error)
        {
            store.FinishMetadataSuggestion(work, proposals.Count == 0 ? null : proposals, error.Message,
                proposals.Count == 0 ? error.RetryAt : null);
        }
    }
}
