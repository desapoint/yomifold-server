using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record MetadataCandidateRef(string Provider, string? Id);
internal sealed record MetadataCompositionRequest(MetadataCandidateRef? Lead, MetadataCandidateRef?[]? Candidates,
    string? Mode, bool? CombineLists, bool Ordered = false, string? SuggestionRevision = null, bool AutomaticOnly = false,
    MetadataCandidateRef[]? RefreshCandidates = null, string? PriorReview = null);
internal sealed record MetadataCandidateGroup(CatalogMetadataMatch[] Members,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetadataSuggestionPreview? Preview = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Close = false);
internal sealed record MetadataSuggestionPreview(SeriesMetadata Metadata, ProviderIdentity[] Links, RemoteCoverOption[] Covers,
    string? CoverSource, string Mode, bool CombineLists, bool AutomaticOnly);

internal static class MetadataCandidateGroups
{
    internal static IEnumerable<ProviderIdentity> Identities(CatalogMetadataMatch candidate)
    {
        if (candidate.Id is { } id && ProviderIdentities.Normalize(candidate.Provider, id) is { } own) yield return own;
        foreach (var link in ProviderIdentities.From(candidate.Upstream)) yield return link;
    }

    internal static bool Compatible(IEnumerable<ProviderIdentity> ids) =>
        ids.GroupBy(identity => identity.Provider).All(provider => provider.Select(identity => identity.Id).Distinct().Count() == 1);

    internal static MetadataCandidateGroup[] Group(CatalogMetadataMatch[] matches)
    {
        var groups = new List<(List<CatalogMetadataMatch> Matches, HashSet<ProviderIdentity> Ids)>();
        foreach (var match in matches)
        {
            var ids = Identities(match).ToHashSet();
            var connected = groups.Where(group => group.Ids.Overlaps(ids)).ToArray();
            if (connected.Length == 0 || !Compatible(connected.SelectMany(group => group.Ids).Concat(ids)))
            {
                groups.Add(([match], ids));
                continue;
            }
            var first = connected[0];
            foreach (var other in connected.Skip(1))
            {
                first.Matches.AddRange(other.Matches);
                first.Ids.UnionWith(other.Ids);
                groups.Remove(other);
            }
            first.Matches.Add(match);
            first.Ids.UnionWith(ids);
        }
        return groups.Select(group => new MetadataCandidateGroup(group.Matches.OrderBy(match => Array.IndexOf(matches, match)).ToArray())).ToArray();
    }
}

internal sealed record MetadataReviewDocument(Guid Root, string Key, SeriesMetadata Metadata,
    Dictionary<string, MetadataFieldOrigin> Origins, SeriesStaffCredit[] Staff,
    Dictionary<string, MetadataSourceIdentity> Links, ReviewedProviderCover[]? Covers = null,
    string? SuggestionRevision = null, string[]? SuggestionProviders = null)
{
    internal SeriesMetadata Restore() => Metadata with { FieldOrigins = Origins, SavedStaff = Staff, ProviderIdentities = Links };
}
