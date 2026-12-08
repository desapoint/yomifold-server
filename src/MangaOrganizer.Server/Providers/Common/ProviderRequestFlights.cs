namespace MangaOrganizer.Server;

// Priority is monotonic for the lifetime of shared work. Promotions wake only
// queued acquisitions, not upstream requests already executing.
internal sealed class ProviderRequestDemand(ProviderRequestPriority priority)
{
    private readonly object sync = new();
    private ProviderRequestPriority current = priority;
    private CancellationTokenSource changed = new();

    internal ProviderRequestPriority Priority { get { lock (sync) return current; } }

    internal (ProviderRequestPriority Priority, CancellationToken Changed) Snapshot()
    {
        lock (sync) return (current, changed.Token);
    }

    internal void Promote(ProviderRequestPriority requested)
    {
        CancellationTokenSource previous;
        lock (sync)
        {
            if ((int)requested >= (int)current) return;
            current = requested;
            previous = changed;
            changed = new();
        }
        // At most three promotions per flight. Keep these managed-only signals
        // valid for any acquisition that captured the previous token.
        previous.Cancel();
    }
}

// Single-flight requests are isolated by the caller's exact operation key.
// Each subscriber has an independent deadline; only the last departure cancels
// shared work. Entries are removed before publishing completion, so failures
// and cancellation do not poison future attempts.
internal sealed class ProviderRequestFlights<TKey, TValue> where TKey : notnull
{
    private readonly object sync = new();
    private readonly Dictionary<TKey, Entry> entries = new();

    private sealed class Entry(ProviderRequestPriority priority)
    {
        internal readonly ProviderRequestDemand Demand = new(priority);
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly TaskCompletionSource<TValue> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Subscribers;
        internal bool Finished;
        internal Task? Cancellation;
    }

    internal async Task<TValue> RunAsync(TKey key, ProviderRequestPriority priority, CancellationToken cancellationToken,
        Func<ProviderRequestDemand, CancellationToken, Task<TValue>> work)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Entry entry;
        bool start;
        lock (sync)
        {
            start = !entries.TryGetValue(key, out var found);
            entry = found ?? new Entry(priority);
            if (start) entries.Add(key, entry);
            entry.Subscribers++;
        }
        entry.Demand.Promote(priority);
        if (start) _ = Execute(key, entry, work);
        try
        {
            return await entry.Completion.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            lock (sync)
            {
                if (--entry.Subscribers == 0 && !entry.Finished)
                {
                    if (entries.TryGetValue(key, out var active) && ReferenceEquals(active, entry))
                        entries.Remove(key);
                    // Mark cancellation while ownership is protected, but run
                    // callbacks asynchronously, outside the registry lock.
                    entry.Cancellation = entry.Lifetime.CancelAsync();
                }
            }
        }
    }

    private async Task Execute(TKey key, Entry entry, Func<ProviderRequestDemand, CancellationToken, Task<TValue>> work)
    {
        try
        {
            var value = await work(entry.Demand, entry.Lifetime.Token);
            Finish(key, entry);
            entry.Completion.TrySetResult(value);
        }
        catch (OperationCanceledException error)
        {
            Finish(key, entry);
            entry.Completion.TrySetCanceled(error.CancellationToken);
        }
        catch (Exception error)
        {
            Finish(key, entry);
            entry.Completion.TrySetException(error);
            _ = entry.Completion.Task.Exception; // Observe failure even if every subscriber left.
        }
        finally
        {
            // Finish prevents a new cancellation from starting. Drain any
            // already-started callbacks before disposing their token source.
            try { if (entry.Cancellation is { } cancellation) await cancellation; }
            catch (AggregateException) { /* Callback failures cannot replace the published result. */ }
            finally { entry.Lifetime.Dispose(); }
        }
    }

    private void Finish(TKey key, Entry entry)
    {
        lock (sync)
        {
            entry.Finished = true;
            if (entries.TryGetValue(key, out var active) && ReferenceEquals(active, entry))
                entries.Remove(key);
        }
    }
}
