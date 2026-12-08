namespace MangaOrganizer.Server;

// Bound the number of compressed renditions being downloaded or waiting for
// the decoder. Keep one slot available for explicit actions even when passive
// or bulk work fills its allowance. No host gate is held during admission.
internal sealed class ProviderArtworkAdmission(int capacity)
{
    private readonly object sync = new();
    private readonly List<ProviderRequestDemand> waiting = new();
    private TaskCompletionSource changed = NewSignal();
    private int active;

    internal async Task<IDisposable> EnterAsync(ProviderRequestDemand demand, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timed = false;
        lock (sync) waiting.Add(demand);
        try
        {
            while (true)
            {
                var (priority, promoted) = demand.Snapshot();
                if (!timed && ProviderRequestTimeouts.IsForeground(priority))
                {
                    deadline.CancelAfter(ProviderRequestTimeouts.InteractiveQueue);
                    timed = true;
                }

                Task signal;
                lock (sync)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    // A promoted waiter may move ahead of an earlier passive
                    // waiter. Equal priorities retain arrival order.
                    var first = waiting.MinBy(item => (int)item.Priority);
                    if (ReferenceEquals(first, demand) &&
                        active < (priority == ProviderRequestPriority.Interactive ? capacity : capacity - 1))
                    {
                        active++;
                        return new Reservation(this);
                    }
                    if (priority == ProviderRequestPriority.Background && !promoted.IsCancellationRequested)
                        throw new ProviderRequestDeferredException(DateTimeOffset.UtcNow.AddSeconds(3));
                    signal = changed.Task;
                }

                using var wake = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, promoted);
                try { await signal.WaitAsync(wake.Token); }
                catch (OperationCanceledException) when (promoted.IsCancellationRequested && !deadline.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new MetadataLookupException("Artwork buffering is busy. Try the lookup again.", kind: "queue-timeout");
        }
        finally
        {
            lock (sync)
            {
                waiting.Remove(demand);
                Pulse();
            }
        }
    }

    private void Release()
    {
        lock (sync)
        {
            active--;
            Pulse();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Called only under sync. Waiters always recheck capacity and priority.
    private void Pulse()
    {
        var previous = changed;
        changed = NewSignal();
        previous.TrySetResult();
    }

    private sealed class Reservation(ProviderArtworkAdmission owner) : IDisposable
    {
        private ProviderArtworkAdmission? held = owner;
        public void Dispose() => Interlocked.Exchange(ref held, null)?.Release();
    }
}

internal sealed class ProviderArtworkPipeline : IDisposable
{
    // Four 8 MiB compressed inputs at most; one is reserved for interactive
    // requests. The existing image validation and single decoder bound CPU
    // work independently. Temporary stream/encoding allocations are separate.
    internal const int MaximumBufferedRenditions = 4;
    private readonly ProviderArtworkAdmission admission = new(MaximumBufferedRenditions);
    private readonly ProviderRequestScheduler processing = new("Artwork processing", new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));

    internal async Task<T?> RunAsync<T>(ProviderRequestScheduler host, ProviderRequestDemand demand,
        CancellationToken cancellationToken, Func<(bool Hit, T? Value)> readCache,
        Func<CancellationToken, Task<byte[]?>> download, Func<byte[], CancellationToken, Task<T?>> encode) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cached = readCache();
        if (cached.Hit) return cached.Value;
        using var buffer = await admission.EnterAsync(demand, cancellationToken);
        cached = readCache();
        if (cached.Hit) return cached.Value;
        byte[]? bytes;
        using (await host.EnterRequestAsync(demand, cancellationToken, cacheReady: () => (cached = readCache()).Hit))
        {
            if (cached.Hit) return cached.Value;
            bytes = await host.ExecuteAsync(cancellationToken, download);
        }

        // The host is free as soon as the response is buffered. A queued
        // background decode cannot block a subsequent interactive download.
        if (bytes is null) return null;
        using var decode = await processing.EnterRequestAsync(demand, cancellationToken);
        return await processing.ExecuteAsync(cancellationToken, token => encode(bytes, token));
    }

    public void Dispose() => processing.Dispose();
}
