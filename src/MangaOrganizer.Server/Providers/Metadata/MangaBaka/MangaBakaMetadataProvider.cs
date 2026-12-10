using System.Globalization;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class MangaBakaMetadataProvider(MangaBakaClient client) : IRemoteMetadataProvider
{
    public string Id => MangaBakaProvider.Definition.Id;

    internal static SeriesMetadata RemoveLegacyVolumeCount(SeriesMetadata metadata)
    {
        if (metadata.TotalVolumes is not { } label) return metadata;
        var origins = metadata.FieldOrigins is null ? null : new Dictionary<string, MetadataFieldOrigin>(metadata.FieldOrigins);
        origins?.Remove("volumes");
        var details = metadata.ProviderDetails;
        if (details is not null && details.FinalVolumeLabel is null)
            details = details with { FinalVolumeLabel = label.ToString(CultureInfo.InvariantCulture) };
        return metadata with { TotalVolumes = null, ProviderDetails = details, FieldOrigins = origins };
    }

    public bool IsValidId(string id) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;

    public Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        ReadListing(id, cancellationToken, false, priority);

    public Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        ReadListing(id, cancellationToken, refresh, priority);

    public async Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var response = await client.SearchSeries(title, cancellationToken, priority);
        return response.Json.RequiredArray("data", Id).EnumerateArray().Take(8)
            .Select(series => Map(series, response.ObservedAt)).OfType<CatalogMetadataMatch>().ToArray();
    }

    private async Task<CatalogMetadataMatch?> ReadListing(string id, CancellationToken cancellationToken, bool refresh, ProviderRequestPriority priority)
    {
        id = long.Parse(id, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        if (await client.ReadSeries(id, cancellationToken, refresh, priority) is not { } response) return null;
        var series = response.Json.Get("data");
        if (series.Identifier("id") == id && series.Text("state", 20) is "merged" or "deleted") return null;
        var result = Map(series, response.ObservedAt);
        return result?.Id == id ? result : throw new MetadataLookupException("MangaBaka did not return the requested series.");
    }

    public async Task<PublicationSummary?> ReadPublicationSummary(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        if (!IsValidId(id)) return null;
        id = long.Parse(id, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        if (await client.ReadSummary(id, cancellationToken, priority) is not { } response) return null;
        var series = response.Json.Get("data");
        if (series.Identifier("id") != id)
            throw new MetadataLookupException("MangaBaka did not return the requested series.");
        if (series.Text("state", 20) is "merged" or "deleted") return null;
        return new(PublicationStatus(series), series.Number("total_chapters"), null,
            new(Id, response.ObservedAt, ListingUrl(series, id)));
    }

    private static string? PublicationStatus(JsonElement series) => series.Text("status", 30) switch
    {
        "completed" => "FINISHED", "releasing" => "RELEASING", "upcoming" => "NOT_YET_RELEASED",
        "cancelled" => "CANCELLED", "hiatus" => "HIATUS", _ => null,
    };

    private static string ListingUrl(JsonElement series, string id) =>
        series.Link("canonical_url") ?? $"https://mangabaka.org/{id}";

    private CatalogMetadataMatch? Map(JsonElement series, DateTimeOffset observedAt)
    {
        var titles = series.Items("titles").ToArray();
        var title = series.Text("title", 300)
            ?? titles.FirstOrDefault(value => value.Get("is_primary").ValueKind == JsonValueKind.True).Text("title", 300)
            ?? titles.Select(value => value.Text("title", 300)).OfType<string>().FirstOrDefault();
        if (series.Identifier("id") is not { } id || title is null || series.Text("state", 20) is "merged" or "deleted") return null;
        var aliases = titles.Select(value => value.Text("title", 300))
            .Concat([series.Text("native_title", 300), series.Text("romanized_title", 300)]).Names(title);
        var cover = series.Get("cover");
        var tags = series.Items(series.Get("tags_v2").ValueKind == JsonValueKind.Array ? "tags_v2" : "tags").ToArray();
        var genres = tags.Where(tag => tag.Get("is_genre").ValueKind == JsonValueKind.True)
            .Select(tag => tag.Text("name", 100)).Names();
        var categories = tags.Where(tag => tag.Get("is_genre").ValueKind != JsonValueKind.True)
            .Select(tag => (Name: tag.Text("name", 100), Spoiler: tag.Get("is_spoiler").ValueKind == JsonValueKind.True))
            .Where(tag => tag.Name is not null).Distinct().Select(tag => new SeriesTag(tag.Name!, tag.Spoiler)).ToArray();
        var credits = series.Items("authors").Select(name => name.TextValue(200)).Names().Select(name => new MetadataCredit(name, "Story"))
            .Concat(series.Items("artists").Select(name => name.TextValue(200)).Names().Select(name => new MetadataCredit(name, "Art"))).ToArray();
        var status = PublicationStatus(series);
        var date = series.Get("published").Text("start_date", 30);
        int? year = date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 1000 and <= 4000 ? parsed : null;
        var raw = cover.Get("raw").Link("url") ?? cover.Link("raw");
        var large = cover.Get("x350").Link("x2") ?? cover.Get("x350").Link("x1") ?? cover.Link("x350");
        var thumbnail = cover.Get("x250").Link("x1") ?? cover.Link("x250") ?? large ?? raw;
        var candidate = MetadataCandidateFactory.Create(Id, id, ListingUrl(series, id), observedAt, title, aliases,
            series.Text("type", 50), series.Text("description", 6000), status, series.Number("total_chapters"),
            null, year, thumbnail, raw ?? large, genres, categories, credits, Upstream(series.Get("source")));
        var original = series.Text("original_language", 30);
        var variants = titles.OrderByDescending(entry => entry.Get("is_primary").ValueKind == JsonValueKind.True)
            .ThenByDescending(entry => entry.Items("traits").Any(trait => trait.TextValue(20) == "official"))
            .Select(entry => MetadataTitlePreferences.Variant(entry.Text("title", 300), entry.Text("language", 30),
                romanized: entry.Items("traits").Any(trait => trait.TextValue(20) is "romanized" or "transliterated"),
                original: original is not null && entry.Text("language", 30) == original))
            .Concat([MetadataTitlePreferences.Variant(series.Text("english_title", 300), "en"),
                     MetadataTitlePreferences.Variant(series.Text("romanized_title", 300), original, romanized: true),
                     MetadataTitlePreferences.Variant(series.Text("native_title", 300), original, original: true)]);
        var secondary = series.Get("secondary_titles");
        if (secondary.ValueKind == JsonValueKind.Object)
            variants = variants.Concat(secondary.EnumerateObject().Take(24).SelectMany(group =>
                group.Value.ValueKind == JsonValueKind.Array ? group.Value.EnumerateArray().Take(16).Select(entry =>
                    MetadataTitlePreferences.Variant(entry.Text("title", 300), group.Name)) : []));
        var finalVolume = series.Get("final_volume");
        var details = candidate.Metadata.ProviderDetails! with
        {
            FinalVolumeLabel = finalVolume.ValueKind == JsonValueKind.Number ? finalVolume.GetRawText() : finalVolume.TextValue(80),
        };
        return candidate with { Metadata = MetadataTitlePreferences.Attach(candidate.Metadata with { ProviderDetails = details }, variants) };
    }

    private static Dictionary<string, MetadataSourceIdentity> Upstream(JsonElement source)
    {
        var results = new Dictionary<string, MetadataSourceIdentity>();
        if (source.ValueKind != JsonValueKind.Object) return results;
        foreach (var entry in source.EnumerateObject().Take(20))
        {
            var value = entry.Value;
            var id = value.Get("id").TextValue(100) ?? value.Identifier("id");
            if (id is not null) results[entry.Name] = new(id, value.Link("url"));
        }
        return results;
    }
}
