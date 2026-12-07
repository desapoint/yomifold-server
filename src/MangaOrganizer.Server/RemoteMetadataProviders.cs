using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal abstract class MetadataProviderClient : IDisposable
{
    private readonly HttpClient client;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 8 * 1024 * 1024 });
    private readonly SemaphoreSlim requests = new(1);
    private DateTimeOffset nextRequest;
    private DateTimeOffset cooldown;

    protected MetadataProviderClient(Uri endpoint, string? localEndpoint)
    {
        if (!string.IsNullOrWhiteSpace(localEndpoint))
        {
            if (!Uri.TryCreate(localEndpoint, UriKind.Absolute, out var local) || !local.IsLoopback ||
                local.Scheme is not ("http" or "https") || local.UserInfo.Length != 0 ||
                local.PathAndQuery != "/" || local.Fragment.Length != 0)
                throw new InvalidOperationException("A metadata provider override must be a loopback HTTP(S) origin.");
            endpoint = local;
        }

        client = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 2 * 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Yomifold/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public abstract string Id { get; }
    protected virtual bool CacheResponses => true;
    protected virtual ValueTask<string?> Authorize(Uri apiOrigin, string? rejected, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(null);

    protected async Task<ProviderResponse?> Request(string path, CancellationToken cancellationToken, object? payload = null, bool refresh = false)
    {
        var body = payload is null ? null : JsonSerializer.Serialize(payload);
        var key = (path, body);
        if (!refresh && cache.TryGetValue<ProviderResponse>(key, out var cached)) return cached;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await requests.WaitAsync(deadline.Token);
            try
            {
                if (!refresh && cache.TryGetValue<ProviderResponse>(key, out cached)) return cached;
                var now = DateTimeOffset.UtcNow;
                if (cooldown > now) throw new MetadataLookupException($"{Id} is rate limited.", cooldown);
                if (nextRequest > now) await Task.Delay(nextRequest - now, deadline.Token);
                nextRequest = DateTimeOffset.UtcNow.AddSeconds(3);
                var origin = client.BaseAddress!;
                var destination = new Uri(origin, path);
                if (destination.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority))
                    throw new MetadataLookupException($"Invalid {Id} request destination.");
                var token = await Authorize(origin, null, deadline.Token);
                using var first = await Send(destination, body, token, deadline.Token);
                using var retry = first.StatusCode == HttpStatusCode.Unauthorized && token is not null
                    ? await Send(destination, body, await Authorize(origin, token, deadline.Token), deadline.Token)
                    : null;
                var response = retry ?? first;
                if (response.StatusCode == HttpStatusCode.NotFound && body is null) return null;
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    cooldown = response.Headers.RetryAfter?.Date ??
                        DateTimeOffset.UtcNow.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
                    throw new MetadataLookupException($"{Id} is temporarily unavailable.", cooldown);
                }
                if (!response.IsSuccessStatusCode) throw new MetadataLookupException($"{Id} rejected the request.");
                using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token),
                    cancellationToken: deadline.Token);
                var result = new ProviderResponse(json.RootElement.Clone(), DateTimeOffset.UtcNow);
                if (CacheResponses) cache.Set(key, result, new MemoryCacheEntryOptions
                {
                    Size = 512 + 2L * json.RootElement.GetRawText().Length,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15),
                });
                return result;
            }
            finally { requests.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataLookupException($"{Id} timed out.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
        {
            throw new MetadataLookupException($"{Id} returned an unreadable response.");
        }
    }

    private async Task<HttpResponseMessage> Send(Uri destination, string? body, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, destination);
        if (body is not null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request, cancellationToken);
    }

    protected sealed record ProviderResponse(JsonElement Json, DateTimeOffset ObservedAt);
    public virtual void Dispose()
    {
        client.Dispose();
        cache.Dispose();
        requests.Dispose();
    }

    protected CatalogMetadataMatch Candidate(string id, string url, DateTimeOffset observedAt, string title, string[] aliases,
        string? format, string? summary, string? status, int? chapters, int? volumes, int? startYear,
        string? thumbnail, string? large, string[] genres, SeriesTag[] tags, MetadataCredit[] credits,
        IReadOnlyDictionary<string, MetadataSourceIdentity>? upstream = null)
    {
        var origin = new MetadataFieldOrigin(Id, observedAt, id);
        var details = new MetadataDetails(thumbnail, format, null, startYear, null, genres, tags, credits, large);
        var metadata = new SeriesMetadata(title, format?.Equals("doujinshi", StringComparison.OrdinalIgnoreCase) == true ? "doujin" : "manga",
            aliases.FirstOrDefault(), MetadataAgent.PlainDescription(summary), status, chapters, volumes, details)
        {
            AlternateTitles = aliases,
            SavedStaff = credits.Select(credit => new SeriesStaffCredit(credit.Name, credit.Role, origin)).Distinct().ToArray(),
        };
        return new(Id, id, url, metadata, origin, upstream);
    }
}

internal abstract class RemoteMetadataProvider(Uri endpoint, string? localEndpoint)
    : MetadataProviderClient(endpoint, localEndpoint), IRemoteMetadataProvider
{
    public virtual bool IsValidId(string id) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;

    public abstract Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken);
    public Task<CatalogMetadataMatch?> Read(string id, CancellationToken cancellationToken) => ReadListing(id, cancellationToken, false);
    public Task<CatalogMetadataMatch?> ReadForRefresh(string id, CancellationToken cancellationToken, bool refresh) =>
        ReadListing(id, cancellationToken, refresh);
    protected abstract Task<CatalogMetadataMatch?> ReadListing(string id, CancellationToken cancellationToken, bool refresh);
}

internal sealed class MangaUpdatesMetadataProvider(string? localEndpoint) :
    RemoteMetadataProvider(new Uri("https://api.mangaupdates.com/"), localEndpoint)
{
    public override string Id => "mangaupdates";

    public override async Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken)
    {
        var response = await Request("v1/series/search", cancellationToken, new { search = title, perpage = 8 })
            ?? throw new MetadataLookupException("MangaUpdates search is unavailable.");
        return response.Json.RequiredArray("results", Id).EnumerateArray().Take(8)
            .Select(result => Map(result.Get("record"), response.ObservedAt, result.Text("hit_title", 300)))
            .OfType<CatalogMetadataMatch>().ToArray();
    }

    protected override async Task<CatalogMetadataMatch?> ReadListing(string id, CancellationToken cancellationToken, bool refresh)
    {
        id = long.Parse(id, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        var response = await Request($"v1/series/{id}", cancellationToken, refresh: refresh);
        if (response is null) return null;
        var result = Map(response.Json, response.ObservedAt);
        return result?.Id == id ? result : throw new MetadataLookupException("MangaUpdates did not return the requested series.");
    }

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
        var candidate = Candidate(id, series.Link("url") ?? $"https://www.mangaupdates.com/series.html?id={id}", observedAt, title, aliases,
            series.Text("type", 50), series.Text("description", 6000),
            series.Get("completed").ValueKind == JsonValueKind.True ? "FINISHED" : null,
            null, null, series.Number("year", 4000), image.Link("thumb") ?? image.Link("original"),
            image.Link("original"), genres, tags, credits);
        var variants = associated.Select(item => MetadataTitlePreferences.Variant(item.Text("title", 300), item.Text("language", 30)))
            .Append(MetadataTitlePreferences.Variant(title, series.Text("title_language", 30)));
        return candidate with { Metadata = MetadataTitlePreferences.Attach(candidate.Metadata, variants) };
    }
}

internal sealed class MangaBakaMetadataProvider(string? localEndpoint) :
    RemoteMetadataProvider(new Uri("https://api.mangabaka.org/"), localEndpoint)
{
    public override string Id => "mangabaka";

    public override async Task<IReadOnlyList<CatalogMetadataMatch>> Search(string title, CancellationToken cancellationToken)
    {
        var response = await Request($"v2/series/search?limit=8&q={Uri.EscapeDataString(title)}", cancellationToken)
            ?? throw new MetadataLookupException("MangaBaka search is unavailable.");
        return response.Json.RequiredArray("data", Id).EnumerateArray().Take(8)
            .Select(series => Map(series, response.ObservedAt)).OfType<CatalogMetadataMatch>().ToArray();
    }

    protected override async Task<CatalogMetadataMatch?> ReadListing(string id, CancellationToken cancellationToken, bool refresh)
    {
        id = long.Parse(id, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        var response = await Request($"v2/series/{id}?schema=full", cancellationToken, refresh: refresh);
        if (response is null) return null;
        var series = response.Json.Get("data");
        if (series.Identifier("id") == id && series.Text("state", 20) is "merged" or "deleted") return null;
        var result = Map(series, response.ObservedAt);
        return result?.Id == id ? result : throw new MetadataLookupException("MangaBaka did not return the requested series.");
    }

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
        var status = series.Text("status", 30) switch
        {
            "completed" => "FINISHED", "releasing" => "RELEASING", "upcoming" => "NOT_YET_RELEASED",
            "cancelled" => "CANCELLED", "hiatus" => "HIATUS", _ => null,
        };
        var date = series.Get("published").Text("start_date", 30);
        int? year = date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 1000 and <= 4000 ? parsed : null;
        var raw = cover.Get("raw").Link("url") ?? cover.Link("raw");
        var large = cover.Get("x350").Link("x2") ?? cover.Get("x350").Link("x1") ?? cover.Link("x350");
        var thumbnail = cover.Get("x250").Link("x1") ?? cover.Link("x250") ?? large ?? raw;
        var candidate = Candidate(id, series.Link("canonical_url") ?? $"https://mangabaka.org/{id}", observedAt, title, aliases,
            series.Text("type", 50), series.Text("description", 6000), status, series.Number("total_chapters"),
            series.Number("final_volume"), year, thumbnail, raw ?? large, genres, categories, credits, Upstream(series.Get("source")));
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
        return candidate with { Metadata = MetadataTitlePreferences.Attach(candidate.Metadata, variants) };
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

internal static class ProviderJson
{
    internal static JsonElement Get(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) ? field : default;

    internal static IEnumerable<JsonElement> Items(this JsonElement value, string key) =>
        value.Get(key) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().Take(100) : [];

    internal static JsonElement RequiredArray(this JsonElement value, string key, string provider) =>
        value.Get(key) is { ValueKind: JsonValueKind.Array } items ? items :
            throw new MetadataLookupException($"{provider} returned an unexpected result.");

    internal static string? Text(this JsonElement value, string key, int limit) => value.Get(key).TextValue(limit);

    internal static string? TextValue(this JsonElement value, int limit) =>
        value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text
            ? text[..Math.Min(limit, text.Length)] : null;

    internal static int? Number(this JsonElement value, string key, int limit = 100_000)
    {
        var raw = value.Get(key);
        var number = raw.ValueKind == JsonValueKind.Number ? raw.GetRawText() : raw.TextValue(20);
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 && parsed <= limit ? parsed : null;
    }

    internal static string? Identifier(this JsonElement value, string key)
    {
        var raw = value.Get(key);
        var id = raw.ValueKind == JsonValueKind.Number ? raw.GetRawText() : raw.TextValue(32);
        return long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed.ToString(CultureInfo.InvariantCulture) : null;
    }

    internal static string[] Names(this IEnumerable<string?> values, string? except = null) =>
        values.OfType<string>().Where(value => !value.Equals(except, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray();

    internal static string? Link(this JsonElement value, string key) =>
        value.Text(key, 2048) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme == "https" && uri.UserInfo.Length == 0 ? url : null;
}
