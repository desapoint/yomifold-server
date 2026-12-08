using System.Globalization;

namespace MangaOrganizer.Server;

internal sealed class AniListCatalogProvider(AniListMetadataAgent agent) : IRemoteMetadataProvider
{
    public string Id => AniListProvider.Definition.Id;
    public bool IsValidId(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0;

    public async Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        (await agent.Search(title, cancellationToken, priority)).Select(ToCandidate).ToArray();

    public async Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var requested = int.Parse(id, CultureInfo.InvariantCulture);
        var match = await agent.Read(requested, cancellationToken, priority);
        return match?.ProviderId == requested ? ToCandidate(match) : null;
    }

    public async Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var requested = int.Parse(id, CultureInfo.InvariantCulture);
        var raw = await agent.Read(requested, cancellationToken, priority, refresh);
        var match = raw?.ProviderId == requested ? ToCandidate(raw) : null;
        if (match is null) throw new MetadataLookupException("AniList did not return the selected series.");
        return match.Metadata.ProviderDetails?.Tags.Length == 0
            ? match with { Metadata = match.Metadata with { Kind = "" } }
            : match;
    }

    public async Task<PublicationSummary?> ReadPublicationSummary(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        if (!IsValidId(id)) return null;
        var requested = int.Parse(id, CultureInfo.InvariantCulture);
        if (await agent.ReadPublicationSummary(requested, cancellationToken, priority) is not { } progress || progress.ProviderId != requested) return null;
        return new(progress.Status, progress.TotalChapters, progress.TotalVolumes,
            Origin(requested, DateTimeOffset.UtcNow));
    }

    internal static MetadataFieldOrigin Origin(int id, DateTimeOffset? date) => new("anilist", date, AniListMetadataAgent.ListingUrl(id));

    internal static CatalogMetadataMatch ToCandidate(AniListMetadataMatch match) => new("anilist",
        match.ProviderId.ToString(CultureInfo.InvariantCulture), match.ProviderUrl, match.ToMetadata(),
        AniListCatalogProvider.Origin(match.ProviderId, DateTimeOffset.UtcNow), match.Upstream);
}
