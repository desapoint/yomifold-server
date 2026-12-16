using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed class MetadataSuggestionWorker(LibraryStore store, RankedMetadataCatalog catalog, ILogger<MetadataSuggestionWorker> logger) : BackgroundService
{
    private const int IdleCheckMilliseconds = 30_000;
    private const int ProviderRecheckMilliseconds = 3_000;
    private static readonly TimeSpan DatabaseRetryDelay = TimeSpan.FromSeconds(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (work, retryAt) = store.NextMetadataSuggestion();
                var maxWait = IdleCheckMilliseconds;
                if (work is not null)
                {
                    retryAt = await LookUp(work, stoppingToken);
                    if (retryAt is null) continue;

                    // Avoid rescheduling every other job against the same blocked provider.
                    // Recheck the queue promptly for work that can use a different provider.
                    maxWait = ProviderRecheckMilliseconds;
                }

                var idleMilliseconds = retryAt is { } retry
                    ? Math.Clamp(retry - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 1, maxWait)
                    : maxWait;
                await store.WaitForMetadataSuggestions(TimeSpan.FromMilliseconds(idleMilliseconds), stoppingToken);
            }
            catch (SqliteException error)
            {
                logger.LogWarning("Could not update the metadata suggestion queue (SQLite error {ErrorCode}).", error.SqliteErrorCode);
                await Task.Delay(DatabaseRetryDelay, stoppingToken);
            }
        }
    }

    private async Task<long?> LookUp(MetadataWork work, CancellationToken stoppingToken)
    {
        var targets = store.ReadMetadataLookupTargets(work);
        var state = work.State;
        var proposals = work.Candidates.ToList();
        var attempted = false;
        var providerProgress = false;
        // Remove obsolete folder-local evidence without discarding reusable remote matches.
        proposals.RemoveAll(candidate => candidate.RootId is not null && !targets.Any(target => target.RootId == candidate.RootId &&
            target.Preference.Id == candidate.Provider));
        foreach (var target in targets)
        {
            if (!state.TryGetValue(target.Key, out var saved) || saved.Evidence != target.Evidence)
                state[target.Key] = new(target.Evidence);
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var due = targets.Where(target => !state[target.Key].Complete && (state[target.Key].RetryAt ?? 0) <= now).ToArray();

        // First inspect folder-scoped embedded evidence. It can contradict a
        // title-only Library match and must never be skipped by that match.
        var localTargets = due.Where(target => target.RootId is not null).ToArray();
        foreach (var target in localTargets)
        {
            var archives = store.ReadProviderArchives(target.RootId!.Value, work.SeriesKey, false, true);
            var result = await catalog.Search(work.Title, [target.Preference], archives ?? [], stoppingToken, queued: true);
            Record(target, result);
        }

        if (localTargets.Length > 0)
            targets = store.ReadMetadataLookupTargets(work with { State = state, Candidates = proposals.ToArray() });
        foreach (var target in targets)
            if (!state.TryGetValue(target.Key, out var saved) || saved.Evidence != target.Evidence)
                state[target.Key] = new(target.Evidence);
        var remote = targets.Where(target => target.RootId is null && !state[target.Key].Complete &&
            (state[target.Key].RetryAt ?? 0) <= now).ToArray();
        if (remote.Length > 0)
        {
            var result = await catalog.Search(work.Title, remote.Select(target => target.Preference).ToArray(), [], stoppingToken, queued: true);
            foreach (var target in remote) Record(target, result);
        }

        var required = targets.Select(target => state[target.Key]).ToArray();
        var pending = required.Where(lookup => !lookup.Complete).ToArray();
        var failed = required.Any(lookup => lookup.Failed);
        var retry = pending.Length == 0 ? (long?)null : pending.Min(lookup => lookup.RetryAt ?? now);
        var failures = targets.Where(target => state[target.Key].Failed).Select(target => target.Preference.Id).Distinct();
        var message = pending.Length > 0 ? "Metadata lookup is waiting for provider retries." :
            failed ? "Metadata lookup incomplete: " + string.Join(", ", failures) + ". Retry the lookup or search manually." : null;
        store.FinishMetadataSuggestion(work, proposals, state, message, retry, failed);
        return attempted && !providerProgress ? retry : null;

        void Record(MetadataLookupTarget target, RankedMetadataResult result)
        {
            attempted = true;
            var at = DateTimeOffset.UtcNow;
            var previous = state[target.Key];
            var failure = result.Failures.FirstOrDefault(item => item.Provider == target.Preference.Id);
            if (failure is not null)
            {
                providerProgress |= !failure.Deferred && failure.RetryAt is null;
                var attempts = previous.Attempts + (failure.Deferred ? 0 : 1);
                if (attempts >= 5)
                {
                    state[target.Key] = previous with { Attempts = attempts, Complete = true, Failed = true,
                        RetryAt = null, FinishedAt = at.ToUnixTimeMilliseconds() };
                    return;
                }
                var backoff = at.AddSeconds(failure.Deferred ? 3 : Math.Min(300, 5 * Math.Pow(2, Math.Max(0, attempts - 1))));
                var next = failure.RetryAt is { } providerRetry && providerRetry > backoff ? providerRetry : backoff;
                state[target.Key] = previous with { Attempts = attempts, RetryAt = next.ToUnixTimeMilliseconds() };
                return;
            }

            providerProgress = true;
            var matches = result.Matches.Where(match => match.Provider == target.Preference.Id).ToArray();
            proposals.RemoveAll(candidate => candidate.Provider == target.Preference.Id && candidate.RootId == target.RootId);
            proposals.AddRange(matches.Select(match => MetadataProposal.FromCandidate(match, target.RootId)));
            state[target.Key] = new(target.Evidence, Complete: true, Found: matches.Length > 0, FinishedAt: at.ToUnixTimeMilliseconds());
        }
    }

}
