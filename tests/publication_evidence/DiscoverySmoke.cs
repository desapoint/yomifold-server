using MangaOrganizer.Server;

internal static class DiscoverySmoke
{
    private sealed class Synthetic(Func<DiscoverySource, DiscoveryQuery, CancellationToken, Task<DiscoveryPage>> fetch)
        : IDiscoveryTransport
    {
        public Task<DiscoveryPage> FetchAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token) =>
            fetch(source, query, token);
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Discovery contract failed.");
    }

    public static async Task Run()
    {
        var sources = Enumerable.Range(0, 8).Select(i => new DiscoverySource("org.yomifold.synthetic",
            new string('a', 64), (long.MinValue + i).ToString(System.Globalization.CultureInfo.InvariantCulture), new string('d', 64))).ToArray();
        var enabled = sources.ToDictionary(s => s, _ => new DiscoveryCapabilities(true, true, true, true));
        var search = new DiscoveryQuery(DiscoveryMode.Search, 1, "Example");
        var page = new DiscoveryPage([new("X", "Example"), new("X", "Duplicate"), new("x", "Example")], true);
        int calls = 0, active = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ExtensionDiscovery(new Synthetic(async (source, query, token) =>
        {
            Interlocked.Increment(ref calls);
            var count = Interlocked.Increment(ref active);
            try
            {
                Check(count <= 3);
                if (query.Mode == DiscoveryMode.Search && query.Filters!.Count == 0)
                    await gate.Task.WaitAsync(token);
                if (source == sources[1]) throw new IOException("private diagnostic");
                if (source == sources[2]) return new([new("", "invalid")], false);
                if (source == sources[3]) return new(Enumerable.Repeat(page.Items[0], 101).ToList(), false);
                return page;
            }
            finally { Interlocked.Decrement(ref active); }
        }));

        var results = service.BrowseAsync(enabled, [.. sources, sources[0]], search).ToListAsync().AsTask();
        Check(calls == 3 && active == 3);
        gate.SetResult();
        var all = await results;
        Check(calls == 8 && active == 0 && all.Count == 8 && all.Select(x => x.Source).Distinct().Count() == 8);
        Check(all.Count(x => x.Status == DiscoveryStatus.Failed && x.Page == null) == 3);
        Check(all.Count(x => x.Status == DiscoveryStatus.Success && x.Page is { HasNext: true, Items.Count: 2 }
            && x.Page.Items[0].Title == "Example") == 5);

        var result = all.Single(x => x.Source == sources[0]);
        Check(result.SelectItem("X") == new ExtensionSelection(sources[0], "X"));
        Check(result.SelectItem("x") == new ExtensionSelection(sources[0], "x"));
        Check(result.SelectItem("missing") == null && all.Single(x => x.Source == sources[1]).SelectItem("X") == null);
        async Task<DiscoveryStatus> Single(DiscoverySource source, DiscoveryQuery query) =>
            (await service.BrowseAsync(enabled, [source], query).SingleAsync()).Status;
        Check(await Single(sources[0], new(DiscoveryMode.Popular, 2)) == DiscoveryStatus.Success);
        Check(await Single(sources[0], new(DiscoveryMode.Latest, 1)) == DiscoveryStatus.Success);
        var filtered = search with { Filters = new Dictionary<string, string> { ["genre"] = "adventure" } };
        Check(await Single(sources[0], filtered) == DiscoveryStatus.Success);
        enabled[sources[0]] = new(false, false, true, false);
        Check(await Single(sources[0], filtered) == DiscoveryStatus.Unsupported);
        Check(await Single(sources[0] with { Signer = new string('b', 64) }, search) == DiscoveryStatus.Unavailable);
        Check(await Single(sources[0] with { PackageSha256 = new string('c', 64) }, search) == DiscoveryStatus.Unavailable);
        try { await Single(sources[0] with { PackageSha256 = "" }, search); throw new Exception("Invalid digest"); }
        catch (ArgumentException) { }
        foreach (var invalid in new[] { filtered, search with { Page = 0 }, search with { Text = " " } })
        {
            try { await service.BrowseAsync(enabled, sources, invalid).ToListAsync(); throw new Exception("Invalid query"); }
            catch (ArgumentException) { }
        }
        try { await Single(sources[0] with { SourceId = "01" }, search); throw new Exception("Invalid ID"); }
        catch (ArgumentException) { }
        Check(calls == 11);

        var release = new TaskCompletionSource<DiscoveryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new ExtensionDiscovery(new Synthetic((source, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return source == sources[0] ? Task.FromResult(page) : release.Task;
        })) { Timeout = TimeSpan.FromMilliseconds(250) };
        var partial = await blocked.BrowseAsync(enabled, sources[..4], search).ToListAsync();
        Check(partial[0].Status == DiscoveryStatus.Success && partial.Skip(1).All(x => x.Status == DiscoveryStatus.Timeout));
        Check((await blocked.BrowseAsync(enabled, [sources[0]], search).SingleAsync()).Status == DiscoveryStatus.Timeout);
        Check(calls == 15);
        release.SetResult(page);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { await service.BrowseAsync(enabled, sources, search, cancel.Token).ToListAsync(); throw new Exception("Canceled"); }
        catch (OperationCanceledException) { }
        Console.WriteLine("Passed synthetic per-source browsing, provenance, bounded global search and timeout isolation.");
    }
}
