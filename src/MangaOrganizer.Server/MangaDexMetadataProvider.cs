using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record MangaDexChapterReference(string Id, string? Volume, string? Chapter, string? Title,
    string? Language, string[] Groups, int? PageCount);
internal sealed record MangaDexReferencePage(int Offset, int Limit, int Total, MangaDexChapterReference[] Items);

internal sealed class MangaDexMetadataProvider(string? localEndpoint, MangaDexPersonalClient personalClient) :
    RemoteMetadataProvider(new Uri("https://api.mangadex.org/"), localEndpoint)
{
    private const string Includes = "includes%5B%5D=author&includes%5B%5D=artist&includes%5B%5D=cover_art";
    private const string Site = "https://mangadex.org";
    internal const int ReferencePageSize = 50;
    internal const int MapPageSize = 500;
    private readonly MemoryCache mapPages = new(new MemoryCacheOptions { SizeLimit = 16_000 });
    public override string Id => "mangadex";
    protected override ValueTask<string?> Authorize(Uri apiOrigin, string? rejected, CancellationToken cancellationToken) =>
        personalClient.Authorize(apiOrigin, rejected, cancellationToken);
    public override bool IsValidId(string id) => Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty;

    public override async Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken)
    {
        var response = await Request($"manga?limit=8&title={Uri.EscapeDataString(title)}&{Includes}", cancellationToken)
            ?? throw new MetadataLookupException("MangaDex search is unavailable.");
        var matches = new List<CatalogMetadataMatch>();
        foreach (var series in response.Json.RequiredArray("data", Id).EnumerateArray().Take(8))
            if (await Map(series, response.ObservedAt, cancellationToken) is { } match) matches.Add(match);
        return matches;
    }

    protected override async Task<CatalogMetadataMatch?> ReadListing(string id, CancellationToken cancellationToken, bool refresh)
    {
        var key = Guid.Parse(id).ToString("D");
        var response = await Request($"manga/{key}?{Includes}", cancellationToken, refresh: refresh);
        if (response is null) return null;
        var result = await Map(response.Json.Get("data"), response.ObservedAt, cancellationToken, refresh);
        return result?.Id == key ? result : throw new MetadataLookupException("MangaDex did not return the requested series.");
    }

    public async Task<MangaDexReferencePage?> Chapters(Guid id, int offset, string? language, CancellationToken cancellationToken,
        bool compact = false, bool refresh = false)
    {
        var key = (id, offset);
        if (compact && !refresh && mapPages.TryGetValue<MangaDexReferencePage>(key, out var cached)) return cached;
        var limit = compact ? MapPageSize : ReferencePageSize;
        var page = offset.ToString(CultureInfo.InvariantCulture);
        var path = FormattableString.Invariant($"manga/{id:D}/feed?limit={limit}&offset={page}&order%5Bvolume%5D=asc&order%5Bchapter%5D=asc");
        if (!compact) path += "&includes%5B%5D=scanlation_group";
        if (language is not null) path += "&translatedLanguage%5B%5D=" + Uri.EscapeDataString(language);
        var response = await Request(path, cancellationToken, refresh: refresh);
        if (response is null) return null;
        var data = response.Json.RequiredArray("data", Id);
        var count = response.Json.Get("total");
        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var total) || total < 0)
            throw new MetadataLookupException("MangaDex did not return a chapter count.");
        if (compact && data.GetArrayLength() < Math.Min(limit, Math.Max(0, total - offset)))
            throw new MetadataLookupException("MangaDex returned an incomplete chapter listing.");
        var chapters = data.EnumerateArray().Take(limit).Select(MapChapter)
            .OfType<MangaDexChapterReference>().ToArray();
        var result = new MangaDexReferencePage(offset, limit, total, chapters);
        if (compact) mapPages.Set(key, result, new MemoryCacheEntryOptions
        {
            Size = Math.Max(1, chapters.Length),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15),
        });
        return result;
    }

    public override void Dispose()
    {
        mapPages.Dispose();
        base.Dispose();
    }

    public async Task<ChapterVolume[]> ReadChapterVolumes(Guid id, CancellationToken cancellationToken)
    {
        var labels = new HashSet<ChapterVolume>();
        for (var offset = 0; offset < 10_000; offset += MapPageSize)
        {
            var page = await Chapters(id, offset, null, cancellationToken, compact: true)
                ?? throw new MetadataLookupException("MangaDex chapters are unavailable.");
            foreach (var entry in page.Items)
                if (entry.Chapter?.Trim() is { } chapter && entry.Volume?.Trim() is { } volume &&
                    BookNumbers.IsNumber(chapter) && BookNumbers.IsNumber(volume))
                    labels.Add(new(BookNumbers.Canonical(chapter), BookNumbers.Canonical(volume)));

            if (offset + page.Limit >= page.Total)
                return labels.GroupBy(label => label.Chapter, StringComparer.Ordinal).Where(group => group.Count() == 1)
                    .Select(group => group.Single()).OrderBy(label => label.Chapter, StringComparer.Ordinal).ToArray();
            if (page.Items.Length == 0)
                throw new MetadataLookupException("MangaDex returned an incomplete chapter listing.");
        }
        throw new MetadataLookupException("The MangaDex listing exceeds the chapter lookup limit.");
    }

    private static MangaDexChapterReference? MapChapter(JsonElement chapter)
    {
        if (ChapterOrSeriesId(chapter) is not { } id || chapter.Text("type", 20) != "chapter") return null;
        var values = chapter.Get("attributes");
        var groups = chapter.Items("relationships").Where(entry => entry.Text("type", 24) == "scanlation_group")
            .Select(entry => entry.Get("attributes").Text("name", 200)).Names();
        return new(id, values.Text("volume", 30), values.Text("chapter", 30), values.Text("title", 300),
            values.Text("translatedLanguage", 20), groups,
            values.Get("pages").ValueKind == JsonValueKind.Number && values.Get("pages").TryGetInt32(out var pages) && pages > 0 ? pages : null);
    }

    private async Task<CatalogMetadataMatch?> Map(JsonElement series, DateTimeOffset observedAt, CancellationToken cancellationToken, bool refresh = false)
    {
        if (ChapterOrSeriesId(series) is not { } id || series.Text("type", 20) != "manga") return null;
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
        var cover = await ReadCover(id, coverArt, cancellationToken, refresh);
        var tags = values.Items("tags").Select(entry => entry.Get("attributes")).ToArray();
        var genres = tags.Where(entry => entry.Text("group", 20) == "genre")
            .Select(entry => Localized(entry.Get("name"), 100)).Names();
        var keywords = tags.Where(entry => entry.Text("group", 20) != "genre")
            .Select(entry => Localized(entry.Get("name"), 100)).Names().Select(name => new SeriesTag(name, false)).ToArray();
        var status = values.Text("status", 30) switch
        {
            "completed" => "FINISHED", "ongoing" => "RELEASING", "cancelled" => "CANCELLED", "hiatus" => "HIATUS", _ => null,
        };
        var candidate = Candidate(id, $"{Site}/title/{id}", observedAt, title, aliases, "MANGA", Localized(values.Get("description"), 6000),
            status, null, null, values.Number("year", 4000), cover is null ? null : cover + ".256.jpg", cover,
            genres, keywords, credits, Upstream(values.Get("links")));
        candidate = candidate with { Metadata = MetadataTitlePreferences.Attach(candidate.Metadata, variants) };
        return cover is not null && candidate.Metadata.ProviderDetails is { } details
            ? candidate with { Metadata = candidate.Metadata with { ProviderDetails = details with { CoverIntermediateUrl = cover + ".512.jpg" } } }
            : candidate;
    }

    private async Task<string?> ReadCover(string mangaId, JsonElement relationship, CancellationToken cancellationToken, bool refresh)
    {
        var filename = relationship.Get("attributes").Text("fileName", 200);
        if (!IsCoverFilename(filename) && ChapterOrSeriesId(relationship) is { } coverId)
        {
            try
            {
                var response = await Request($"cover/{coverId}", cancellationToken, refresh: refresh);
                var cover = response?.Json.Get("data") ?? default;
                if (ChapterOrSeriesId(cover) == coverId && cover.Text("type", 20) == "cover_art")
                    filename = cover.Get("attributes").Text("fileName", 200);
            }
            catch (MetadataLookupException)
            {
                // The listing is usable when its optional cover lookup is unavailable.
            }
        }
        return IsCoverFilename(filename) ? $"https://uploads.mangadex.org/covers/{mangaId}/{filename}" : null;
    }

    internal static bool IsCoverFilename(string? filename) => filename is { Length: > 0 and <= 200 } &&
        filename[0] != '.' && !filename.Contains("..", StringComparison.Ordinal) &&
        filename.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_') &&
        Path.GetExtension(filename).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp";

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

    private static string? ChapterOrSeriesId(JsonElement item) =>
        Guid.TryParseExact(item.Text("id", 36), "D", out var id) && id != Guid.Empty ? id.ToString("D") : null;

    private static string? Localized(JsonElement values, int limit) =>
        values.Text("en", limit) ?? Values(values, limit).FirstOrDefault();

    private static IEnumerable<string> Values(JsonElement values, int limit) =>
        values.ValueKind == JsonValueKind.Object
            ? values.EnumerateObject().Take(40).Select(item => item.Value.TextValue(limit)).OfType<string>() : [];
}
