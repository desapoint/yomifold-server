using System.Globalization;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record CatalogMetadataMatch(string Provider, string? Id, string? Url, SeriesMetadata Metadata,
    MetadataFieldOrigin Origin, IReadOnlyDictionary<string, MetadataSourceIdentity>? Upstream = null)
{
    internal MetadataFieldOrigin ListingOrigin => Origin with { Reference = Url ?? Origin.Reference };
}
internal sealed record MetadataSourceIdentity(string Id, string? Url);
internal sealed record MetadataProviderFailure(string Provider, DateTimeOffset? RetryAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Deferred = false);
internal sealed record RankedMetadataResult(CatalogMetadataMatch[] Matches, MetadataProviderFailure[] Failures)
{
    public MetadataCandidateGroup[] Groups => MetadataCandidateGroups.Group(Matches);
}

internal interface IRemoteMetadataProvider
{
    string Id { get; }
    bool IsValidId(string id);
    Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken);
    async Task<IReadOnlyList<CatalogMetadataMatch>?> SearchQueued(string title, CancellationToken cancellationToken) =>
        await Search(title, cancellationToken);
    Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken);
    Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh) => Read(id, cancellationToken);

    async Task<MetadataSourceReading?> ReadProgress(string id, CancellationToken cancellationToken)
    {
        if (await Read(id, cancellationToken) is not { Id: { } returned } match ||
            ProviderIdentities.Normalize(match.Provider, returned) != ProviderIdentities.Normalize(Id, id)) return null;
        return new(match.Metadata, match.ListingOrigin);
    }
}

internal sealed class AniListCatalogProvider(MetadataAgent agent) : IRemoteMetadataProvider
{
    public string Id => "anilist";
    public bool IsValidId(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0;

    public async Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken) =>
        (await agent.Search(title, cancellationToken)).Select(ToCandidate).ToArray();

    public async Task<IReadOnlyList<CatalogMetadataMatch>?> SearchQueued(string title, CancellationToken cancellationToken) =>
        await agent.SearchQueued(title, cancellationToken) is { } matches ? matches.Select(ToCandidate).ToArray() : null;

    public async Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken)
    {
        var requested = int.Parse(id, CultureInfo.InvariantCulture);
        var match = await agent.Read(requested, cancellationToken);
        return match?.ProviderId == requested ? ToCandidate(match) : null;
    }

    // The lightweight progress query is an adapter optimization, not a separate workflow.
    public async Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh)
    {
        var match = await Read(id, cancellationToken);
        if (match is null) throw new MetadataLookupException("AniList did not return the selected series.");
        return match.Metadata.ProviderDetails?.Tags.Length == 0
            ? match with { Metadata = match.Metadata with { Kind = "" } }
            : match;
    }

    public async Task<MetadataSourceReading?> ReadProgress(string id, CancellationToken cancellationToken)
    {
        if (!IsValidId(id)) return null;
        var requested = int.Parse(id, CultureInfo.InvariantCulture);
        if (await agent.ReadReleaseProgress(requested, cancellationToken) is not { } progress || progress.ProviderId != requested) return null;
        return new(new SeriesMetadata("", "manga", null, null, progress.Status, progress.TotalChapters, progress.TotalVolumes, null),
            AniListCatalogProvider.Origin(requested, DateTimeOffset.UtcNow));
    }

    internal static MetadataFieldOrigin Origin(int id, DateTimeOffset? date) => new("anilist", date, MetadataAgent.ListingUrl(id));

    internal static CatalogMetadataMatch ToCandidate(MetadataMatch match) => new("anilist",
        match.ProviderId.ToString(CultureInfo.InvariantCulture), match.ProviderUrl, match.ToMetadata(),
        AniListCatalogProvider.Origin(match.ProviderId, DateTimeOffset.UtcNow), match.Upstream);
}

internal sealed class RankedMetadataCatalog(IEnumerable<IRemoteMetadataProvider> adapters, LibraryStore store)
{
    private readonly Dictionary<string, IRemoteMetadataProvider> remote = adapters.ToDictionary(adapter => adapter.Id);

    public async Task<RankedMetadataResult> Search(string title, MetadataProviderPreference[] preferences,
        ReaderDetectionSource[] archives, CancellationToken cancellationToken, bool queued = false)
    {
        var titleOrder = store.ReadMetadataProviderConfiguration().PreferredTitles;
        var titleKey = SeriesSuggestions.Key("", title);
        var results = await Task.WhenAll(preferences.Where(preference => preference.AllowsManual &&
                (preference.Id == "comicinfo" || remote.ContainsKey(preference.Id)))
            .Select(preference => SearchProvider(preference.Id)));

        return new(results.SelectMany(result => result.Matches).ToArray(),
            results.SelectMany(result => result.Failures).ToArray());

        async Task<RankedMetadataResult> SearchProvider(string id)
        {
            if (id == "comicinfo")
            {
                var reading = LibraryComicInfoMetadata.ReadArchives(archives, cancellationToken);
                if (reading is null) return new([], []);
                var metadata = reading.Metadata with
                {
                    SavedStaff = reading.Metadata.Staff.Select(credit => credit with { Origin = reading.Origin }).ToArray(),
                };
                return new([new(id, null, null, metadata, reading.Origin)], []);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(13));
            try
            {
                var matches = queued ? await remote[id].SearchQueued(title, deadline.Token) : await remote[id].Search(title, deadline.Token);
                if (matches is null) return new([], [new(id, DateTimeOffset.UtcNow.AddSeconds(3), Deferred: true)]);
                return new(matches.DistinctBy(match => match.Id).Select(match => MetadataTitlePreferences.Apply(match, titleOrder)).OrderByDescending(match => MatchRank(match.Metadata, titleKey)).ToArray(), []);
            }
            catch (MetadataLookupException error)
            {
                return new([], [new(id, error.RetryAt)]);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new([], [new(id, null)]);
            }
        }
    }

    internal IRemoteMetadataProvider? Find(string provider) => remote.GetValueOrDefault(provider);

    private static int MatchRank(SeriesMetadata metadata, string title) =>
        title.Length != 0 && (SeriesSuggestions.Key("", metadata.Title) == title ||
            metadata.AlternateTitles.Any(alias => SeriesSuggestions.Key("", alias) == title)) ? 1 : 0;
}
