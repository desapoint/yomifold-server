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
Console.WriteLine("Provider request scheduling smoke passed.");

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
