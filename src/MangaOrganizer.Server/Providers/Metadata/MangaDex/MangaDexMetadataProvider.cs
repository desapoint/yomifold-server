using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class MangaDexMetadataProvider(MangaDexClient client) : IRemoteMetadataProvider
{
    private const string Site = "https://mangadex.org";
    public string Id => MangaDexProvider.Definition.Id;
    public bool IsValidId(string id) => Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty;

    public Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        ReadListing(id, cancellationToken, false, priority);

    public Task<CatalogMetadataMatch?> ReadForSearch(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        ReadListing(id, cancellationToken, false, priority, enrichArtwork: false);

    public Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        ReadListing(id, cancellationToken, refresh, priority);

    public async Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var response = await client.SearchSeries(title, cancellationToken, priority);
        var matches = new List<CatalogMetadataMatch>();
        foreach (var series in response.Json.RequiredArray("data", Id).EnumerateArray().Take(8))
            if (await Map(series, response.ObservedAt, cancellationToken, priority: priority, enrichArtwork: false) is { } match) matches.Add(match);
        return matches;
    }

    private async Task<CatalogMetadataMatch?> ReadListing(string id, CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority, bool enrichArtwork = true)
    {
        var key = Guid.Parse(id).ToString("D");
        if (await client.ReadSeries(key, cancellationToken, refresh, priority) is not { } response) return null;
        var result = await Map(response.Json.Get("data"), response.ObservedAt, cancellationToken, refresh, priority, enrichArtwork);
        return result?.Id == key ? result : throw new MetadataLookupException("MangaDex did not return the requested series.");
    }

    public async Task<PublicationSummary?> ReadPublicationSummary(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        if (!IsValidId(id)) return null;
        var key = Guid.Parse(id).ToString("D");
        if (await client.ReadSummary(key, cancellationToken, priority) is not { } response) return null;
        var series = response.Json.Get("data");
        if (MangaDexClient.ResourceId(series) != key || series.Text("type", 20) != "manga")
            throw new MetadataLookupException("MangaDex did not return the requested series.");
        // The lastChapter/lastVolume labels are not totals; do not use them.
        return new(PublicationStatus(series.Get("attributes")), null, null,
            new(Id, response.ObservedAt, $"{Site}/title/{key}"));
    }

    private static string? PublicationStatus(JsonElement values) => values.Text("status", 30) switch
    {
        "completed" => "FINISHED", "ongoing" => "RELEASING", "cancelled" => "CANCELLED", "hiatus" => "HIATUS", _ => null,
    };

    private async Task<CatalogMetadataMatch?> Map(JsonElement series, DateTimeOffset observedAt, CancellationToken cancellationToken, bool refresh = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive, bool enrichArtwork = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (MangaDexClient.ResourceId(series) is not { } id || series.Text("type", 20) != "manga") return null;
        var values = series.Get("attributes");
        var titles = values.Get("title");
        var title = Localized(titles, 300);
        if (title is null) return null;
        var original = values.Text("originalLanguage", 30);
        var variants = MetadataTitlePreferences.FromLocalized(titles, original)
            .Concat(values.Items("altTitles").SelectMany(entry => MetadataTitlePreferences.FromLocalized(entry, original))).ToArray();
        var aliases = variants.Select(item => item.Title).Names(title);
        var relationships = series.Items("relationships").ToArray();
        var credits = relationships.Select(entry =>
            (Name: entry.Get("attributes").Text("name", 200), Type: entry.Text("type", 20)))
            .Where(entry => entry.Name is not null && entry.Type is "author" or "artist")
            .Select(entry => new MetadataCredit(entry.Name!, entry.Type == "author" ? "Story" : "Art")).ToArray();
        var coverArt = relationships.FirstOrDefault(entry => entry.Text("type", 20) == "cover_art");
        // Initial search uses inline or already cached artwork only.
        var cover = enrichArtwork ? await client.ReadCover(id, coverArt, cancellationToken, refresh, priority)
            : client.CachedCover(id, coverArt);
        var tags = values.Items("tags").Select(entry => entry.Get("attributes")).ToArray();
        var genres = tags.Where(entry => entry.Text("group", 20) == "genre")
            .Select(entry => Localized(entry.Get("name"), 100)).Names();
        var keywords = tags.Where(entry => entry.Text("group", 20) != "genre")
            .Select(entry => Localized(entry.Get("name"), 100)).Names().Select(name => new SeriesTag(name, false)).ToArray();
        var status = PublicationStatus(values);
        var candidate = MetadataCandidateFactory.Create(Id, id, $"{Site}/title/{id}", observedAt, title, aliases, "MANGA", Localized(values.Get("description"), 6000),
            status, null, null, values.Number("year", 4000), cover is null ? null : cover + ".256.jpg", cover,
            genres, keywords, credits, Upstream(values.Get("links")));
        candidate = candidate with { Metadata = MetadataTitlePreferences.Attach(candidate.Metadata, variants) };
        return cover is not null && candidate.Metadata.ProviderDetails is { } details
            ? candidate with { Metadata = candidate.Metadata with { ProviderDetails = details with { CoverIntermediateUrl = cover + ".512.jpg" } } }
            : candidate;
    }

    private static Dictionary<string, MetadataSourceIdentity> Upstream(JsonElement links)
    {
        var sources = new Dictionary<string, MetadataSourceIdentity>();
        if (links.ValueKind != JsonValueKind.Object) return sources;
        foreach (var entry in links.EnumerateObject().Take(60))
        {
            var id = entry.Value.ValueKind == JsonValueKind.Number ? entry.Value.GetRawText() : entry.Value.TextValue(2048);
            if (id is null) continue;
            var provider = entry.Name switch
            {
                "al" => "anilist", "mal" => "my_anime_list", "kt" => "kitsu", "mu" => "manga_updates",
                "ap" => "anime_planet", "nu" => "novelupdates", "bw" => "bookwalker",
                "amz" => "amazon", "ebj" => "ebookjapan", "cdj" => "cdjapan",
                "raw" => "official-raw", "engtl" => "official-english", _ => $"mangadex-{entry.Name}",
            };
            var url = entry.Name switch
            {
                "al" => $"https://anilist.co/manga/{id}",
                "mal" => $"https://myanimelist.net/manga/{id}",
                "kt" => $"https://kitsu.app/manga/{id}",
                "mu" when id.All(char.IsAsciiDigit) => $"https://www.mangaupdates.com/series.html?id={id}",
                "mu" => $"https://www.mangaupdates.com/series/{id}",
                _ when Uri.TryCreate(id, UriKind.Absolute, out var link) && link.Scheme == "https" && link.UserInfo.Length == 0 => id,
                _ => null,
            };
            sources[provider] = new(id, url);
        }
        return sources;
    }

    private static string? Localized(JsonElement values, int limit) =>
        values.Text("en", limit) ?? Values(values, limit).FirstOrDefault();

    private static IEnumerable<string> Values(JsonElement values, int limit) =>
        values.ValueKind == JsonValueKind.Object
            ? values.EnumerateObject().Take(40).Select(item => item.Value.TextValue(limit)).OfType<string>() : [];
}
