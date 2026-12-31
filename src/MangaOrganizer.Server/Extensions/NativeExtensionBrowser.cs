using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

// Only an explicitly provisioned, isolated transport can supply opted-in, revision-specific approvals.
// The built-in adapter never loads APK code.
internal sealed record ApprovedDiscovery(ExtensionDiscovery Service,
    Func<DiscoverySource, DiscoveryCapabilities?> Resolve, bool BuiltIn = false, IChapterFeed? Chapters = null,
    ISourceArtwork? Artwork = null, Func<DiscoverySource, bool>? Metadata = null);
internal sealed record BrowseFilter(string Key, string Label, string Any, string[] Values, string Kind = "select");
internal sealed record BrowseOption(DiscoverySource Identity, string Name, string Language, DiscoveryCapabilities Modes, string[]? StatusOptions = null, bool Isolated = false, bool Aggregate = false, string[]? ResultLanguages = null,
    string? ExecutionNotice = null, bool DirectReading = false, bool Preview = false, bool TwoPagePreview = false, string? ApprovalScope = null, bool OwnerSearch = false, bool MetadataProvider = false, int MaxPage = 10000)
{
    // Only expose choices that have an admitted worker or transport encoding.
    // A fixed approval constraint is not an editable filter.
    internal BrowseFilter[]? ProjectedFilters { get; init; }
    public BrowseFilter[] SearchFilters => ProjectedFilters ?? (Modes.Search && Modes.Filters && !OwnerSearch && !TwoPagePreview &&
        StatusOptions is { Length: > 0 } ? [new("status", "Search status", "Any publication status", StatusOptions)] : []);

    // Never part of the public wire format or supplied by a client.
    public string? CatalogueGrant { get; init; }
    internal InstalledBrowsePlan? Plan { get; init; }
}
internal sealed record BrowseRequest(DiscoverySource? Identity, string? Mode, int Page, string? Query, string? Status = null, bool RunIsolated = false, Guid? Approval = null, Dictionary<string, string>? Filters = null, string? CatalogueGrant = null);
internal sealed record BrowseHit(Guid Selection, string Title, string RemoteId, bool Linked, SourceMetadata? Metadata, string? Language = null, bool Reviewable = false, ReviewedTarget? Reviewed = null, bool ReaderReview = false);
internal sealed record ReviewedTarget(string WorkId, string Decision);
internal sealed record BrowseResponse(string Status, bool HasNext, IReadOnlyList<BrowseHit> Hits);
internal sealed record ReviewRequest(Guid Selection, string? Query, bool Automatic = false);
internal sealed record RetainedHit(ExtensionSelection Selection, string Title, SourceMetadata? Metadata = null);
internal sealed record AddSeriesRequest(Guid Selection, bool ConfirmNew, bool IncludeMetadata = false, MetadataChange? Edited = null, bool? SaveSourceCover = null);
internal sealed record LinkRequest(Guid Selection, string? WorkId);
internal sealed record WorkChoice(string WorkId, string Title, bool Preferred = false, string Kind = "manga");

internal sealed partial class NativeExtensionStore
{
    private readonly MemoryCache selections = new(new MemoryCacheOptions { SizeLimit = 2400 });

    private IEnumerable<BrowseOption> Options(NativeStoredExtension package)
    {
        if (discovery == null || package.State != Stored || (discovery.BuiltIn && !verifier.Available)) yield break;
        if (discovery.BuiltIn && CatalogueState(package) is { } state)
        {
            foreach (var option in CatalogueOptions(package, state)) yield return option;
            yield break;
        }
        foreach (var source in package.Sources)
        {
            var key = new DiscoverySource(package.PackageName, package.Signer, source.Id, package.Sha256);
            if (discovery.BuiltIn && InstalledSourceWorker.ResolveBrowse(package, source, key) is { } plan)
            {
                var option = plan.Option with { Plan = plan, MaxPage = plan.MaxPage };
                yield return option.OwnerSearch ? RegisterSearch(package, option) : option;
                continue;
            }
#if STOCK_PAGING_AUDIT
            // The restricted profile must never fall back to a network adapter.
            if (package.PackageName == MangaDexDiscovery.Package) continue;
#endif
            if (discovery.BuiltIn && !MangaDexDiscovery.Matches(package, source)) continue;
            if (discovery.Resolve(key) is { } modes)
                yield return new(key, source.Name, source.Language, modes, discovery.BuiltIn && modes.Filters ? MangaDexDiscovery.StatusOptions : null,
                    Aggregate: discovery.BuiltIn && source.Language == "all", MetadataProvider: modes.Search &&
                        (discovery.BuiltIn || discovery.Metadata?.Invoke(key) == true));
        }
    }

    private BrowseOption RequireOption(DiscoverySource? identity, bool verifyFile = false)
    {
        RequireEnabled();
        if (discovery != null && identity?.Package is { Length: > 0 and <= 255 })
        {
            using var db = Open();
            if (FindInstalled(db, identity.Package) is { } current &&
                Options(current).FirstOrDefault(x => x.Identity == identity) is { } option)
            {
                if (!verifyFile) return option;
                var path = ArtifactPath(current.Sha256);
                UpgradeBackup.RequireOrdinaryPath(artifacts);
                UpgradeBackup.RequireOrdinaryPath(path);
                using var file = File.OpenRead(path);
                if (file.Length <= 50 * 1024 * 1024 &&
                    Convert.ToHexStringLower(SHA256.HashData(file)) == identity.PackageSha256)
                    return option;
            }
        }
        throw new NativeExtensionFailure(409, "Source unavailable or changed. Refresh the extension list.");
    }

    internal async Task<BrowseResponse> BrowseAsync(BrowseRequest request, CancellationToken token, Guid owner = default)
    {
        var option = RequireOption(request.Identity, true);
        if (option.CatalogueGrant != request.CatalogueGrant ||
            (option.CatalogueGrant != null && owner != catalogueOwner)) throw ReviewChanged();
        if (option.Isolated && (!request.RunIsolated || option.ExecutionNotice == null))
            throw new NativeExtensionFailure(400, "Approve isolated execution for this revision.");
        if (option.Isolated && (option.Plan == null || request.Page < 1 || request.Page > option.Plan.MaxPage))
            throw new NativeExtensionFailure(400, "Unsupported operation or page for this source.");
#if STOCK_PAGING_AUDIT
        if (option.TwoPagePreview && (request.Mode != "search" || request.Page is not (1 or 2) ||
            request.Query != "School" || request.Status != "ongoing"))
            throw new NativeExtensionFailure(400, "Outside approved search scope.");
#endif
        var mode = request.Mode switch {
            "popular" => DiscoveryMode.Popular, "latest" => DiscoveryMode.Latest, "search" => DiscoveryMode.Search,
            _ => throw new NativeExtensionFailure(400, "Invalid discovery mode.")
        };
        if (option.Plan is { } plan && !plan.Allows(mode, request.Page))
        {
            if (option.OwnerSearch || !option.Preview)
                throw new NativeExtensionFailure(400, "Unsupported operation for this source.");
            return new("Unsupported", false, []);
        }
        var filters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.Filters != null)
        {
            var allowed = option.SearchFilters;
            if (mode != DiscoveryMode.Search || request.Filters.Count > allowed.Length ||
                request.Filters.Count > 24 || request.Status != null)
                throw new NativeExtensionFailure(400, "Invalid search filters.");
            foreach (var (key, value) in request.Filters)
            {
                if (!allowed.Any(f => f.Key == key && f.Values.Contains(value)))
                    throw new NativeExtensionFailure(400, "Unsupported search filter.");
                filters.Add(key, value);
            }
        }
        using var authorization = option.ApprovalScope == null ? null :
            searchApprovals.Begin(owner, option, request, token);
        if (authorization != null) token = authorization.Token;
        if (request.Status != null && (mode != DiscoveryMode.Search || option.StatusOptions?.Contains(request.Status) != true))
            throw new NativeExtensionFailure(400, "Unsupported status filter.");
        if (request.Status != null) filters.Add("status", request.Status);
        var query = new DiscoveryQuery(mode, request.Page, request.Query?.Trim() ?? "",
            filters.Count == 0 ? null : filters);
        var enabled = new Dictionary<DiscoverySource, DiscoveryCapabilities> { [option.Identity] = option.Modes };
        DiscoveryResult result;
        try
        {
            var service = discovery!.Service;
            if (option.Isolated)
            {
                service = new ExtensionDiscovery(new InstalledSourceWorker(transport, key =>
                {
                    var installed = RequireOption(key, true);
                    if (!installed.Isolated || installed.ApprovalScope != option.ApprovalScope || installed.CatalogueGrant != option.CatalogueGrant)
                        throw new InvalidDataException();
                    return ArtifactPath(key.PackageSha256);
                }, option.Plan, authorization != null)) { Timeout = TimeSpan.FromSeconds(35) };
            }
            result = await service.BrowseAsync(enabled, [option.Identity], query, token).SingleAsync(token);
        }
        catch (ArgumentException) { throw new NativeExtensionFailure(400, "Invalid discovery query."); }
        var current = RequireOption(option.Identity, option.Isolated);
        if (current.ApprovalScope != option.ApprovalScope || current.CatalogueGrant != option.CatalogueGrant) throw ReviewChanged();
        token.ThrowIfCancellationRequested();
        if (authorization != null && result.Status == DiscoveryStatus.Success)
            searchApprovals.Complete(owner, current, request, result.Page);
        List<BrowseHit> hits = [];
        if (result.Page is { Items.Count: > 0 })
        {
            using var db = Open();
            var linked = BrowseLinks(db, option, owner, result.Page.Items.Select(i => i.RemoteId));
            foreach (var item in result.Page.Items)
            {
                var isLinked = linked.TryGetValue(item.RemoteId, out var reviewed);
                if (option.OwnerSearch || (option.Preview && !item.VerifiedLive))
                {
                    var readHit = new ExtensionSelection(option.Identity, item.RemoteId);
                    var ticket = Guid.Empty;
                    if (option.OwnerSearch && owner != Guid.Empty && ReaderProfileFor(readHit) != null)
                    {
                        ticket = Guid.NewGuid();
                        selections.Set(ticket, new ReaderSelection(owner, readHit, request, option.ApprovalScope!),
                            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
                    }
                    hits.Add(new(ticket, item.Title, item.RemoteId, isLinked, null, ReaderReview: ticket != Guid.Empty));
                    continue;
                }
                var id = Guid.NewGuid();
                if (selections.Count >= 2300) selections.Compact(0.25);
                var selection = result.SelectItem(item.RemoteId)!;
                var policy = discovery.Artwork;
                var cover = policy?.Provider(selection.Source) != null ? policy.Validate(selection, item.Metadata?.Cover) : null;
                var metadata = (discovery.BuiltIn || option.MetadataProvider) && item.Metadata != null ? item.Metadata with { Cover = cover }
                    : cover == null ? null : new SourceMetadata(null, null, null, null, cover);
                selections.Set(id, new RetainedHit(selection, item.Title, metadata), new MemoryCacheEntryOptions()
                    .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
                hits.Add(new(id, item.Title, item.RemoteId, isLinked,
                    metadata, option.ResultLanguages?.Contains(item.RemoteId) == true ? item.RemoteId : null, Reviewable: true, Reviewed: reviewed, ReaderReview: ReaderProfileFor(selection) != null));
            }
        }
        return new(result.Status.ToString(), result.Page?.HasNext == true, hits);
    }

    internal static Dictionary<string, ReviewedTarget?> BrowseLinks(Microsoft.Data.Sqlite.SqliteConnection db,
        BrowseOption option, Guid owner, IEnumerable<string> ids, Microsoft.Data.Sqlite.SqliteTransaction? tx = null)
    {
        var key = option.Identity;
        using var cmd = Command(db, tx, """
            SELECT l.remote_id, b.work_id, b.decision
            FROM extension_work_link l
            LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
            LEFT JOIN extension_stock_binding b
                ON b.package_name=l.package_name AND b.source_id=l.source_id AND b.remote_id=l.remote_id
                AND b.owner_id=$owner AND b.work_id=coalesce(r.work_id,l.work_id)
                AND b.language=$language AND b.installed_sha256=$revision AND b.linked_sha256=l.package_sha256
            WHERE l.package_name=$package AND l.source_id=$source AND l.signer=$signer
                AND l.remote_id IN (SELECT value FROM json_each($ids))
            """, ("$owner", owner.ToString("D")), ("$language", option.Language),
            ("$revision", key.PackageSha256), ("$package", key.Package), ("$source", key.SourceId),
            ("$signer", key.Signer), ("$ids", System.Text.Json.JsonSerializer.Serialize(ids)));
        using var reader = cmd.ExecuteReader();
        var links = new Dictionary<string, ReviewedTarget?>(StringComparer.Ordinal);
        while (reader.Read())
            links.Add(reader.GetString(0), owner == Guid.Empty || reader.IsDBNull(1)
                ? null : new(reader.GetString(1), reader.GetString(2)));
        return links;
    }

    private RetainedHit Selection(Guid id)
    {
        if (selections.Get(id) is not RetainedHit selected)
            throw new NativeExtensionFailure(409, "Selection expired. Search again.");
        RequireOption(selected.Selection.Source);
        return selected;
    }

    internal IReadOnlyList<WorkChoice> Review(ReviewRequest request)
    {
        var selection = Selection(request.Selection);
        string text = request.Query?.Trim() ?? "";
        if (text.Length > 256) throw new NativeExtensionFailure(400, "Library search is too long.");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        List<WorkChoice> matches = [];
        if (request.Automatic)
        {
            foreach (var match in LibraryStore.SourceLibraryMatches(db, tx, selection.Title))
            {
                using var find = Command(db, tx, """
                    SELECT work_id FROM catalog_work_alias a WHERE work_key=$id AND NOT EXISTS
                        (SELECT 1 FROM catalog_work_redirect WHERE previous_id=a.work_id)
                    """, ("$id", match.Id));
                if (find.ExecuteScalar() is string work && matches.All(item => item.WorkId != work))
                    matches.Add(new(work, match.Title, match.Preferred, match.Kind));
                if (matches.Count >= 30) return matches;
            }
        }
        using var command = Command(db, tx, """
            WITH titles(key,title) AS (
                SELECT id,title FROM series_metadata
                UNION ALL SELECT id,alternate_title FROM series_metadata WHERE alternate_title IS NOT NULL
                UNION ALL SELECT m.id,j.value FROM series_metadata m,json_each(m.alternate_titles) j WHERE j.type='text'
                UNION ALL
                SELECT DISTINCT lower(root_id)||'/'||series_key,series_title FROM library_file
                    WHERE series_key IS NOT NULL AND series_title IS NOT NULL
            )
            SELECT a.work_id, coalesce(min(m.title),min(t.title))
            FROM titles t JOIN catalog_work_alias a ON a.work_key=t.key
            LEFT JOIN series_metadata m ON m.id=t.key
            WHERE instr(lower(t.title),lower($text))>0 AND NOT EXISTS
                (SELECT 1 FROM catalog_work_redirect r WHERE r.previous_id=a.work_id)
            GROUP BY a.work_id ORDER BY min(t.title) COLLATE NOCASE,a.work_id LIMIT 30
            """, ("$text", text));
        using var reader = command.ExecuteReader();
        while (matches.Count < 30 && reader.Read())
            if (matches.All(item => item.WorkId != reader.GetString(0)))
                matches.Add(new(reader.GetString(0), reader.GetString(1)));
        return matches;
    }

    internal Task<string> LinkAsync(LinkRequest request, CancellationToken token) => MutateAsync(() =>
    {
        var selected = Selection(request.Selection).Selection;
        if (string.IsNullOrWhiteSpace(request.WorkId)) throw new NativeExtensionFailure(400, "Choose a series.");
        RequireOption(selected.Source, true);
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var target = Command(db, tx, """
            SELECT 1 FROM catalog_work_alias a WHERE a.work_id=$id AND (
                EXISTS (SELECT 1 FROM series_metadata WHERE id=a.work_key)
                OR EXISTS (SELECT 1 FROM library_file WHERE lower(root_id)||'/'||series_key=a.work_key))
            """, ("$id", request.WorkId));
        if (target.ExecuteScalar() == null) throw new NativeExtensionFailure(409, "Series unavailable.");
        var linked = ExtensionWorkLinks.Attach(tx, request.WorkId, selected);
        if (linked.Outcome is not (WorkLinkOutcome.Added or WorkLinkOutcome.AlreadyLinked) || linked.WorkId != request.WorkId)
            throw new NativeExtensionFailure(409, "Series or source changed, or this entry is already linked elsewhere.");
        tx.Commit();
        return Task.FromResult(linked.Outcome.ToString());
    }, token);
}
