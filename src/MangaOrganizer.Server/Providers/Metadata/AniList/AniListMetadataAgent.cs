using static MangaOrganizer.Server.AniListMetadataModels;

namespace MangaOrganizer.Server;

internal sealed class AniListMetadataAgent(AniListClient client)
{
    private const string MediaFields = """
        id idMal title { english romaji native } synonyms description(asHtml:true) status chapters volumes
        coverImage { medium large extraLarge } format countryOfOrigin startDate { year } endDate { year }
        genres tags { name isMediaSpoiler isGeneralSpoiler }
        staff(page:1,perPage:12) { edges { role node { name { full } } } }
        """;
    private const string SearchQuery = "query($title:String!){Page(page:1,perPage:8){media(search:$title,type:MANGA){" + MediaFields + "}}}";
    public async Task<IReadOnlyList<AniListMetadataMatch>> Search(string title, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        ReadMatches(await client.Request<MetadataData>(SearchQuery, new { title }, cancellationToken, priority));

    private static AniListMetadataMatch[] ReadMatches(MetadataData? data) =>
        (data?.Page?.Media ?? []).OfType<ProviderMedia>().Select(ToMatch).OfType<AniListMetadataMatch>().ToArray();

    public async Task<AniListMetadataMatch?> Read(int id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive, bool refresh = false)
    {
        var query = "query($id:Int!){Media(id:$id,type:MANGA){" + MediaFields + "}}";
        var data = await client.Request<MetadataData>(query, new { id }, cancellationToken, priority, refresh);
        return data?.Media is { } media ? ToMatch(media) : null;
    }

    // Fetch series-level summary fields without requesting full metadata.
    public async Task<AniListPublicationSummary?> ReadPublicationSummary(int id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        const string query = "query($id:Int!){Media(id:$id,type:MANGA){id status chapters volumes}}";
        var data = await client.Request<MetadataData>(query, new { id }, cancellationToken, priority);
        return data?.Media is { } media && media.Id == id
            ? new(id, Truncate(media.Status, 40), ValidTotal(media.Chapters), ValidTotal(media.Volumes)) : null;
    }

    public static string ListingUrl(int id) => $"https://anilist.co/manga/{id}";

    private static AniListMetadataMatch? ToMatch(ProviderMedia media)
    {
        var titles = new[] { media.Title?.English, media.Title?.Romaji, media.Title?.Native }
            .Select(title => Truncate(title, 300)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (media.Id <= 0 || titles.Length == 0) return null;

        var allTags = (media.Tags ?? []).OfType<ProviderTag>().ToArray();
        var doujin = allTags.Any(tag => string.Equals(tag.Name, "Doujinshi", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(tag.Name, "Doujin", StringComparison.OrdinalIgnoreCase));
        var tags = allTags.Where(tag => !string.IsNullOrWhiteSpace(tag.Name))
            .Select(tag => new SeriesTag(Truncate(tag.Name, 100)!, tag.IsMediaSpoiler == true || tag.IsGeneralSpoiler == true))
            .DistinctBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase).Take(64).ToArray();
        var credits = (media.Staff?.Edges ?? []).OfType<ProviderCredit>().Where(credit => !string.IsNullOrWhiteSpace(credit.Node?.Name?.Full))
            .Select(credit => new MetadataCredit(Truncate(credit.Node?.Name?.Full, 150)!, Truncate(credit.Role, 100)))
            .Distinct().Take(12).ToArray();
        var genres = (media.Genres ?? []).Select(name => Truncate(name, 100)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        var country = media.CountryOfOrigin is { Length: 2 } code && code.All(char.IsAsciiLetter) ? code.ToUpperInvariant() : null;
        var intermediate = AniListArtworkUrls.Validate(media.CoverImage?.Large);
        var largerCover = AniListArtworkUrls.Validate(media.CoverImage?.ExtraLarge) ?? intermediate;
        var thumbnail = AniListArtworkUrls.Validate(media.CoverImage?.Medium) ?? intermediate ?? largerCover;
        var details = new MetadataDetails(thumbnail, Truncate(media.Format, 40), country,
            ValidYear(media.StartDate), ValidYear(media.EndDate), genres, tags, credits,
            largerCover != thumbnail ? largerCover : null,
            intermediate != largerCover && intermediate != thumbnail ? intermediate : null);
        var alternates = titles.Skip(1).Concat((media.Synonyms ?? []).Take(24).Select(value => Truncate(value, 300)).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(value => !string.Equals(value, titles[0], StringComparison.OrdinalIgnoreCase)).ToArray();
        return new AniListMetadataMatch(media.Id, titles[0], alternates.FirstOrDefault(), doujin ? "doujin" : "manga",
            Truncate(MetadataDescriptions.ToPlainText(media.Description), 6000), Truncate(media.Status, 40), ValidTotal(media.Chapters), ValidTotal(media.Volumes), details)
        {
            AlternateTitles = alternates,
            TitleVariants = new[]
            {
                MetadataTitlePreferences.Variant(Truncate(media.Title?.English, 300), "en"),
                MetadataTitlePreferences.Variant(Truncate(media.Title?.Romaji, 300), Language(country), romanized: true),
                MetadataTitlePreferences.Variant(Truncate(media.Title?.Native, 300), Language(country), original: true),
            }.OfType<MetadataTitleVariant>().ToArray(),
            SummaryMarkup = Truncate(media.Description, 24000),
            Upstream = media.IdMal is > 0 ? new Dictionary<string, MetadataSourceIdentity>
            {
                ["myanimelist"] = new(media.IdMal.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    $"https://myanimelist.net/manga/{media.IdMal.Value}"),
            } : null,
        };
    }

    private static string? Language(string? country) => country switch
    {
        "JP" => "ja", "KR" => "ko", "CN" or "TW" or "HK" => "zh", _ => null,
    };

    private static string? Truncate(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text[..Math.Min(text.Length, maximum)];
    }

    private static int? ValidTotal(int? value) => value is > 0 and <= 100_000 ? value : null;
    private static int? ValidYear(ProviderDate? value) => value?.Year is > 0 and <= 9999 ? value.Year : null;


}
