namespace MangaOrganizer.Server;

internal static class AniListMetadataModels
{
    internal sealed record MetadataData(ProviderPage? Page, ProviderMedia? Media);
    internal sealed record ProviderPage(ProviderMedia?[]? Media);
    internal sealed record ProviderMedia(int Id, ProviderTitle? Title, string? Description, string? Status, int? Chapters,
        int? Volumes, ProviderTag?[]? Tags, string?[]? Genres, string? Format, string? CountryOfOrigin, ProviderDate? StartDate,
        ProviderDate? EndDate, ProviderCover? CoverImage, ProviderStaff? Staff, string?[]? Synonyms, int? IdMal);
    internal sealed record ProviderTitle(string? English, string? Romaji, string? Native);
    internal sealed record ProviderTag(string? Name, bool? IsMediaSpoiler, bool? IsGeneralSpoiler);
    internal sealed record ProviderDate(int? Year);
    internal sealed record ProviderCover(string? Medium, string? Large, string? ExtraLarge);
    internal sealed record ProviderStaff(ProviderCredit?[]? Edges, ProviderPageInfo? PageInfo);
    internal sealed record ProviderPageInfo(bool HasNextPage);
    internal sealed record ProviderCredit(string? Role, ProviderPerson? Node);
    internal sealed record ProviderPerson(ProviderName? Name);
    internal sealed record ProviderName(string? Full);
}
