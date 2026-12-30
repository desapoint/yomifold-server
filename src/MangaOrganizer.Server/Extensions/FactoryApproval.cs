namespace MangaOrganizer.Server;

internal sealed record FactoryDecision(DiscoverySource Identity, string Scope, string Action, Guid? Approval, string? Query = null);

internal sealed partial class NativeExtensionStore
{
    private readonly FactoryApprovals searchApprovals = new();

    internal static BrowseOption RegisterSearch(NativeStoredExtension package, BrowseOption option)
    {
        var key = option.Identity;
        if (!option.Isolated || !option.Preview || option.DirectReading || option.ExecutionNotice == null ||
            option.Modes != new DiscoveryCapabilities(false, false, true, true) ||
            option.StatusOptions is not ["ongoing"] ||
            !InstalledSourceWorker.MatchesFactory(package, new(key.SourceId, option.Name, option.Language), key))
            throw ReviewChanged();
        return option with { ApprovalScope = Fingerprint("bounded-search-v1", key.Package, key.Signer,
            key.PackageSha256, key.SourceId, option.Language, package.InstalledAt, option.ExecutionNotice) };
    }

    internal Task<Guid?> DecideFactoryAsync(Guid owner, FactoryDecision decision, CancellationToken token)
    {
        if (decision.Action == "revoke" && decision.Approval is { } id)
        {
            searchApprovals.Revoke(owner, id);
            return Task.FromResult<Guid?>(null);
        }
        return MutateAsync(() =>
        {
            var option = RequireOption(decision.Identity, true);
            if (decision.Action != "approve" || decision.Approval != null || option.ApprovalScope == null ||
                option.ApprovalScope != decision.Scope) throw ReviewChanged();
            token.ThrowIfCancellationRequested();
            return Task.FromResult<Guid?>(searchApprovals.Approve(owner, option, decision.Query));
        }, token);
    }
}

// One short-lived grant per qualified source. The browser never supplies a network target.
internal sealed class FactoryApprovals
{
    private sealed class Grant(Guid owner, BrowseOption option, string query)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly Guid Owner = owner;
        internal readonly string Scope = option.ApprovalScope!;
        internal readonly CancellationTokenSource Stop = new(TimeSpan.FromMinutes(5));
        internal readonly string Query = query;
        internal readonly HashSet<string> Seen = new(StringComparer.Ordinal);
        internal int Next = 1;
    }

    private readonly Dictionary<DiscoverySource, Grant> grants = new();
    private static NativeExtensionFailure Expired() => new(409, "Review this search again.");

    internal Guid Approve(Guid owner, BrowseOption option, string? query)
    {
        if (owner == Guid.Empty || option.ApprovalScope == null) throw Expired();
        if (!InstalledSourceWorker.ValidOwnerTitle(query)) throw new NativeExtensionFailure(400, "Enter a valid title.");
#if STOCK_PAGING_AUDIT
        if (query != "School") throw Expired();
#endif
        var grant = new Grant(owner, option, query!);
        Grant? old;
        lock (grants)
        {
            grants.TryGetValue(option.Identity, out old);
            grants[option.Identity] = grant;
        }
        old?.Stop.Cancel();
        return grant.Id;
    }

    internal void Clear()
    {
        Grant[] active;
        lock (grants)
        {
            active = grants.Values.ToArray();
            grants.Clear();
        }
        foreach (var grant in active) grant.Stop.Cancel();
    }

    internal void Revoke(Guid owner, Guid id)
    {
        Grant? grant;
        lock (grants)
        {
            var pair = grants.FirstOrDefault(p => p.Value.Owner == owner && p.Value.Id == id);
            grant = pair.Value;
            if (grant != null) grants.Remove(pair.Key);
        }
        grant?.Stop.Cancel();
    }

    private Grant Current(Guid owner, BrowseOption option, BrowseRequest request)
    {
        if (!grants.TryGetValue(option.Identity, out var grant) || grant.Id != request.Approval ||
            grant.Owner != owner || grant.Scope != option.ApprovalScope || grant.Stop.IsCancellationRequested)
            throw Expired();
        return grant;
    }

    internal CancellationTokenSource Begin(Guid owner, BrowseOption option, BrowseRequest request, CancellationToken token)
    {
        lock (grants)
        {
            var grant = Current(owner, option, request);
            if (request.Query != grant.Query || request.Identity != option.Identity || !request.RunIsolated || request.Mode != "search" ||
                request.Status != "ongoing" || request.Page is not (1 or 2) || request.Page != grant.Next)
                throw Expired();
            grant.Next = 0;
            return CancellationTokenSource.CreateLinkedTokenSource(token, grant.Stop.Token);
        }
    }

    internal void RequireResult(Guid owner, BrowseOption option, BrowseRequest request, string remoteId)
    {
        lock (grants)
            if (!Current(owner, option, request).Seen.Contains(remoteId)) throw Expired();
    }

    internal void Complete(Guid owner, BrowseOption option, BrowseRequest request, DiscoveryPage? page)
    {
        lock (grants)
        {
            var grant = Current(owner, option, request);
            if (page == null || page.Items.Any(i => !grant.Seen.Add(i.RemoteId))) throw Expired();
            if (request.Page == 1 && page.HasNext) grant.Next = 2;
        }
    }
}
