using System.Globalization;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class MangaUpdatesMetadataProvider(MangaUpdatesClient client) : IRemoteMetadataProvider
{
    public string Id => MangaUpdatesProvider.Definition.Id;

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
        return response.Json.RequiredArray("results", Id).EnumerateArray().Take(8)
            .Select(result => Map(result.Get("record"), response.ObservedAt, result.Text("hit_title", 300)))
            .OfType<CatalogMetadataMatch>().ToArray();
    }

    private async Task<CatalogMetadataMatch?> ReadListing(string id, CancellationToken cancellationToken, bool refresh, ProviderRequestPriority priority)
    {
        id = long.Parse(id, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        if (await client.ReadSeries(id, cancellationToken, refresh, priority) is not { } response) return null;
        var result = Map(response.Json, response.ObservedAt);
        return result?.Id == id ? result : throw new MetadataLookupException("MangaUpdates did not return the requested series.");
    }

    public async Task<PublicationSummary?> ReadPublicationSummary(string id, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        if (!IsValidId(id)) return null;
        id = long.Parse(id, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        if (await client.ReadSeries(id, cancellationToken, false, priority) is not { } response) return null;
        var series = response.Json;
        if (series.Identifier("series_id") != id)
            throw new MetadataLookupException("MangaUpdates did not return the requested series.");
        return new(PublicationStatus(series), null, null,
            new(Id, response.ObservedAt, ListingUrl(series, id)));
    }

    private static string? PublicationStatus(JsonElement series) =>
        series.Get("completed").ValueKind == JsonValueKind.True ? "FINISHED" : null;

    private static string ListingUrl(JsonElement series, string id) =>
        series.Link("url") ?? $"https://www.mangaupdates.com/series.html?id={id}";

    private CatalogMetadataMatch? Map(JsonElement series, DateTimeOffset observedAt, string? hitTitle = null)
    {
        if (series.Identifier("series_id") is not { } id || series.Text("title", 300) is not { } title) return null;
        var associated = series.Items("associated").ToArray();
        var aliases = associated.Select(value => value.Text("title", 300)).Append(hitTitle).Names(title);
        var image = series.Get("image").Get("url");
        var genres = series.Items("genres").Select(genre => genre.Text("genre", 100)).Names();
        var tags = series.Items("categories").Select(tag => tag.Text("category", 100)).Names().Select(name => new SeriesTag(name, false)).ToArray();
        var credits = series.Items("authors").Select(author => (Name: author.Text("name", 200), Role: author.Text("type", 80)))
            .Where(author => author.Name is not null).Select(author => new MetadataCredit(author.Name!, author.Role)).ToArray();
        var candidate = MetadataCandidateFactory.Create(Id, id, ListingUrl(series, id), observedAt, title, aliases,
            series.Text("type", 50), series.Text("description", 6000),
            PublicationStatus(series), null, null, series.Number("year", 4000), image.Link("thumb") ?? image.Link("original"),
            image.Link("original"), genres, tags, credits);
        var variants = associated.Select(item => MetadataTitlePreferences.Variant(item.Text("title", 300), item.Text("language", 30)))
            .Append(MetadataTitlePreferences.Variant(title, series.Text("title_language", 30)));
        return candidate with { Metadata = MetadataTitlePreferences.Attach(candidate.Metadata, variants) };
    }
}
