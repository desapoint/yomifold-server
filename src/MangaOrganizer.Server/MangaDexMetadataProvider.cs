using System.Globalization;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record MangaDexChapterReference(string Id, string? Volume, string? Chapter, string? Title,
    string? Language, string[] Groups);
internal sealed record MangaDexReferencePage(int Offset, int Limit, int Total, MangaDexChapterReference[] Items);

internal sealed class MangaDexMetadataProvider(string? localEndpoint) :
    RemoteMetadataProvider(new Uri("https://api.mangadex.org/"), localEndpoint)
{
    private const string Includes = "includes%5B%5D=author&includes%5B%5D=artist&includes%5B%5D=cover_art";
    private const string Site = "https://mangadex.org";
    internal const int ReferencePageSize = 50;
    public override string Id => "mangadex";
    public override bool IsValidId(string id) => Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty;

    public override async Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken)
    {
        var response = await Request($"manga?limit=8&title={Uri.EscapeDataString(title)}&{Includes}", cancellationToken)
            ?? throw new MetadataLookupException("MangaDex search is unavailable.");
        return response.Json.RequiredArray("data", Id).EnumerateArray().Take(8)
            .Select(result => Map(result, response.ObservedAt)).OfType<CatalogMetadataMatch>().ToArray();
    }

    public override async Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken)
    {
        var key = Guid.Parse(id).ToString("D");
        var response = await Request($"manga/{key}?{Includes}", cancellationToken);
        if (response is null) return null;
        var result = Map(response.Json.Get("data"), response.ObservedAt);
        return result?.Id == key ? result : throw new MetadataLookupException("MangaDex did not return the requested series.");
    }

    public async Task<MangaDexReferencePage?> Chapters(Guid id, int offset, string? language, CancellationToken cancellationToken)
    {
        var page = offset.ToString(CultureInfo.InvariantCulture);
        var path = $"manga/{id:D}/feed?limit=50&offset={page}&includes%5B%5D=scanlation_group&order%5Bvolume%5D=asc&order%5Bchapter%5D=asc";
        if (language is not null) path += "&translatedLanguage%5B%5D=" + Uri.EscapeDataString(language);
        var response = await Request(path, cancellationToken);
        if (response is null) return null;
        var data = response.Json.RequiredArray("data", Id);
        var count = response.Json.Get("total");
        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var total) || total < 0)
            throw new MetadataLookupException("MangaDex did not return a chapter count.");
        var chapters = data.EnumerateArray().Take(ReferencePageSize).Select(MapChapter)
            .OfType<MangaDexChapterReference>().ToArray();
        return new(offset, ReferencePageSize, total, chapters);
    }

    private static MangaDexChapterReference? MapChapter(JsonElement chapter)
    {
        if (ChapterOrSeriesId(chapter) is not { } id || chapter.Text("type", 20) != "chapter") return null;
        var values = chapter.Get("attributes");
        var groups = chapter.Items("relationships").Where(entry => entry.Text("type", 24) == "scanlation_group")
            .Select(entry => entry.Get("attributes").Text("name", 200)).Names();
        return new(id, values.Text("volume", 30), values.Text("chapter", 30), values.Text("title", 300),
            values.Text("translatedLanguage", 20), groups);
    }

    private CatalogMetadataMatch? Map(JsonElement series, DateTimeOffset observedAt)
    {
        if (ChapterOrSeriesId(series) is not { } id || series.Text("type", 20) != "manga") return null;
        var values = series.Get("attributes");
        var titles = values.Get("title");
        var title = Localized(titles, 300);
        if (title is null) return null;
        var aliases = Values(titles, 300).Concat(values.Items("altTitles").SelectMany(entry => Values(entry, 300))).Names(title);
        var relationships = series.Items("relationships").ToArray();
        var credits = relationships.Select(entry =>
            (Name: entry.Get("attributes").Text("name", 200), Type: entry.Text("type", 20)))
            .Where(entry => entry.Name is not null && entry.Type is "author" or "artist")
            .Select(entry => new AniListCredit(entry.Name!, entry.Type == "author" ? "Story" : "Art")).ToArray();
        var filename = relationships.FirstOrDefault(entry => entry.Text("type", 20) == "cover_art")
            .Get("attributes").Text("fileName", 200);
        var cover = filename is not null && filename.Length <= 50 &&
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(filename), "D", out _) &&
            Path.GetExtension(filename) is ".jpg" or ".jpeg" or ".png" or ".webp" && filename == Path.GetFileName(filename) &&
            !filename.Contains('\\')
            ? $"https://uploads.mangadex.org/covers/{id}/{filename}" : null;
        var tags = values.Items("tags").Select(entry => entry.Get("attributes")).ToArray();
        var genres = tags.Where(entry => entry.Text("group", 20) == "genre")
            .Select(entry => Localized(entry.Get("name"), 100)).Names();
        var keywords = tags.Where(entry => entry.Text("group", 20) != "genre")
            .Select(entry => Localized(entry.Get("name"), 100)).Names().Select(name => new SeriesTag(name, false)).ToArray();
        var status = values.Text("status", 30) switch
        {
            "completed" => "FINISHED", "ongoing" => "RELEASING", "cancelled" => "CANCELLED", "hiatus" => "HIATUS", _ => null,
        };
        return Candidate(id, $"{Site}/title/{id}", observedAt, title, aliases, "MANGA", Localized(values.Get("description"), 6000),
            status, null, null, values.Number("year", 4000), cover is null ? null : cover + ".256.jpg", cover,
            genres, keywords, credits, Upstream(values.Get("links")));
    }

    private static Dictionary<string, MetadataSourceIdentity> Upstream(JsonElement links)
    {
        var sources = new Dictionary<string, MetadataSourceIdentity>();
        Add("al", "anilist", "https://anilist.co/manga/");
        Add("mal", "my_anime_list", "https://myanimelist.net/manga/");
        Add("kt", "kitsu", "https://kitsu.app/manga/");
        if (links.Text("mu", 32) is { } updates && updates.All(char.IsAsciiLetterOrDigit))
            sources["manga_updates"] = new(updates, updates.All(char.IsAsciiDigit)
                ? $"https://www.mangaupdates.com/series.html?id={updates}" : $"https://www.mangaupdates.com/series/{updates}");
        return sources;

        void Add(string key, string provider, string url)
        {
            if (links.Identifier(key) is { } id) sources[provider] = new(id, url + id);
        }
    }

    private static string? ChapterOrSeriesId(JsonElement item) =>
        Guid.TryParseExact(item.Text("id", 36), "D", out var id) && id != Guid.Empty ? id.ToString("D") : null;

    private static string? Localized(JsonElement values, int limit) =>
        values.Text("en", limit) ?? Values(values, limit).FirstOrDefault();

    private static IEnumerable<string> Values(JsonElement values, int limit) =>
        values.ValueKind == JsonValueKind.Object
            ? values.EnumerateObject().Take(40).Select(item => item.Value.TextValue(limit)).OfType<string>() : [];
}
