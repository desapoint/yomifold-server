using System.Net.Http.Headers;
using MangaOrganizer.Server;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var token = timeout.Token;
var policy = new ProviderRequestPolicy(TimeSpan.Zero, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3));
using var scheduler = new ProviderRequestScheduler("fixture", policy);
using var other = new ProviderRequestScheduler("independent", policy);

// An active background request may finish, but another background request
// cannot queue ahead of an interactive waiter. The bulk waiter must yield too.
using (var active = await scheduler.EnterAsync(ProviderRequestPriority.Background, token))
{
    await scheduler.WaitForSlotAsync(ProviderRequestPriority.Background, token);
    var batch = scheduler.EnterAsync(ProviderRequestPriority.Batch, token);
    var interactive = scheduler.EnterAsync(ProviderRequestPriority.Interactive, token);
    Check(!interactive.IsCompleted && !batch.IsCompleted, "waiters must not enter an occupied provider");
    await Deferred(async () =>
    {
        using var unused = await scheduler.EnterAsync(ProviderRequestPriority.Background, token);
    });
    using (var independent = await other.EnterAsync(ProviderRequestPriority.Interactive, token))
        await other.WaitForSlotAsync(ProviderRequestPriority.Interactive, token);
    active.Dispose();

    using (var foreground = await interactive.WaitAsync(token))
    {
        Check(!batch.IsCompleted, "manual request must precede queued bulk work");
        await scheduler.WaitForSlotAsync(ProviderRequestPriority.Interactive, token);
        await Deferred(async () =>
        {
            using var unused = await scheduler.EnterAsync(ProviderRequestPriority.Background, token);
        });
    }
    using var bulk = await batch.WaitAsync(token);
    await scheduler.WaitForSlotAsync(ProviderRequestPriority.Batch, token);
}

// Cancellation while waiting must not leave a phantom interactive waiter.
using (var active = await scheduler.EnterAsync(ProviderRequestPriority.Background, token))
{
    using var cancelled = new CancellationTokenSource();
    var waiting = scheduler.EnterAsync(ProviderRequestPriority.Interactive, cancelled.Token);
    cancelled.Cancel();
    try { using var unused = await waiting; throw new Exception("expected cancellation"); }
    catch (OperationCanceledException) { }
}
using (var resumed = await scheduler.EnterAsync(ProviderRequestPriority.Background, token))
    await scheduler.WaitForSlotAsync(ProviderRequestPriority.Background, token);

// With a nonzero spacing policy, background work defers rather than sleeping
// inside the gate. Manual work can take the next request slot.
using var spaced = new ProviderRequestScheduler("spaced", policy with { MinimumSpacing = TimeSpan.FromSeconds(1) });
using (var first = await spaced.EnterAsync(ProviderRequestPriority.Background, token))
    await spaced.WaitForSlotAsync(ProviderRequestPriority.Background, token);
using (var second = await spaced.EnterAsync(ProviderRequestPriority.Background, token))
    await Deferred(() => spaced.WaitForSlotAsync(ProviderRequestPriority.Background, token));
using (var foreground = await spaced.EnterAsync(ProviderRequestPriority.Interactive, token))
    await spaced.WaitForSlotAsync(ProviderRequestPriority.Interactive, token);

// Retry-After is a provider-wide restriction, not a background-only delay.
using (var active = await scheduler.EnterAsync(ProviderRequestPriority.Interactive, token))
{
    var error = scheduler.RateLimited(new RetryConditionHeaderValue(TimeSpan.FromSeconds(30)));
    Check(error.RetryAt > DateTimeOffset.UtcNow, "rate-limit deadline");
}
foreach (var priority in new[] { ProviderRequestPriority.Interactive, ProviderRequestPriority.Background, ProviderRequestPriority.Batch })
{
    try
    {
        using var next = await scheduler.EnterAsync(priority, token);
        await scheduler.WaitForSlotAsync(priority, token);
        throw new Exception("expected rate limit");
    }
    catch (MetadataLookupException error) { Check(error.RetryAt > DateTimeOffset.UtcNow, "shared cooldown"); }
}
// Queue expiration must not be reported as an upstream failure or leak a lease.
using (var active = await other.EnterAsync(ProviderRequestPriority.Batch, token))
{
    try
    {
        using var waiting = await other.EnterRequestAsync(ProviderRequestPriority.Interactive, token, TimeSpan.FromMilliseconds(50));
        throw new Exception("expected queue timeout");
    }
    catch (MetadataLookupException error) { Check(error.Kind == "queue-timeout", "distinct queue timeout"); }
}
using (var resumed = await other.EnterRequestAsync(ProviderRequestPriority.Interactive, token)) { }
// A cache hit acquired under the gate never consumes a network slot,
// even if a previous request has imposed spacing or a cooldown.
using var cachedGate = new ProviderRequestScheduler("cache", policy with { MinimumSpacing = TimeSpan.FromMinutes(1) });
using (var cachedLease = await cachedGate.EnterRequestAsync(ProviderRequestPriority.Interactive, token, cacheReady: () => true)) { }
using (var realRequest = await cachedGate.EnterRequestAsync(ProviderRequestPriority.Background, token)) { }
foreach (var priority in new[] { ProviderRequestPriority.Interactive, ProviderRequestPriority.Batch, ProviderRequestPriority.Background })
{
    using var cachedLease = await cachedGate.EnterRequestAsync(priority, token,
        TimeSpan.FromMilliseconds(50), cacheReady: () => true);
}
using (var active = await cachedGate.EnterAsync(ProviderRequestPriority.Interactive, token))
    _ = cachedGate.RateLimited(new RetryConditionHeaderValue(TimeSpan.FromMinutes(1)));
foreach (var priority in new[] { ProviderRequestPriority.Interactive, ProviderRequestPriority.Batch, ProviderRequestPriority.Background })
{
    using var cachedLease = await cachedGate.EnterRequestAsync(priority, token, cacheReady: () => true);
}
await Failure("rate-limited", async () =>
{
    using var unused = await cachedGate.EnterRequestAsync(ProviderRequestPriority.Interactive, token, cacheReady: () => false);
});

// A result becoming cached while waiting must bypass the newly set cooldown.
using var newlyCachedGate = new ProviderRequestScheduler("new-cache", policy);
using (var active = await newlyCachedGate.EnterAsync(ProviderRequestPriority.Interactive, token))
{
    var cacheAvailable = false;
    var waiting = newlyCachedGate.EnterRequestAsync(ProviderRequestPriority.Interactive, token, cacheReady: () => cacheAvailable);
    Check(!waiting.IsCompleted, "interactive request must be waiting");
    _ = newlyCachedGate.RateLimited(new RetryConditionHeaderValue(TimeSpan.FromMinutes(1)));
    cacheAvailable = true;
    active.Dispose();
    using var cachedLease = await waiting;
}

// Each deadline must report its own phase, not the phase it interrupted.
using var budgets = new ProviderRequestScheduler("budgets", policy with
{
    QueueBudget = TimeSpan.FromSeconds(2), ExecutionBudget = TimeSpan.FromMilliseconds(50),
    OperationBudget = TimeSpan.FromMilliseconds(100),
});
await Failure("execution-timeout", () => budgets.ExecuteAsync(token, async network =>
{
    await Task.Delay(Timeout.InfiniteTimeSpan, network);
    return true;
}));
using (var active = await budgets.EnterAsync(ProviderRequestPriority.Batch, token))
    await Failure("overall-timeout", () => budgets.RunOperationAsync(ProviderRequestPriority.Interactive, token, async overall =>
    {
        using var unused = await budgets.EnterRequestAsync(ProviderRequestPriority.Interactive, overall);
        return true;
    }));
using (var recovered = await budgets.EnterRequestAsync(ProviderRequestPriority.Interactive, token)) { }
using (var caller = new CancellationTokenSource())
{
    caller.Cancel();
    try
    {
        await budgets.RunOperationAsync(ProviderRequestPriority.Interactive, caller.Token, _ => Task.FromResult(true));
        throw new Exception("expected caller cancellation");
    }
    catch (OperationCanceledException) { }
}
Check(!ProviderRequestTimeouts.MayWaitForCooldown(ProviderRequestPriority.Interactive), "interactive must not wait for cooldown");
Check(ProviderRequestTimeouts.MayWaitForCooldown(ProviderRequestPriority.Batch), "batch may retry after cooldown");
// Explicit actions outrank passive display, which outranks batch.
// Background work is deferred while any of those requests are waiting.
using var fourLevels = new ProviderRequestScheduler("four-levels", policy);
using (var active = await fourLevels.EnterRequestAsync(ProviderRequestPriority.Background, token))
{
    var bulkWait = fourLevels.EnterRequestAsync(ProviderRequestPriority.Batch, token);
    var displayWait = fourLevels.EnterRequestAsync(ProviderRequestPriority.Display, token);
    var actionWait = fourLevels.EnterRequestAsync(ProviderRequestPriority.Interactive, token);
    await Deferred(async () => { using var unused = await fourLevels.EnterRequestAsync(ProviderRequestPriority.Background, token); });
    active.Dispose();
    using (var action = await actionWait)
        Check(!displayWait.IsCompleted && !bulkWait.IsCompleted, "explicit action precedes display and batch");
    using (var display = await displayWait)
        Check(!bulkWait.IsCompleted, "display precedes batch");
    using var bulk = await bulkWait;
}
using (var active = await fourLevels.EnterRequestAsync(ProviderRequestPriority.Interactive, token))
{
    await Failure("queue-timeout", async () =>
    {
        using var unused = await fourLevels.EnterRequestAsync(ProviderRequestPriority.Display, token, TimeSpan.FromMilliseconds(50));
    });
}
using (var resumed = await fourLevels.EnterRequestAsync(ProviderRequestPriority.Background, token)) { }
// An explicit subscriber promotes a queued passive flight ahead of unrelated
// display work, without performing a duplicate upstream request.
using var sharedGate = new ProviderRequestScheduler("shared", policy);
var flights = new ProviderRequestFlights<string, int>();
var executions = 0;
using (var active = await sharedGate.EnterRequestAsync(ProviderRequestPriority.Interactive, token))
{
    using var passive = new CancellationTokenSource();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<IDisposable>? unrelated = null;
    var first = flights.RunAsync("same", ProviderRequestPriority.Display, passive.Token, async (demand, lifetime) =>
    {
        started.TrySetResult();
        using var slot = await sharedGate.EnterRequestAsync(demand, lifetime);
        Interlocked.Increment(ref executions);
        Check(demand.Priority == ProviderRequestPriority.Interactive, "flight promoted");
        Check(unrelated is not null && !unrelated.IsCompleted, "promoted demand precedes unrelated display");
        return 42;
    });
    await started.Task.WaitAsync(token);
    unrelated = sharedGate.EnterRequestAsync(ProviderRequestPriority.Display, token);
    var second = flights.RunAsync("same", ProviderRequestPriority.Interactive, token, (_, _) =>
        throw new Exception("duplicate worker"));
    passive.Cancel();
    try { await first; throw new Exception("expected subscriber cancellation"); }
    catch (OperationCanceledException) { }
    active.Dispose();
    Check(await second == 42 && executions == 1, "shared result survives one cancelled subscriber");
    using var display = await unrelated;
}
var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using (var subscriber = new CancellationTokenSource())
{
    var pending = flights.RunAsync("abandoned", ProviderRequestPriority.Interactive, subscriber.Token, async (_, lifetime) =>
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan, lifetime); return 0; }
        finally { abandoned.TrySetResult(); }
    });
    subscriber.Cancel();
    try { await pending; throw new Exception("expected last subscriber cancellation"); }
    catch (OperationCanceledException) { }
    await abandoned.Task.WaitAsync(token);
}
Check(await flights.RunAsync("abandoned", ProviderRequestPriority.Interactive, token, (_, _) => Task.FromResult(9)) == 9,
    "cancelled flight removed");
var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finishRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var low = flights.RunAsync("running", ProviderRequestPriority.Display, token, async (demand, lifetime) =>
{
    running.TrySetResult();
    await finishRunning.Task.WaitAsync(lifetime);
    Check(demand.Priority == ProviderRequestPriority.Interactive, "running flight receives promoted demand");
    return 17;
});
await running.Task.WaitAsync(token);
var high = flights.RunAsync("running", ProviderRequestPriority.Interactive, token, (_, _) => throw new Exception("running request duplicated"));
finishRunning.TrySetResult();
Check(await low == 17 && await high == 17, "promotion does not interrupt running work");
// Artwork download gates must be released before the globally serialized
// decoder. Fill the passive buffer allowance while holding a decode, then
// verify a manual request on the SAME host can still download.
using var artwork = new ProviderArtworkPipeline();
using var cdn = new ProviderRequestScheduler("artwork-cdn", policy);
var decoding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseDecode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
Task<string?> Stage(ProviderRequestPriority priority, TaskCompletionSource downloaded,
    CancellationToken caller, bool holdDecode = false) =>
    artwork.RunAsync<string>(cdn, new ProviderRequestDemand(priority), caller,
        () => (false, null), _ =>
        {
            downloaded.TrySetResult();
            return Task.FromResult<byte[]?>([1, 2, 3]);
        }, async (_, lifetime) =>
        {
            if (holdDecode)
            {
                decoding.TrySetResult();
                await releaseDecode.Task.WaitAsync(lifetime);
            }
            return "cover";
        });

var artworkTasks = new List<Task<string?>>();
try
{
    var initialDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    artworkTasks.Add(Stage(ProviderRequestPriority.Batch, initialDownload, token, holdDecode: true));
    await decoding.Task.WaitAsync(token);
    for (var i = 1; i < ProviderArtworkPipeline.MaximumBufferedRenditions - 1; i++)
    {
        var downloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        artworkTasks.Add(Stage(ProviderRequestPriority.Batch, downloaded, token));
        await downloaded.Task.WaitAsync(token); // Would stall if the decoder held the host gate.
    }
    var extraDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    artworkTasks.Add(Stage(ProviderRequestPriority.Batch, extraDownload, token));
    Check(!extraDownload.Task.IsCompleted, "passive artwork must not fill the reserved interactive buffer");
    var manualDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    artworkTasks.Add(Stage(ProviderRequestPriority.Interactive, manualDownload, token));
    await manualDownload.Task.WaitAsync(token);
    Check(!extraDownload.Task.IsCompleted, "artwork buffering remains bounded while the decoder is occupied");
    await Deferred(async () =>
    {
        var unusedDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Stage(ProviderRequestPriority.Background, unusedDownload, token);
    });
    using var cancelledBuffer = new CancellationTokenSource();
    var cancelledDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelledStage = Stage(ProviderRequestPriority.Display, cancelledDownload, cancelledBuffer.Token);
    cancelledBuffer.Cancel();
    try { await cancelledStage; throw new Exception("expected artwork buffer cancellation"); }
    catch (OperationCanceledException) { }
    Check(!cancelledDownload.Task.IsCompleted, "cancelled artwork must not start a download");
}
finally { releaseDecode.TrySetResult(); }
Check((await Task.WhenAll(artworkTasks)).All(result => result == "cover"), "artwork pipeline resumes after decode");
var cachedArtwork = await artwork.RunAsync<string>(cdn, new ProviderRequestDemand(ProviderRequestPriority.Interactive), token,
    () => (true, "cached"), _ => throw new Exception("cached artwork downloaded"), (_, _) => throw new Exception("cached artwork decoded"));
Check(cachedArtwork == "cached", "cached artwork bypasses both stages");

Console.WriteLine("Provider request scheduling smoke passed.");

static async Task Failure(string kind, Func<Task> work)
{
    try { await work(); }
    catch (MetadataLookupException error)
    {
        Check(error.Kind == kind, $"expected {kind}, got {error.Kind}");
        return;
    }
    throw new InvalidOperationException($"expected {kind}");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task Deferred(Func<Task> work)
{
    try { await work(); }
    catch (ProviderRequestDeferredException error)
    {
        Check(error.RetryAt >= DateTimeOffset.UtcNow, "valid deferred retry");
        return;
    }
    throw new InvalidOperationException("expected a deferred request");
}
