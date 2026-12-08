using System.Net.Http.Headers;

namespace MangaOrganizer.Server;

// Provider-specific policy, shared scheduling. Background import work never
// waits in the semaphore queue: it yields and the durable suggestion worker
// reschedules it without consuming a failed attempt.
internal enum ProviderRequestPriority { Interactive, Background, Batch }

internal sealed record ProviderRequestPolicy(TimeSpan MinimumSpacing, TimeSpan DefaultCooldown,
    TimeSpan MinimumCooldown, TimeSpan? QueueBudget = null, TimeSpan? ExecutionBudget = null, TimeSpan? OperationBudget = null)
{
    internal TimeSpan InteractiveQueue => QueueBudget ?? ProviderRequestTimeouts.InteractiveQueue;
    internal TimeSpan Execution => ExecutionBudget ?? ProviderRequestTimeouts.NetworkExecution;
    internal TimeSpan InteractiveOperation => OperationBudget ?? ProviderRequestTimeouts.InteractiveOperation;
}

// Queue, transport and enclosing workflow budgets are deliberately distinct.
// A nested deadline propagates caller cancellation; only the owner of the
// expired deadline translates it into a classified provider failure.
internal static class ProviderRequestTimeouts
{
    internal static readonly TimeSpan InteractiveQueue = TimeSpan.FromSeconds(18);
    internal static readonly TimeSpan NetworkExecution = TimeSpan.FromSeconds(12);
    internal static readonly TimeSpan InteractiveOperation = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan InteractiveSearch = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan BackgroundSearch = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan PublicationSummary = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan ArtworkExecution = TimeSpan.FromSeconds(10);

    internal static TimeSpan? OperationBudget(ProviderRequestPriority priority) =>
        priority == ProviderRequestPriority.Interactive ? InteractiveOperation : null;

    internal static TimeSpan SearchBudget(ProviderRequestPriority priority) =>
        priority == ProviderRequestPriority.Background ? BackgroundSearch : InteractiveSearch;

    internal static bool MayWaitForCooldown(ProviderRequestPriority priority) =>
        priority == ProviderRequestPriority.Batch;

    internal static async Task<T> RunAsync<T>(string provider, TimeSpan? budget, string kind,
        CancellationToken cancellationToken, Func<CancellationToken, Task<T>> work)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (budget is null) return await work(cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget.Value);
        try
        {
            var result = await work(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new MetadataLookupException(kind == "execution-timeout" ? $"{provider} timed out during execution." :
                $"{provider} exceeded the overall operation deadline.", kind: kind);
        }
    }
}

internal sealed class ProviderRequestDeferredException(DateTimeOffset retryAt) : Exception("Provider request deferred.")
{
    internal DateTimeOffset RetryAt { get; } = retryAt;
}

internal sealed class ProviderRequestScheduler(string provider, ProviderRequestPolicy policy) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private int interactiveWaiters;
    private int disposed;
    // These timestamps are only accessed while holding the gate.
    private DateTimeOffset nextRequestAt;
    private DateTimeOffset cooldownUntil;

    internal async Task<IDisposable> EnterAsync(ProviderRequestPriority priority, CancellationToken cancellationToken)
    {
        if (priority == ProviderRequestPriority.Batch)
            return await EnterBatchAsync(cancellationToken);
        var interactive = priority == ProviderRequestPriority.Interactive;
        if (interactive) Interlocked.Increment(ref interactiveWaiters);
        var acquired = false;
        try
        {
            if (interactive)
                await gate.WaitAsync(cancellationToken);
            else if (Volatile.Read(ref interactiveWaiters) != 0 || !await gate.WaitAsync(0, cancellationToken))
                throw Deferred();
            acquired = true;
            if (!interactive && Volatile.Read(ref interactiveWaiters) != 0) throw Deferred();
            return new Lease(gate);
        }
        catch
        {
            if (acquired) gate.Release();
            throw;
        }
        finally
        {
            if (interactive) Interlocked.Decrement(ref interactiveWaiters);
        }
    }

    internal Task<T> RunOperationAsync<T>(ProviderRequestPriority priority, CancellationToken cancellationToken,
        Func<CancellationToken, Task<T>> work) =>
        ProviderRequestTimeouts.RunAsync(provider, priority == ProviderRequestPriority.Interactive ? policy.InteractiveOperation : null,
            "overall-timeout", cancellationToken, work);

    internal Task<T> ExecuteAsync<T>(CancellationToken cancellationToken, Func<CancellationToken, Task<T>> work) =>
        ProviderRequestTimeouts.RunAsync(provider, policy.Execution, "execution-timeout", cancellationToken, work);

    // Queue/spacing time is separate from the upstream execution budget.
    // Caller cancellation always wins; only an exhausted queue budget is a
    // scheduling failure. Background work retains its durable deferral.
    internal async Task<IDisposable> EnterRequestAsync(ProviderRequestPriority priority, CancellationToken cancellationToken,
        TimeSpan? interactiveQueueBudget = null, Func<bool>? cacheReady = null)
    {
        // The callback captures the cached value, including a cached null.
        // Once it succeeds, never re-read an entry that might expire.
        var cacheHit = false;
        bool CacheReady() => cacheHit || (cacheHit = cacheReady?.Invoke() == true);
        using var queue = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (priority == ProviderRequestPriority.Interactive)
            queue.CancelAfter(interactiveQueueBudget ?? policy.InteractiveQueue);
        IDisposable? lease = null;
        try
        {
            lease = priority == ProviderRequestPriority.Batch
                ? await EnterBatchAsync(queue.Token, CacheReady)
                : await EnterAsync(priority, queue.Token);
            queue.Token.ThrowIfCancellationRequested();
            // Cache recheck precedes cooldown, spacing and slot consumption.
            if (!CacheReady()) await WaitForSlotAsync(priority, queue.Token);
            return lease;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && queue.IsCancellationRequested)
        {
            lease?.Dispose();
            throw new MetadataLookupException($"{provider} is busy. Try the lookup again.", kind: "queue-timeout");
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    // Bulk operations can wait, but must do so outside the request gate.
    // Recheck interactive demand and spacing on every attempt. A durable
    // background scan instead uses Background and persists its deferred retry.
    private async Task<IDisposable> EnterBatchAsync(CancellationToken cancellationToken, Func<bool>? cacheReady = null)
    {
        while (true)
        {
            IDisposable? lease = null;
            try
            {
                lease = await EnterAsync(ProviderRequestPriority.Background, cancellationToken);
                if (cacheReady?.Invoke() == true) return lease;
                var now = DateTimeOffset.UtcNow;
                if (cooldownUntil > now) throw new MetadataLookupException($"{provider} is rate limited.", cooldownUntil);
                if (Volatile.Read(ref interactiveWaiters) != 0) throw Deferred();
                if (nextRequestAt > now) throw new ProviderRequestDeferredException(nextRequestAt);
                return lease;
            }
            catch (ProviderRequestDeferredException deferred)
            {
                lease?.Dispose();
                var delay = deferred.RetryAt - DateTimeOffset.UtcNow;
                // Poll modestly while busy so a free provider is not left idle.
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 25, 250)), cancellationToken);
            }
            catch
            {
                lease?.Dispose();
                throw;
            }
        }
    }

    // Call only with a lease. Cache hits need no upstream request slot.
    internal async Task WaitForSlotAsync(ProviderRequestPriority priority, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (priority == ProviderRequestPriority.Background && Volatile.Read(ref interactiveWaiters) != 0)
            throw Deferred();
        if (cooldownUntil > now) throw new MetadataLookupException($"{provider} is rate limited.", cooldownUntil);
        if (nextRequestAt > now)
        {
            if (priority == ProviderRequestPriority.Background)
                throw new ProviderRequestDeferredException(nextRequestAt);
            await Task.Delay(nextRequestAt - now, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        nextRequestAt = DateTimeOffset.UtcNow + policy.MinimumSpacing;
    }

    // Call while holding the lease; a service's cooldown applies to both priorities.
    internal MetadataLookupException RateLimited(RetryConditionHeaderValue? retryAfter)
    {
        var now = DateTimeOffset.UtcNow;
        cooldownUntil = retryAfter?.Date ?? now.Add(retryAfter?.Delta ?? policy.DefaultCooldown);
        if (cooldownUntil <= now) cooldownUntil = now.Add(policy.MinimumCooldown);
        return new MetadataLookupException($"{provider} is temporarily unavailable.", cooldownUntil);
    }

    private static ProviderRequestDeferredException Deferred() =>
        new(DateTimeOffset.UtcNow.AddSeconds(3));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) gate.Dispose();
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? held = gate;
        public void Dispose() => Interlocked.Exchange(ref held, null)?.Release();
    }
}
