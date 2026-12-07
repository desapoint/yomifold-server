using System.Globalization;

namespace MangaOrganizer.Server;

internal sealed class AniListCatalogProvider(MetadataAgent agent) : IRemoteMetadataProvider
{
    public string Id => AniListProvider.Definition.Id;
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
