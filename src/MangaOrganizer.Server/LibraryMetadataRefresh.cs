using System.Threading.Channels;

namespace MangaOrganizer.Server;

internal sealed record MetadataRefreshLink(int ProviderId, string Title, MetadataArtwork? Artwork, bool Pending);
internal sealed record MetadataRefreshRow(string SeriesKey, string? Title, string Status, MetadataRefreshField[] Fields,
    MetadataRefreshLink? Link = null, string? Message = null, int FieldsUpdated = 0, int FieldsHeld = 0, bool LinkUpdated = false);
internal sealed record MetadataRefreshProgress(string Stage, int Processed, int Total);
internal sealed record MetadataRefreshStatus(Guid Id, string Mode, string State, int Total, LibraryMetadataSourceInfo[] Sources,
    MetadataRefreshRow[] Rows, string? Error = null, MetadataRefreshProgress? Progress = null);

internal sealed class LibraryMetadataRefresh(LibraryStore store, MetadataAgent agent, IEnumerable<ILibraryMetadataSource> sources,
    ILogger<LibraryMetadataRefresh> logger) : BackgroundService
{
    private sealed record Proposal(LinkedMetadata Original, Dictionary<string, MetadataSourceReading> Sources, int? AniListId,
        EncodedCoverFingerprint? Artwork);
    private sealed record MatchChange(string Key, int? ProviderId);
    private sealed record SaveChoice(string Key, Dictionary<string, string> Fields, bool Link);

    private sealed class Batch(Guid owner, Guid root, string mode, string[] keys, ILibraryMetadataSource[] selected,
        bool includeArtwork, bool unattended, string? lead)
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly Guid Owner = owner;
        public readonly Guid Root = root;
        public readonly string Mode = mode;
        public readonly string[] Keys = keys;
        public readonly ILibraryMetadataSource[] Sources = selected;
        public readonly bool IncludeArtwork = includeArtwork;
        public readonly bool Unattended = unattended;
        public readonly string? Lead = lead;
        public readonly Dictionary<string, MetadataRefreshRow> Rows = [];
        public readonly Dictionary<string, Proposal> Proposals = [];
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
    public bool ValidSources(string?[]? ids, string? lead) => ids is { Length: > 0 } && ids.Length <= registry.Count &&
        ids.Distinct().Count() == ids.Length && ids.All(id => id is not null && registry.ContainsKey(id) && IsAvailable(id)) &&
        (lead is null || ids.Contains("combined") && lead != "combined" && registry.ContainsKey(lead) &&
            MetadataProviderSettings.IsEnabled(store, lead));

    private bool IsAvailable(string source) => source == "combined" || MetadataProviderSettings.IsEnabled(store, source);

    public MetadataRefreshStatus? Read(Guid owner, Guid root)
    {
        lock (gate)
            return batches.GetValueOrDefault(root) is { } batch && batch.Owner == owner ? Snapshot(batch) : null;
    }

    public MetadataRefreshStatus? Start(Guid owner, Guid root, string mode, string[] keys, string[] sourceIds,
        bool includeArtwork, bool unattended, string? lead)
    {
        lock (gate)
        {
            if (batches.GetValueOrDefault(root) is { State: "checking" or "applying" }) return null;
            var batch = new Batch(owner, root, mode, keys, sourceIds.Select(id => registry[id]).ToArray(), includeArtwork, unattended, lead);
            batches[root] = batch;
            pending.Writer.TryWrite(batch);
            return Snapshot(batch);
        }
    }

    public MetadataRefreshStatus? ChangeMatch(Guid owner, Guid root, Guid id, string key, int? providerId)
    {
        lock (gate)
        {
            if (FindReady(owner, root, id) is not { } batch || !batch.Proposals.ContainsKey(key) || !IsAvailable("anilist") ||
                !batch.Sources.Any(source => source.Info.CanLink && source.Info.Id == "anilist")) return null;
            batch.Error = null;
            batch.Match = new(key, providerId);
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
            if (FindReady(owner, root, id) is not { } batch || !IsAvailable(sourceId) ||
                batch.Sources.FirstOrDefault(source => source.Info.Id == sourceId && source.Info.CanRefresh &&
                    (sourceId != "combined" || !CompareCombined(batch))) is not { } selected) return null;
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
                    item.Link && row.Link is not { Pending: true }) return null;
                foreach (var (field, source) in item.Fields)
                    if (source is null || row.Link is { Pending: true } && source is ("anilist" or "combined") && !item.Link ||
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

    private static MetadataRefreshStatus Snapshot(Batch batch)
    {
        var progress = batch.State switch
        {
            "checking" when batch.Match is not null => new MetadataRefreshProgress("match", 0, 1),
            "checking" when batch.SourceToRefresh is not null => new("source", batch.Processed, batch.Proposals.Count),
            "checking" => new("scan", batch.Rows.Count, batch.Keys.Length),
            "applying" => new("apply", batch.Processed, batch.Selections.Length),
            _ => null,
        };
        return new(batch.Id, batch.Mode, batch.State, batch.Keys.Length, batch.Sources.Select(source => source.Info.Id == "combined" && CompareCombined(batch)
                ? source.Info with { CanRefresh = false } : source.Info).ToArray(),
            progress is null ? batch.Rows.Values.ToArray() : [], batch.Error, progress);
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
        }
    }

    private async Task Check(Batch batch, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var useArchives = batch.Sources.Any(source => source.Info.Id is "comicinfo" or "combined");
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
                        if (await ReadSource(source, original, null, cancellationToken, lead: batch.Lead) is { } reading) readings[source.Info.Id] = reading;
                    }
                    catch (MetadataLookupException error) { errors.Add(error.Message); }
                }
                ComposeSelectedSources(batch, readings);
                var (artwork, artworkError) = await CompareArtwork(original, readings.GetValueOrDefault("anilist"), cancellationToken);
                if (artworkError is not null) errors.Add(artworkError);
                var proposal = new Proposal(original, readings, null, artwork);
                row = Review(batch, key, proposal, errors.Count > 0 ? string.Join(" ", errors) : null);
                lock (gate) batch.Proposals.Add(key, proposal);
            }
            lock (gate) batch.Rows.Add(key, row);
        }
        var canLink = batch.Sources.Any(source => source.Info.CanLink);
        var needsReview = batch.Rows.Values.Any(row => row.Fields.Any(field => field.NeedsReview) ||
            canLink && row.Link is null && batch.Proposals.ContainsKey(row.SeriesKey) ||
            row.Status == "ready" && row.Message is not null);
        lock (gate)
        {
            if (!batch.Unattended && needsReview)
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

    private async ValueTask<MetadataSourceReading?> ReadSource(ILibraryMetadataSource source, LinkedMetadata original, int? id,
        CancellationToken cancellationToken, bool refresh = false, string? lead = null)
    {
        ValueTask<MetadataSourceReading?> Read() => !IsAvailable(source.Info.Id) ? ValueTask.FromResult<MetadataSourceReading?>(null) :
            source is CombinedLibraryMetadata combined ? combined.ReadWithLead(original, lead, cancellationToken) :
                source.Read(original, id, cancellationToken, refresh);
        try { return await Read(); }
        catch (MetadataLookupException error) when (error.RetryAt is { } resume)
        {
            var delay = resume - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
            return await Read();
        }
    }

    private async Task RefreshMatch(Batch batch, MatchChange match, CancellationToken cancellationToken)
    {
        try
        {
            var proposal = batch.Proposals[match.Key];
            var id = match.ProviderId ?? proposal.Original.Metadata.ProviderId;
            if (id is { } chosen && store.ReadLinkedProviderMetadata(chosen) is not null &&
                chosen != proposal.Original.Metadata.ProviderId)
                throw new MetadataLookupException("That AniList listing is already linked to a different Library series.");
            proposal = proposal with { AniListId = id != proposal.Original.Metadata.ProviderId ? id : null };
            await RefreshProposal(batch, match.Key, proposal, registry["anilist"], cancellationToken);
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
        var failures = 0;
        foreach (var key in batch.Proposals.Keys.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await RefreshProposal(batch, key, batch.Proposals[key], source, cancellationToken, refresh: true);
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

    private async Task RefreshProposal(Batch batch, string key, Proposal proposal, ILibraryMetadataSource source,
        CancellationToken cancellationToken, bool refresh = false)
    {
        var id = source.Info.Id == "anilist" ? proposal.AniListId : null;
        var reading = await ReadSource(source, proposal.Original, id, cancellationToken, refresh, batch.Lead);
        var readings = new Dictionary<string, MetadataSourceReading>(proposal.Sources);
        if (reading is null) readings.Remove(source.Info.Id);
        else readings[source.Info.Id] = reading;
        ComposeSelectedSources(batch, readings);
        var (artwork, artworkError) = source.Info.Id == "anilist"
            ? await CompareArtwork(proposal.Original, reading, cancellationToken) : (proposal.Artwork, null);
        proposal = proposal with { Sources = readings, Artwork = artwork };
        lock (gate)
        {
            batch.Proposals[key] = proposal;
            batch.Rows[key] = Review(batch, key, proposal, artworkError);
        }
    }

    private void ComposeSelectedSources(Batch batch, Dictionary<string, MetadataSourceReading> readings)
    {
        if (!CompareCombined(batch)) return;
        readings.Remove("combined");
        var configuration = store.ReadMetadataProviderConfiguration();
        var ordered = configuration.Providers.Where(source => source.AllowsManual)
            .OrderByDescending(source => source.Id == batch.Lead)
            .Select(source => readings.GetValueOrDefault(source.Id)).OfType<MetadataSourceReading>().ToArray();
        if (ordered.Length > 0)
            readings["combined"] = new(MetadataRefreshPlan.Compose(ordered, configuration.CombineLists), new("combined"));
    }

    private async Task<(EncodedCoverFingerprint? Artwork, string? Error)> CompareArtwork(LinkedMetadata original,
        MetadataSourceReading? provider, CancellationToken cancellationToken)
    {
        if (original.Cover is not { } current || provider?.Metadata is not { ProviderId: { } providerId, ProviderDetails: { } details } ||
            provider.Origin.ObservedAt is not { } fetchedAt ||
            MetadataAgent.CoverUrl(details.CoverUrl) is not { } thumbnail) return (null, null);

        var candidate = store.ReadCachedAniListArtwork(original.Id, providerId, fetchedAt);
        if (candidate is null)
        {
            var downloaded = await agent.DownloadCover(details.CoverLargeUrl, thumbnail, cancellationToken, details.CoverIntermediateUrl);
            if (downloaded is null || CoverCache.Fingerprint(downloaded.Encoded) is not { } fingerprint)
                return (null, "Could not compare the AniList cover.");
            candidate = new(Convert.ToHexStringLower(downloaded.SourceSha256), fingerprint);
            store.CacheAniListArtwork(original.Id, providerId, fetchedAt, candidate);
        }
        var proposed = candidate.Fingerprint;
        if (current.Matches(candidate.SourceSha256, proposed)) return (null, null);
        if (current.Image is null && current.ProviderUrl is { } providerUrl)
        {
            var savedLarge = original.Metadata.ProviderDetails?.CoverLargeUrl;
            var savedIntermediate = original.Metadata.ProviderDetails?.CoverIntermediateUrl;
            if (thumbnail == providerUrl && details.CoverLargeUrl == savedLarge && details.CoverIntermediateUrl == savedIntermediate) return (null, null);
            var saved = CoverCache.Fingerprint((await agent.DownloadCover(savedLarge, providerUrl, cancellationToken, savedIntermediate))?.Encoded);
            if (saved?.Sha256 == proposed.Sha256) return (null, null);
        }
        return (proposed, null);
    }

    private static MetadataRefreshRow Review(Batch batch, string key, Proposal proposal, string? message)
    {
        var original = proposal.Original;
        var coverKey = original.Cover?.LocalKey ?? key;
        var coverUrl = $"/api/library/roots/{batch.Root}/series/{coverKey}/cover";
        var fields = MetadataRefreshPlan.Compare(original, proposal.Sources.Values.ToArray(), batch.Mode == "missing", coverUrl, proposal.Artwork);
        var aniList = proposal.Sources.GetValueOrDefault("anilist")?.Metadata;
        MetadataRefreshLink? link = null;
        if (batch.Sources.Any(source => source.Info.Id == "anilist") && (aniList?.ProviderId ?? original.Metadata.ProviderId) is { } id)
        {
            var details = (aniList ?? original.Metadata).ProviderDetails;
            link = new(id, aniList?.Title ?? original.Metadata.Title,
                MetadataAgent.CoverUrl(details?.CoverUrl) is { } url ? new(url, MetadataAgent.CoverUrl(details?.CoverLargeUrl)) : null,
                proposal.AniListId is not null);
        }
        var status = fields.Length > 0 || link is { Pending: true } ? "ready" : message is not null ? "failed" :
            proposal.Sources.Count == 0 ? "skipped" : "unchanged";
        if (message is null && status == "skipped") message = "The selected sources supplied no metadata for this series.";
        return new(key, original.Metadata.Title, status, fields, link, message);
    }

    private async Task Save(Batch batch, CancellationToken cancellationToken)
    {
        foreach (var selection in batch.Selections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var proposal = batch.Proposals[selection.Key];
            var choices = selection.Fields.ToDictionary(item => item.Key, item => proposal.Sources[item.Value]);
            var updated = MetadataRefreshPlan.Apply(proposal.Original.Metadata, choices);
            if (selection.Link) updated = updated with { ProviderId = proposal.AniListId };
            var applied = false;
            string? message = null;
            try
            {
                var origins = choices.Select(choice => choice.Value.Metadata.FieldOrigins?.GetValueOrDefault(choice.Key) ?? choice.Value.Origin);
                if (selection.Link) origins = origins.Append(new("anilist"));
                if (!MetadataProviderSettings.AllowsSources(store.ReadMetadataProviderPreferences(), origins))
                    throw new MetadataLookupException("A selected provider is disabled. Run the update again with active sources.");
                SeriesCoverPicture? artwork = null;
                if (choices.TryGetValue("cover", out var cover))
                {
                    var details = cover.Metadata.ProviderDetails!;
                    var image = await agent.DownloadCover(details.CoverLargeUrl, details.CoverUrl!, cancellationToken, details.CoverIntermediateUrl);
                    if (image is null) throw new MetadataLookupException("Could not save the selected cover. Try again.");
                    if (CoverCache.Fingerprint(image.Encoded)?.Sha256 != proposal.Artwork?.Sha256)
                        throw new MetadataLookupException("The provider cover changed after the scan. Run the update again to review it.");
                    artwork = new(image.Encoded, null, "AniList cover", image.SourceSha256);
                }
                var fromFiles = choices.Any(choice => choice.Value.Origin.Source == "comicinfo" ||
                    choice.Value.Metadata.FieldOrigins?.GetValueOrDefault(choice.Key)?.Source == "comicinfo")
                    ? proposal.Sources.GetValueOrDefault("comicinfo") : null;
                if (fromFiles is not null)
                {
                    var current = await registry["comicinfo"].Read(proposal.Original, null, cancellationToken);
                    if (current is null || !MetadataRefreshPlan.SameReading(fromFiles.Metadata, current.Metadata))
                        throw new MetadataLookupException("The ComicInfo values changed. Prepare a new preview.");
                }
                applied = store.ApplyMetadataRefresh(batch.Root, selection.Key, proposal.Original, updated,
                    choices.ContainsKey("tags"), artwork, fromFiles is not null);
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
                    LinkUpdated = applied && selection.Link,
                    FieldsHeld = row.Fields.Count(field => field.NeedsReview && !choices.ContainsKey(field.Key)),
                    Fields = [],
                    Link = null,
                };
                batch.Processed++;
            }
        }
        lock (gate)
        {
            foreach (var row in batch.Rows.Values.Where(row => row.Status == "ready").ToArray())
                batch.Rows[row.SeriesKey] = row with
                {
                    Status = "unchanged", FieldsHeld = row.Fields.Count(field => field.NeedsReview), Fields = [], Link = null,
                };
            batch.Proposals.Clear();
            batch.Selections = [];
            batch.State = "complete";
        }
    }
}
