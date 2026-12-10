using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record MetadataDetails(string? CoverUrl, string? Format, string? CountryOfOrigin, int? StartYear, int? EndYear,
    string[] Genres, SeriesTag[] Tags, MetadataCredit[] Credits,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoverLargeUrl = null,
    string? CoverIntermediateUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FinalVolumeLabel = null);
internal sealed record MetadataCredit(string Name, string? Role);
