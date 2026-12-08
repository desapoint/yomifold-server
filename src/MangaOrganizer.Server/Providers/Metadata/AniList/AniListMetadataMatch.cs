using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record AniListMetadataMatch(int ProviderId, string Title, string? AlternateTitle, string Kind,
    string? Summary, string? Status, int? TotalChapters, int? TotalVolumes, MetadataDetails ProviderDetails)
{
    public MetadataTitleVariant[]? TitleVariants { get; init; }
    public string[] AlternateTitles { get; init; } = AlternateTitle is null ? [] : [AlternateTitle];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SummaryMarkup { get; init; }
    public string ProviderUrl => AniListMetadataAgent.ListingUrl(ProviderId);
    public Dictionary<string, MetadataSourceIdentity>? Upstream { get; init; }
    [JsonIgnore]
    public IEnumerable<string> LookupTitles => AlternateTitles.Prepend(Title);

    internal SeriesMetadata ToMetadata() => MetadataTitlePreferences.Attach(new SeriesMetadata(Title, Kind, AlternateTitle, Summary,
        Status, TotalChapters, TotalVolumes, ProviderDetails)
        { AlternateTitles = AlternateTitles, SummaryMarkup = SummaryMarkup, ProviderIdentities = Upstream }, TitleVariants ?? []);
}

internal sealed record AniListPublicationSummary(int ProviderId, string? Status, int? TotalChapters, int? TotalVolumes);
