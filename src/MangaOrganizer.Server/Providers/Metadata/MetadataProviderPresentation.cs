namespace MangaOrganizer.Server;

// Registered provider presentation comes from the module, not a second provider
// list. Link-only services are display identities, never lookup implementations.
internal sealed record MetadataPresentation(string Id, string Label, string? ListingUrlTemplate = null,
    string[]? Features = null, string? AlternateIdPrefix = null, string? AlternateListingUrlTemplate = null);

internal static class MetadataProviderPresentation
{
    internal static string[] Features(string id) => ProviderModules.Features(id, "metadata");

    internal static readonly MetadataPresentation[] All =
        ProviderModules.All.OfType<IMetadataProviderModule>().Select(module => new MetadataPresentation(
            module.Descriptor.Id, module.Descriptor.Label, module.MetadataPolicy.ListingUrlTemplate, Features(module.Descriptor.Id)))
        .Concat(new MetadataPresentation[]
        {
            new("myanimelist", "MyAnimeList", "https://myanimelist.net/manga/{id}"),
            new("kitsu", "Kitsu", "https://kitsu.app/manga/{id}"),
            new("animeplanet", "Anime-Planet", "https://www.anime-planet.com/manga/{id}"),
            new("shikimori", "Shikimori", "https://shikimori.one/mangas/{id}"),
            new("bookwalker", "BookWalker", "https://bookwalker.jp/series/{id}/", AlternateIdPrefix: "de",
                AlternateListingUrlTemplate: "https://bookwalker.jp/{id}/"),
            new("novelupdates", "Novel Updates", "https://www.novelupdates.com/series/{id}/"),
            new("officialraw", "Official original"),
            new("officialenglish", "Official English"),
            new("amazon", "Amazon"),
            new("ebookjapan", "eBookJapan"),
            new("cdjapan", "CDJapan"),
        }).DistinctBy(item => item.Id).ToArray();
}
