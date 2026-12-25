using System.Threading.Channels;

namespace MangaOrganizer.Server;

internal sealed record MetadataRefreshLink(string Provider, string Id, string Title, MetadataArtwork? Artwork, bool Pending);
internal sealed record MetadataRefreshRow(string SeriesKey, string? Title, string Status, MetadataRefreshField[] Fields,
    MetadataRefreshLink[]? Links = null, string? Message = null, int FieldsUpdated = 0, int FieldsHeld = 0, int LinksUpdated = 0);
internal sealed record MetadataRefreshProgress(string Stage, int Processed, int Total);
internal sealed record MetadataRefreshStatus(Guid Id, string Mode, string State, int Total, LibraryMetadataSourceInfo[] Sources,
    MetadataRefreshRow[] Rows, LibraryMetadataSourceInfo[] MatchSources, string? Error = null, MetadataRefreshProgress? Progress = null);

internal sealed class LibraryMetadataRefresh(LibraryStore store, ProviderArtworkService artworkService, RankedMetadataCatalog catalog, IEnumerable<ILibraryMetadataSource> sources,
    ILogger<LibraryMetadataRefresh> logger) : BackgroundService
{
    private static readonly TimeSpan InitialReviewWindow = TimeSpan.FromMilliseconds(200);
    private sealed record Proposal(LinkedMetadata Original, Dictionary<string, MetadataSourceReading> Sources, Dictionary<string, ProviderLinkEdit> Links,
        Dictionary<string, MetadataArtworkProposal> Artwork);
    private sealed record MatchChange(string Key, string Provider, string? Id);
    private sealed record SaveChoice(string Key, Dictionary<string, string> Fields, bool Link);

    private sealed class Batch(Guid owner, Guid root, string mode, string[] keys, ILibraryMetadataSource[] selected,
        bool includeArtwork, bool unattended, string? lead, bool refreshProviders = false, bool publicationOnly = false, bool published = true)
    {
        public readonly bool PublicationOnly = publicationOnly;
        public readonly bool Published = published;
        public readonly Guid Id = Guid.NewGuid();
        public readonly Guid Owner = owner;
        public readonly Guid Root = root;
        public readonly string Mode = mode;
        public readonly string[] Keys = keys;
        public readonly ILibraryMetadataSource[] Sources = selected;
        public readonly bool IncludeArtwork = includeArtwork;
        public readonly bool Unattended = unattended;
        public readonly bool RefreshProviders = refreshProviders;
        public readonly string? Lead = lead;
        public readonly Dictionary<string, MetadataRefreshRow> Rows = [];
        public readonly Dictionary<string, Proposal> Proposals = [];
        public TaskCompletionSource? InitialReview;
        public SaveChoice[] Selections = [];
        public MatchChange? Match;
        public ILibraryMetadataSource? SourceToRefresh;
        public int Processed;
        public string? Error;
        public string State = "checking";
    }

    private readonly object gate = new();
    private readonly Dictionary<Guid, Batch> batches = [];
    private readonly Dictionary<string, ILibraryMetadataSource> registry = sources.ToDictionary(source => source.Info.Id);
    private readonly Channel<Batch> pending = Channel.CreateUnbounded<Batch>(new() { SingleReader = true });

    public LibraryMetadataSourceInfo[] Sources => registry.Values.Select(source => source.Info).ToArray();
    public bool ValidSources(string?[]? ids, string? lead)
    {
        if (ids is not { Length: > 0 } || ids.Length > registry.Count || ids.Distinct().Count() != ids.Length) return false;
        var configuration = store.ReadMetadataProviderConfiguration();
        return ids.All(id => id is not null && registry.ContainsKey(id) && IsAvailable(id, configuration)) &&
            (lead is null || ids.Contains("combined") && lead != "combined" && registry.ContainsKey(lead) &&
                MetadataProviderSettings.IsEnabled(configuration, lead));
    }

    private static bool IsAvailable(string source, MetadataProviderConfiguration configuration) =>
        source == "combined" || MetadataProviderSettings.IsEnabled(configuration, source);

    public MetadataRefreshStatus? Read(Guid owner, Guid root)
    {
        lock (gate)
            return batches.GetValueOrDefault(root) is { } batch && batch.Owner == owner ? Snapshot(batch) : null;
    }

    public async Task<MetadataRefreshStatus?> StartAsync(Guid owner, Guid root, string mode, string[] keys, string[] sourceIds,
        bool includeArtwork, bool unattended, string? lead, bool refreshProviders, bool waitForReview, CancellationToken requestAborted)
    {
        Batch batch;
        var initialReview = waitForReview && keys.Length == 1 && !includeArtwork && !unattended && !refreshProviders
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        lock (gate)
        {
            if (batches.GetValueOrDefault(root) is { State: "checking" or "applying" }) return null;
            batch = new Batch(owner, root, mode, keys, sourceIds.Select(id => registry[id]).ToArray(), includeArtwork, unattended, lead, refreshProviders)
                { InitialReview = initialReview };
            batches[root] = batch;
            pending.Writer.TryWrite(batch);
            if (initialReview is null) return Snapshot(batch);
        }

        // Ending the HTTP wait leaves the queued review running for status polling.
        try { await initialReview.Task.WaitAsync(InitialReviewWindow, requestAborted); }
        catch (TimeoutException) { }
        lock (gate) return Snapshot(batch);
    }

    public MetadataRefreshStatus? StartPublicationReview(Guid owner, Guid root, string key, bool published,
        LinkedMetadata original, Dictionary<string, MetadataSourceReading> readings)
    {
        lock (gate)
        {
            if (batches.GetValueOrDefault(root) is { State: "checking" or "applying" } or
                { State: "ready", PublicationOnly: false }) return null;
            var selected = readings.Keys.Select(id => registry.GetValueOrDefault(id)).OfType<ILibraryMetadataSource>().ToArray();
            if (selected.Length != readings.Count) return null;
            var batch = new Batch(owner, root, "all", [key], selected, false, false, null, publicationOnly: true, published: published);
            var proposal = new Proposal(original, readings, [], []);
            batch.Proposals.Add(key, proposal);
            batch.Rows.Add(key, Review(batch, key, proposal, null));
            batch.State = "ready";
            batches[root] = batch;
            return Snapshot(batch);
        }
    }

    public MetadataRefreshStatus? ChangeMatch(Guid owner, Guid root, Guid id, string key, string provider, string? externalId)
    {
        lock (gate)
        {
            if (FindReady(owner, root, id) is not { } batch || !batch.Proposals.ContainsKey(key) ||
                !MatchSources(batch).Any(source => source.Info.Id == provider) ||
                externalId is not null && catalog.Find(provider)?.IsValidId(externalId) != true) return null;
            batch.Error = null;
            batch.Match = new(key, provider, externalId);
            batch.State = "checking";
            batch.Processed = 0;
            pending.Writer.TryWrite(batch);
            return Snapshot(batch);
        }
    }

    public MetadataRefreshStatus? RefreshSource(Guid owner, Guid root, Guid id, string sourceId)
    {
        lock (gate)
        {
            if (FindReady(owner, root, id) is not { } batch || batch.PublicationOnly ||
                batch.Sources.FirstOrDefault(source => source.Info.Id == sourceId && source.Info.CanRefresh &&
                    (sourceId != "combined" || !CompareCombined(batch))) is not { } selected ||
                !IsAvailable(sourceId, store.ReadMetadataProviderConfiguration())) return null;
            batch.Error = null;
            batch.SourceToRefresh = selected;
            batch.State = "checking";
            batch.Processed = 0;
            pending.Writer.TryWrite(batch);
            return Snapshot(batch);
        }
    }

    public MetadataRefreshStatus? Apply(Guid owner, Guid root, Guid id, MetadataRefreshSelection[] requested)
    {
        lock (gate)
        {
            if (FindReady(owner, root, id) is not { } batch || requested.Length > batch.Proposals.Count) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var selections = new List<SaveChoice>(requested.Length);
            foreach (var item in requested)
            {
                if (item?.SeriesKey is not { } key || !seen.Add(key) || !batch.Proposals.ContainsKey(key) ||
                    !batch.Rows.TryGetValue(key, out var row) || item.Fields is null || item.Fields.Count > row.Fields.Length ||
                    item.Link && batch.Proposals[key].Links.Count == 0) return null;
                foreach (var (field, source) in item.Fields)
                    if (source is null || !item.Link && batch.Proposals[key].Links.Count > 0 &&
                        (batch.Proposals[key].Links.ContainsKey(source) || source == "combined") ||
                        !row.Fields.Any(candidate => candidate.Key == field && candidate.Candidates.ContainsKey(source))) return null;
                if (item.Fields.Count != 0 || item.Link) selections.Add(new(key, item.Fields, item.Link));
            }
            if (selections.Count == 0) return null;
            batch.Error = null;
            batch.Selections = selections.ToArray();
            batch.State = "applying";
            batch.Processed = 0;
            pending.Writer.TryWrite(batch);
            return Snapshot(batch);
        }
    }

    private Batch? FindReady(Guid owner, Guid root, Guid id) => batches.GetValueOrDefault(root) is { State: "ready" } batch &&
        batch.Owner == owner && batch.Id == id ? batch : null;

    private static bool CompareCombined(Batch batch) =>
        batch.Sources.Length > 1 && batch.Sources.Any(source => source.Info.Id == "combined");

    private IEnumerable<ILibraryMetadataSource> MatchSources(Batch batch)
    {
        if (batch.PublicationOnly) return [];
        var configuration = store.ReadMetadataProviderConfiguration();
        return (batch.Sources.Length == 1 && batch.Sources[0].Info.Id == "combined" ? registry.Values.AsEnumerable() : batch.Sources)
            .Where(source => source.Info.CanLink && IsAvailable(source.Info.Id, configuration));
    }

    private MetadataRefreshStatus Snapshot(Batch batch)
    {
        var progress = batch.State switch
        {
            "checking" when batch.Match is not null => new MetadataRefreshProgress("match", 0, 1),
            "checking" when batch.SourceToRefresh is not null => new("source", batch.Processed, batch.Proposals.Count),
            "checking" => new("scan", batch.Rows.Count, batch.Keys.Length),
            "applying" => new("apply", batch.Processed, batch.Selections.Length),
            _ => null,
        };
        return new(batch.Id, batch.Mode, batch.State, batch.Keys.Length, batch.Sources.Select(source => (batch.PublicationOnly || source.Info.Id == "combined" && CompareCombined(batch))
                ? source.Info with { CanRefresh = false } : source.Info).ToArray(),
            progress is null ? batch.Rows.Values.ToArray() : [], MatchSources(batch).Select(source => source.Info).ToArray(), batch.Error, progress);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var batch in pending.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                if (batch.Match is { } change) await RefreshMatch(batch, change, stoppingToken);
                else if (batch.SourceToRefresh is { } source) await RefreshColumn(batch, source, stoppingToken);
                else if (batch.State == "checking") await Check(batch, stoppingToken);
                else await Save(batch, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(error, "Could not finish a library metadata refresh for {Root}", batch.Root);
                lock (gate)
                {
                    batch.State = "failed";
                    batch.Proposals.Clear();
                }
            }
            finally
            {
                batch.InitialReview?.TrySetResult();
                batch.InitialReview = null;
            }
        }
    }

    private async Task Check(Batch batch, CancellationToken cancellationToken)
    {
        var configuration = store.ReadMetadataProviderConfiguration();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var useArchives = batch.Sources.Any(source => source is IEmbeddedMetadataProvider or CombinedLibraryMetadata);
        foreach (var key in batch.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (title, original) = store.ReadLibraryMetadata(batch.Root, key, useArchives, batch.IncludeArtwork);
            var row = new MetadataRefreshRow(key, title, "skipped", []);
            if (original is null) row = row with { Message = "This series is no longer in the Library." };
            else if (!seen.Add(original.Id)) row = row with { Message = "This series shares metadata with another selected entry." };
            else
            {
                var readings = new Dictionary<string, MetadataSourceReading>();
                var errors = new List<string>();
                foreach (var source in batch.Sources)
                {
                    if (source.Info.Id == "combined" && CompareCombined(batch)) continue;
                    try
                    {
                        if (await ReadSource(source, original, configuration, cancellationToken, refresh: batch.RefreshProviders, lead: batch.Lead,
                            priority: Priority(batch)) is { } reading) readings[source.Info.Id] = reading;
                    }
                    catch (MetadataLookupException error) { errors.Add(error.Message); }
                }
                ComposeSelectedSources(batch, readings, configuration);
                var artwork = await CompareArtwork(original, readings, cancellationToken, priority: Priority(batch));
                errors.AddRange(artwork.Errors);
                var proposal = new Proposal(original, readings, [], artwork.Candidates);
                row = Review(batch, key, proposal, errors.Count > 0 ? string.Join(" ", errors) : null);
                lock (gate) batch.Proposals.Add(key, proposal);
            }
            lock (gate) batch.Rows.Add(key, row);
        }
        lock (gate)
        {
            if (!batch.Unattended)
            {
                batch.State = "ready";
                return;
            }

            batch.Selections = batch.Rows.Values.Select(row => new SaveChoice(row.SeriesKey,
                row.Fields.Where(field => field.Recommended != "current").ToDictionary(field => field.Key, field => field.Recommended),
                Link: false)).Where(selection => selection.Fields.Count > 0).ToArray();
            batch.State = "applying";
            batch.Processed = 0;
        }
        await Save(batch, cancellationToken);
    }

    private async ValueTask<MetadataSourceReading?> ReadSource(ILibraryMetadataSource source, LinkedMetadata original,
        MetadataProviderConfiguration configuration, CancellationToken cancellationToken, bool refresh = false, string? lead = null,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive, bool cachedOnly = false)
    {
        if (!IsAvailable(source.Info.Id, configuration)) return null;
        ValueTask<MetadataSourceReading?> Read(CancellationToken token) => source is CombinedLibraryMetadata combined
            ? combined.ReadWithLead(original, configuration, lead, token, refresh, priority, cachedOnly)
            : source.Read(original, configuration, token, refresh, priority);
        try
        {
            return await ProviderRequestTimeouts.RunAsync(source.Info.Id, ProviderRequestTimeouts.OperationBudget(priority),
                "overall-timeout", cancellationToken, token => Read(token).AsTask());
        }
        catch (MetadataLookupException error) when (ProviderRequestTimeouts.MayWaitForCooldown(priority) && error.RetryAt is { } resume)
        {
            // Only cooperative bulk work waits for Retry-After. A manual
            // review returns the failure immediately; background work defers.
            // The timer can finish just before the scheduler's wall-clock deadline.
            while (resume - DateTimeOffset.UtcNow is { Ticks: > 0 } delay)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), cancellationToken);
            return await Read(cancellationToken);
        }
    }

    private async Task RefreshMatch(Batch batch, MatchChange match, CancellationToken cancellationToken)
    {
        try
        {
            var configuration = store.ReadMetadataProviderConfiguration();
            var previous = batch.Proposals[match.Key];
            var originalId = previous.Original.ProviderLinks?.FirstOrDefault(link => link.Provider == match.Provider)?.Id;
            if (match.Id is { } chosen && store.IsProviderLinkOwnedByAnotherWork(previous.Original.Id, new(match.Provider, chosen)))
                throw new MetadataLookupException("That provider listing is already linked to a different Library series.");
            var proposal = previous with { Links = new(previous.Links), Sources = new(previous.Sources) };
            var changed = match.Id is { } id && id != originalId;
            if (changed) proposal.Links[match.Provider] = new(match.Provider, originalId, match.Id);
            else proposal.Links.Remove(match.Provider);
            var reviewed = await ReadProposalSource(batch, proposal, registry[match.Provider], configuration, cancellationToken, refresh: changed);
            if (changed && !reviewed)
                throw new MetadataLookupException("The selected listing did not return metadata.");
            if (batch.Sources.Length == 1 && batch.Sources[0].Info.Id == "combined")
                await ReadProposalSource(batch, proposal, registry["combined"], configuration, cancellationToken, cachedOnly: true);
            await PublishProposal(batch, match.Key, proposal, configuration, cancellationToken, priority: ProviderRequestPriority.Interactive);
        }
        catch (MetadataLookupException error)
        {
            lock (gate) batch.Error = error.Message;
        }
        finally
        {
            lock (gate)
            {
                batch.Match = null;
                batch.State = "ready";
            }
        }
    }

    private async Task RefreshColumn(Batch batch, ILibraryMetadataSource source, CancellationToken cancellationToken)
    {
        var configuration = store.ReadMetadataProviderConfiguration();
        var failures = 0;
        foreach (var key in batch.Proposals.Keys.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await RefreshProposal(batch, key, batch.Proposals[key], source, configuration, cancellationToken, refresh: true);
            }
            catch (MetadataLookupException)
            {
                failures++;
            }
            lock (gate) batch.Processed++;
        }
        lock (gate)
        {
            batch.SourceToRefresh = null;
            batch.State = "ready";
            if (failures > 0) batch.Error = $"Could not refresh {source.Info.Label} for {failures} series. The previous results are still shown for those series.";
        }
    }

    private static ProviderRequestPriority Priority(Batch batch) =>
        batch.Unattended || batch.Keys.Length > 1 ? ProviderRequestPriority.Batch : ProviderRequestPriority.Interactive;

    private async Task RefreshProposal(Batch batch, string key, Proposal proposal, ILibraryMetadataSource source,
        MetadataProviderConfiguration configuration, CancellationToken cancellationToken, bool refresh = false)
    {
        proposal = proposal with { Sources = new(proposal.Sources) };
        await ReadProposalSource(batch, proposal, source, configuration, cancellationToken, refresh,
            Priority(batch));
        if (refresh && proposal.Sources.GetValueOrDefault(source.Info.Id)?.Cover is { } cover)
        {
            await artworkService.DownloadCover(cover.Large, cover.Thumbnail, cancellationToken, cover.Intermediate, cover.Provider, refresh: true, priority: Priority(batch));
            await artworkService.DownloadCover(null, cover.Thumbnail, cancellationToken, null, cover.Provider, priority: Priority(batch));
        }
        await PublishProposal(batch, key, proposal, configuration, cancellationToken, refresh);
    }

    private async Task<bool> ReadProposalSource(Batch batch, Proposal proposal, ILibraryMetadataSource source,
        MetadataProviderConfiguration configuration, CancellationToken cancellationToken, bool refresh = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive, bool cachedOnly = false)
    {
        var work = proposal.Original;
        if (proposal.Links.Count > 0)
            work = work with { ProviderLinks = (work.ProviderLinks ?? []).Where(item => !proposal.Links.ContainsKey(item.Provider))
                .Concat(proposal.Links.Values.Select(link => new ProviderIdentity(link.Provider, link.Id!))).ToArray() };
        var reading = await ReadSource(source, work, configuration, cancellationToken, refresh, batch.Lead, priority, cachedOnly);
        if (reading is null) proposal.Sources.Remove(source.Info.Id);
        else proposal.Sources[source.Info.Id] = reading;
        return reading is not null;
    }

    private async Task PublishProposal(Batch batch, string key, Proposal proposal, MetadataProviderConfiguration configuration,
        CancellationToken cancellationToken, bool refreshed = false,
        ProviderRequestPriority? priority = null)
    {
        ComposeSelectedSources(batch, proposal.Sources, configuration);
        var comparable = proposal.Sources.Where(item => batch.Sources.Any(source => source.Info.Id == item.Key)).ToDictionary();
        var (artwork, errors) = await CompareArtwork(proposal.Original, comparable, cancellationToken, refreshed, priority ?? Priority(batch));
        proposal = proposal with { Artwork = artwork };
        lock (gate)
        {
            batch.Proposals[key] = proposal;
            batch.Rows[key] = Review(batch, key, proposal, errors.Length == 0 ? null : string.Join(" ", errors));
        }
    }

    private static void ComposeSelectedSources(Batch batch, Dictionary<string, MetadataSourceReading> readings,
        MetadataProviderConfiguration configuration)
    {
        if (!CompareCombined(batch)) return;
        readings.Remove("combined");
        var ordered = configuration.Providers.Where(source => source.AllowsManual)
            .OrderByDescending(source => source.Id == batch.Lead)
            .Select(source => readings.GetValueOrDefault(source.Id)).OfType<MetadataSourceReading>().ToArray();
        if (ordered.Length > 0)
            readings["combined"] = CombinedLibraryMetadata.Compose(ordered, configuration.CombineLists, configuration.PreferredTitles);
    }

    private async Task<(Dictionary<string, MetadataArtworkProposal> Candidates, string[] Errors)> CompareArtwork(
        LinkedMetadata original, IReadOnlyDictionary<string, MetadataSourceReading> sources, CancellationToken cancellationToken, bool refreshed = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var candidates = new Dictionary<string, MetadataArtworkProposal>();
        if (original.Cover is not { } current) return (candidates, []);
        var reviewed = new Dictionary<ReviewedProviderCover, CachedProviderArtwork?>();
        var errors = new List<string>();
        foreach (var (source, reading) in sources)
        {
            if (reading.Cover is not { } cover) continue;
            if (!reviewed.TryGetValue(cover, out var artwork))
            {
                try
                {
                    artwork = await ReadArtwork(original.Id, cover, cancellationToken, refreshed, priority);
                    if (artwork is null) errors.Add($"Could not compare the {cover.Label} cover.");
                }
                catch (MetadataLookupException error)
                {
                    artwork = null;
                    errors.Add($"{cover.Label} artwork: {error.Message}");
                }
                reviewed.Add(cover, artwork);
            }
            if (artwork is null || current.Matches(artwork.SourceSha256, artwork.Fingerprint)) continue;
            if (current.Image is null && ProviderArtworkUrls.Validate(cover.Provider, current.ProviderUrl) is { } savedUrl)
            {
                var details = original.Metadata.ProviderDetails;
                if (savedUrl == cover.Thumbnail && details?.CoverLargeUrl == cover.Large &&
                    details?.CoverIntermediateUrl == cover.Intermediate) continue;
                var saved = await artworkService.DownloadCoverDetailed(details?.CoverLargeUrl, savedUrl, cancellationToken,
                    details?.CoverIntermediateUrl, cover.Provider, priority: priority);
                if (saved.Failure is { } failure) errors.Add($"{cover.Label} artwork: {failure.Message}");
                if (saved.Image?.ETag == artwork.Fingerprint.Sha256) continue;
            }
            candidates.Add(source, new(cover, artwork.Fingerprint));
        }
        return (candidates, errors.ToArray());
    }

    private async Task<CachedProviderArtwork?> ReadArtwork(string work, ReviewedProviderCover cover, CancellationToken cancellationToken, bool refreshed, ProviderRequestPriority priority)
    {
        var identity = new ProviderIdentity(cover.Provider, cover.Id);
        var observed = cover.Origin.ObservedAt;
        if (!refreshed && observed is { } fetchedAt && store.ReadCachedProviderArtwork(work, identity, fetchedAt) is { } cached) return cached;
        var download = await artworkService.DownloadCoverDetailed(cover.Large, cover.Thumbnail, cancellationToken, cover.Intermediate, cover.Provider, priority: priority);
        if (download.Failure is { } failure) throw failure;
        var image = download.Image;
        if (image is null || CoverCache.Fingerprint(image.Encoded, image.ETag) is not { } fingerprint) return null;
        var result = new CachedProviderArtwork(Convert.ToHexStringLower(image.SourceSha256), fingerprint);
        if (observed is { } time) store.CacheProviderArtwork(work, identity, time, result);
        return result;
    }

    private static MetadataRefreshRow Review(Batch batch, string key, Proposal proposal, string? message)
    {
        var original = proposal.Original;
        var coverKey = original.Cover?.LocalKey ?? key;
        var coverUrl = $"/api/library/roots/{batch.Root}/series/{coverKey}/cover";
        var comparable = batch.Sources.Select(source => proposal.Sources.GetValueOrDefault(source.Info.Id)).OfType<MetadataSourceReading>().ToArray();
        var fields = MetadataRefreshPlan.Compare(original, comparable, batch.Mode == "missing", coverUrl, proposal.Artwork, batch.PublicationOnly);
        if (batch.PublicationOnly) fields = fields.Select(field => field with { Recommended = "current" }).ToArray();
        var active = (original.ProviderLinks ?? []).Where(link => !proposal.Links.ContainsKey(link.Provider))
            .Select(link => (Link: link, Pending: false));
        var pending = proposal.Links.Values.Select(link => (Link: new ProviderIdentity(link.Provider, link.Id!), Pending: true));
        var links = active.Concat(pending).Select(item =>
        {
            var provider = item.Link.Provider;
            var reading = proposal.Sources.GetValueOrDefault(provider);
            var cover = reading?.Cover;
            return new MetadataRefreshLink(provider, item.Link.Id, reading?.Metadata.Title ?? original.Metadata.Title,
                cover?.Provider == provider ? new(cover.Thumbnail, cover.Large) : null, item.Pending);
        }).ToArray();
        var status = fields.Length > 0 || proposal.Links.Count > 0 ? "ready" : message is not null ? "failed" :
            proposal.Sources.Count == 0 ? "skipped" : "unchanged";
        if (message is null && status == "skipped") message = "The selected sources supplied no metadata for this series.";
        return new(key, original.Metadata.Title, status, fields, links, message);
    }

    private async Task Save(Batch batch, CancellationToken cancellationToken)
    {
        foreach (var selection in batch.Selections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var proposal = batch.Proposals[selection.Key];
            var choices = selection.Fields.ToDictionary(item => item.Key, item => proposal.Sources[item.Value]);
            var updated = MetadataRefreshPlan.Apply(proposal.Original.Metadata, choices);
            ProviderLinkEdit[] links = selection.Link ? proposal.Links.Values.ToArray() : [];
            var applied = false;
            string? message = null;
            try
            {
                var origins = choices.Select(choice => choice.Value.Metadata.FieldOrigins?.GetValueOrDefault(choice.Key) ?? choice.Value.Origin);
                origins = origins.Concat(links.Select(link => new MetadataFieldOrigin(link.Provider)));
                if (!MetadataProviderSettings.AllowsSources(store.ReadMetadataProviderPreferences(), origins))
                    throw new MetadataLookupException("A selected provider is disabled. Run the update again with active sources.");
                SeriesCoverPicture? artwork = null;
                if (selection.Fields.TryGetValue("cover", out var artworkSource))
                {
                    var approved = proposal.Artwork[artworkSource];
                    var cover = approved.Cover;
                    var download = await artworkService.DownloadCoverDetailed(cover.Large, cover.Thumbnail, cancellationToken, cover.Intermediate, cover.Provider, refresh: true, priority: Priority(batch));
                    if (download.Failure is { } failure) throw failure;
                    var image = download.Image;
                    if (image is null) throw new MetadataLookupException("Could not save the selected cover. Try again.");
                    if (image.ETag != approved.Fingerprint.Sha256)
                        throw new MetadataLookupException("The provider cover changed after the scan. Run the update again to review it.");
                    artwork = new(image.Encoded, null, cover.Label + " cover", image.SourceSha256, ETag: image.ETag);
                }
                var embeddedEvidence = choices.SelectMany(choice =>
                {
                    var origin = choice.Value.Metadata.FieldOrigins?.GetValueOrDefault(choice.Key) ?? choice.Value.Origin;
                    var ids = (origin.Sources ?? []).Select(link => link.Source)
                        .Concat((origin.Items ?? []).SelectMany(item => item.Sources.Select(link => link.Source)))
                        .Append(origin.Source).Append(choice.Value.Origin.Source)
                        .Where(MetadataProviderCapabilities.IsEmbedded).Distinct();
                    return ids.Select(id => (Id: id, Reviewed: choice.Value.Origin.Source == id
                        ? choice.Value : choice.Value.EmbeddedReadings.FirstOrDefault(reading => reading.Origin.Source == id)
                            ?? proposal.Sources.GetValueOrDefault(id)));
                }).ToArray();
                foreach (var group in embeddedEvidence.GroupBy(item => item.Id))
                {
                    if (registry.GetValueOrDefault(group.Key) is not IEmbeddedMetadataProvider source ||
                        !MetadataProviderSettings.IsEnabled(store, group.Key) || group.Any(item => item.Reviewed is null))
                        throw new MetadataLookupException("Embedded metadata needs a new preview.");
                    var current = await source.ReadArchivesAsync(proposal.Original.Archives, cancellationToken, Priority(batch));
                    if (current is null || group.Any(item => !MetadataRefreshPlan.SameReading(item.Reviewed!.Metadata, current.Metadata)))
                        throw new MetadataLookupException($"The {source.Info.Label} values changed. Prepare a new preview.");
                }
                applied = batch.PublicationOnly
                    ? store.SaveProviderReleaseProgress(batch.Root, selection.Key, batch.Published, proposal.Original, choices)
                    : store.ApplyMetadataRefresh(batch.Root, selection.Key, proposal.Original, updated,
                        choices.ContainsKey("tags"), artwork, embeddedEvidence.Length > 0, links);
                if (!applied) message = "The saved metadata, cover, files, or series association changed. Prepare a new preview.";
            }
            catch (MetadataLookupException error) { message = error.Message; }
            catch (Microsoft.Data.Sqlite.SqliteException error)
            {
                logger.LogWarning(error, "Could not update library metadata for {Series}", selection.Key);
                message = "The metadata could not be saved. Try again.";
            }
            lock (gate)
            {
                var row = batch.Rows[selection.Key];
                batch.Rows[selection.Key] = row with
                {
                    Status = applied ? "updated" : "failed",
                    Message = message ?? row.Message,
                    FieldsUpdated = applied ? choices.Count : 0,
                    LinksUpdated = applied ? links.Length : 0,
                    FieldsHeld = row.Fields.Count(field => field.NeedsReview && !choices.ContainsKey(field.Key)),
                    Fields = [],
                    Links = null,
                };
                batch.Processed++;
            }
        }
        lock (gate)
        {
            foreach (var row in batch.Rows.Values.Where(row => row.Status == "ready").ToArray())
                batch.Rows[row.SeriesKey] = row with
                {
                    Status = "unchanged", FieldsHeld = row.Fields.Count(field => field.NeedsReview), Fields = [], Links = null,
                };
            batch.Proposals.Clear();
            batch.Selections = [];
            batch.State = "complete";
        }
    }
}
