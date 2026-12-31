namespace MangaOrganizer.Server;

// Bind capabilities and the command together before prompting for permission.
// Neither the APK nor the request selects an executable, class or broker.
internal sealed record InstalledBrowsePlan(BrowseOption Option, int MaxPage,
    Func<InstalledSourceWorker, DiscoverySource, DiscoveryQuery, CancellationToken, Task<DiscoveryPage>> Run)
{
    internal bool Allows(DiscoveryMode mode, int page) =>
        page >= 1 && page <= MaxPage && (mode switch
        {
            DiscoveryMode.Popular => Option.Modes.Popular,
            DiscoveryMode.Latest => Option.Modes.Latest,
            DiscoveryMode.Search => Option.Modes.Search,
            _ => false
        });
}

internal sealed partial class InstalledSourceWorker
{
    internal static InstalledBrowsePlan? ResolveBrowse(NativeStoredExtension package, NativeExtensionSource source,
        DiscoverySource key)
    {
        if (key != new DiscoverySource(package.PackageName, package.Signer, source.Id, package.Sha256))
            return null;
#if OFFLINE_CATALOGUE_FIXTURE
        if (OfflinePlans.TryGetValue(key, out var reviewed) && reviewed.Option.Name == source.Name &&
            reviewed.Option.Language == source.Language && package.Sources.Count(s => s.Id == source.Id) == 1)
            return reviewed;
#endif
        // Do not rescan an entire multilingual catalog for every unsupported source.
        var plan = CatalogPlan(package, source, key) ?? FactoryPlan(package, source, key);
        return plan != null && package.Sources.Contains(source) && package.Sources.Count(s => s.Id == source.Id) == 1
            ? plan : null;
    }

    private static InstalledBrowsePlan? CatalogPlan(NativeStoredExtension package, NativeExtensionSource source,
        DiscoverySource key)
    {
        if (Matches(package, source))
            return new(new(key, source.Name, source.Language, new(true, false, false, false), Isolated: true,
                ResultLanguages: ["en", "fr"], DirectReading: true,
                ExecutionNotice: "Allow Popular to run verified Pepper&Carrot 1.6.2 in isolation and request metadata from www.peppercarrot.com and framagit.org. English and French only."),
                1, static (worker, identity, query, ct) => worker.SingleCatalog(identity, query, ct));
        return null;
    }

    private static InstalledBrowsePlan? FactoryPlan(NativeStoredExtension package, NativeExtensionSource source,
        DiscoverySource key)
    {
#if STOCK_BROWSE_QUALIFICATION
        if (FactoryOption(package, source, key) is not { } option) return null;
#if STOCK_PAGING_AUDIT || STOCK_GENERATED_SEARCH
        option = option with { OwnerSearch = true };
#else
        return new(option, 2, static (worker, identity, query, ct) => worker.FactoryPage(identity, query, ct));
#endif
#else
        if (source.Language != "en" || !BrokerFactoryAvailable(package, source, key)) return null;
        var option = new BrowseOption(key, source.Name, source.Language,
            new(false, false, true, true), ["ongoing"], Isolated: true, Preview: true, OwnerSearch: true,
            ExecutionNotice: "Allow the signed MangaDex 1.6.9 English extension to send this title to api.mangadex.org. Safe-rated ongoing titles only, oldest chapter update first. Read-only metadata.");
#endif
#if !STOCK_BROWSE_QUALIFICATION || STOCK_PAGING_AUDIT || STOCK_GENERATED_SEARCH
        return new(option, 2, static (worker, identity, query, ct) => worker.OwnerSearchAsync(identity, query, ct));
#endif
    }
}
