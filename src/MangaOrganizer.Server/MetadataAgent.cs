using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal sealed record MetadataMatch(int ProviderId, string Title, string? AlternateTitle, string Kind,
    string? Summary, string? Status, int? TotalChapters, int? TotalVolumes, MetadataDetails ProviderDetails)
{
    public MetadataTitleVariant[]? TitleVariants { get; init; }
    public string[] AlternateTitles { get; init; } = AlternateTitle is null ? [] : [AlternateTitle];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SummaryMarkup { get; init; }
    public string ProviderUrl => MetadataAgent.ListingUrl(ProviderId);
    public Dictionary<string, MetadataSourceIdentity>? Upstream { get; init; }
    [JsonIgnore]
    public IEnumerable<string> LookupTitles => AlternateTitles.Prepend(Title);

    internal SeriesMetadata ToMetadata() => MetadataTitlePreferences.Attach(new SeriesMetadata(Title, Kind, AlternateTitle, Summary,
        Status, TotalChapters, TotalVolumes, ProviderDetails)
        { AlternateTitles = AlternateTitles, SummaryMarkup = SummaryMarkup, ProviderIdentities = Upstream }, TitleVariants ?? []);
}

internal sealed record MetadataDetails(string? CoverUrl, string? Format, string? CountryOfOrigin, int? StartYear, int? EndYear,
    string[] Genres, SeriesTag[] Tags, MetadataCredit[] Credits,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoverLargeUrl = null,
    string? CoverIntermediateUrl = null);
internal sealed record MetadataCredit(string Name, string? Role);
internal sealed record AniListReleaseProgress(int ProviderId, string? Status, int? TotalChapters, int? TotalVolumes);

internal sealed class MetadataLookupException(string message, DateTimeOffset? retryAt = null) : Exception(message)
{
    public DateTimeOffset? RetryAt => retryAt;
}

internal sealed partial class MetadataAgent : IDisposable
{
    private const string MediaFields = """
        id idMal title { english romaji native } synonyms description(asHtml:true) status chapters volumes
        coverImage { medium large extraLarge } format countryOfOrigin startDate { year } endDate { year }
        genres tags { name isMediaSpoiler isGeneralSpoiler }
        staff(page:1,perPage:12) { edges { role node { name { full } } } }
        """;
    private const string SearchQuery = "query($title:String!){Page(page:1,perPage:8){media(search:$title,type:MANGA){" + MediaFields + "}}}";
    private readonly HttpClient client;
    private readonly ILogger<MetadataAgent> logger;
    private readonly Uri endpoint;
    private static readonly TimeSpan MinimumRequestSpacing = TimeSpan.FromSeconds(3);
    private readonly SemaphoreSlim requestGate = new(1);
    private int interactiveRequests;
    private DateTimeOffset rateLimitUntil;
    private DateTimeOffset nextRequestAt;

    public MetadataAgent(string? localEndpoint, ILogger<MetadataAgent> logger)
    {
        this.logger = logger;
        endpoint = new Uri("https://graphql.anilist.co");
        if (!string.IsNullOrEmpty(localEndpoint))
        {
            if (!Uri.TryCreate(localEndpoint, UriKind.Absolute, out var local) || !local.IsLoopback ||
                local.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(local.UserInfo))
            {
                throw new InvalidOperationException("The metadata service override must be a loopback HTTP(S) endpoint.");
            }
            endpoint = local;
        }

        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(12),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MangaOrganizer/0.1");
    }

    public async Task<IReadOnlyList<MetadataMatch>> Search(string title, CancellationToken cancellationToken) =>
        ReadMatches(await Request(SearchQuery, new { title }, cancellationToken));

    public async Task<IReadOnlyList<MetadataMatch>?> SearchQueued(string title, CancellationToken cancellationToken) =>
        await Request(SearchQuery, new { title }, cancellationToken, queued: true) is { } data ? ReadMatches(data) : null;

    private static MetadataMatch[] ReadMatches(MetadataData? data) =>
        (data?.Page?.Media ?? []).OfType<ProviderMedia>().Select(ToMatch).OfType<MetadataMatch>().ToArray();

    public async Task<MetadataMatch?> Read(int id, CancellationToken cancellationToken)
    {
        var query = "query($id:Int!){Media(id:$id,type:MANGA){" + MediaFields + "}}";
        var data = await Request(query, new { id }, cancellationToken);
        return data?.Media is { } media ? ToMatch(media) : null;
    }

    public async Task<AniListReleaseProgress?> ReadReleaseProgress(int id, CancellationToken cancellationToken)
    {
        const string query = "query($id:Int!){Media(id:$id,type:MANGA){id status chapters volumes}}";
        var data = await Request(query, new { id }, cancellationToken);
        return data?.Media is { } media && media.Id == id
            ? new(id, Truncate(media.Status, 40), ValidTotal(media.Chapters), ValidTotal(media.Volumes)) : null;
    }

    public void Dispose()
    {
        client.Dispose();
        requestGate.Dispose();
        providerArtwork.Dispose();
        artworkRequests.Dispose();
    }

    public static string ListingUrl(int id) => $"https://anilist.co/manga/{id}";

    private async Task<MetadataData?> Request(string query, object variables, CancellationToken cancellationToken, bool queued = false)
    {
        if (!queued) Interlocked.Increment(ref interactiveRequests);
        try
        {
            if (queued)
            {
                if (Volatile.Read(ref interactiveRequests) != 0 || !await requestGate.WaitAsync(0, cancellationToken))
                    return null;
            }
            else
            {
                await requestGate.WaitAsync(cancellationToken);
            }

            try
            {
                if (queued && Volatile.Read(ref interactiveRequests) != 0) return null;
                var now = DateTimeOffset.UtcNow;
                if (rateLimitUntil > now)
                    throw RateLimited(rateLimitUntil);
                var wait = nextRequestAt - now;
                if (wait > TimeSpan.Zero)
                {
                    if (queued) return null;
                    await Task.Delay(wait, cancellationToken);
                }
                nextRequestAt = DateTimeOffset.UtcNow + MinimumRequestSpacing;
                return await SendRequest(query, variables, cancellationToken);
            }
            finally
            {
                requestGate.Release();
            }
        }
        finally
        {
            if (!queued) Interlocked.Decrement(ref interactiveRequests);
        }
    }

    private async Task<MetadataData?> SendRequest(string query, object variables, CancellationToken cancellationToken)
    {
        try
        {
            using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { query, variables }));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await client.PostAsync(endpoint, content, cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var now = DateTimeOffset.UtcNow;
                var retry = response.Headers.RetryAfter;
                var resume = retry?.Date ?? now.Add(retry?.Delta ?? TimeSpan.FromSeconds(60));
                if (resume <= now) resume = now.AddSeconds(3);
                rateLimitUntil = resume;
                throw RateLimited(resume);
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new MetadataLookupException("The metadata provider is unavailable. You can enter details manually.");
            }

            var body = await response.Content.ReadFromJsonAsync<MetadataResponse>(cancellationToken);
            if (body?.Data is null)
            {
                throw new MetadataLookupException("The metadata provider did not return a usable result.");
            }

            return body.Data;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new MetadataLookupException("The metadata provider could not be reached. Try again or enter details manually.");
        }
    }

    private static MetadataLookupException RateLimited(DateTimeOffset retryAt) =>
        new("AniList is rate-limiting requests. Queued lookups will retry later.", retryAt);

    private static MetadataMatch? ToMatch(ProviderMedia media)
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
        var intermediate = CoverUrl(media.CoverImage?.Large);
        var largerCover = CoverUrl(media.CoverImage?.ExtraLarge) ?? intermediate;
        var thumbnail = CoverUrl(media.CoverImage?.Medium) ?? intermediate ?? largerCover;
        var details = new MetadataDetails(thumbnail, Truncate(media.Format, 40), country,
            ValidYear(media.StartDate), ValidYear(media.EndDate), genres, tags, credits,
            largerCover != thumbnail ? largerCover : null,
            intermediate != largerCover && intermediate != thumbnail ? intermediate : null);
        var alternates = titles.Skip(1).Concat((media.Synonyms ?? []).Take(24).Select(value => Truncate(value, 300)).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(value => !string.Equals(value, titles[0], StringComparison.OrdinalIgnoreCase)).ToArray();
        return new MetadataMatch(media.Id, titles[0], alternates.FirstOrDefault(), doujin ? "doujin" : "manga",
            Truncate(PlainDescription(media.Description), 6000), Truncate(media.Status, 40), ValidTotal(media.Chapters), ValidTotal(media.Volumes), details)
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

    internal static string? PlainDescription(string? value)
    {
        if (value is null) return null;
        var text = WebUtility.HtmlDecode(value);
        text = DescriptionBreaks().Replace(text, "\n");
        return DescriptionFormatting().Replace(text, "").Trim();
    }

    [GeneratedRegex(@"<br\s*/?>|</(?:p|li|div)\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionBreaks();

    [GeneratedRegex(@"</?(?:p|i|b|em|strong|u|s|del|sup|sub|ol|ul|li|div|blockquote|a)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionFormatting();

    private static string? Language(string? country) => country switch
    {
        "JP" => "ja", "KR" => "ko", "CN" or "TW" or "HK" => "zh", _ => null,
    };

    internal static string? CoverUrl(string? value)
    {
        return value is { Length: <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var url) &&
            url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
            url.Host is "s4.anilist.co" or "s3.anilist.co" &&
            url.AbsolutePath.StartsWith("/file/anilistcdn/media/manga/cover/", StringComparison.Ordinal)
            ? url.AbsoluteUri : null;
    }

    private static string? Truncate(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text[..Math.Min(text.Length, maximum)];
    }

    private static int? ValidTotal(int? value) => value is > 0 and <= 100_000 ? value : null;
    private static int? ValidYear(ProviderDate? value) => value?.Year is > 0 and <= 9999 ? value.Year : null;

    private sealed record MetadataResponse(MetadataData? Data);
    private sealed record MetadataData(ProviderPage? Page, ProviderMedia? Media);
    private sealed record ProviderPage(ProviderMedia?[]? Media);
    private sealed record ProviderMedia(int Id, ProviderTitle? Title, string? Description, string? Status, int? Chapters,
        int? Volumes, ProviderTag?[]? Tags, string?[]? Genres, string? Format, string? CountryOfOrigin, ProviderDate? StartDate,
        ProviderDate? EndDate, ProviderCover? CoverImage, ProviderStaff? Staff, string?[]? Synonyms, int? IdMal);
    private sealed record ProviderTitle(string? English, string? Romaji, string? Native);
    private sealed record ProviderTag(string? Name, bool? IsMediaSpoiler, bool? IsGeneralSpoiler);
    private sealed record ProviderDate(int? Year);
    private sealed record ProviderCover(string? Medium, string? Large, string? ExtraLarge);
    private sealed record ProviderStaff(ProviderCredit?[]? Edges);
    private sealed record ProviderCredit(string? Role, ProviderPerson? Node);
    private sealed record ProviderPerson(ProviderName? Name);
    private sealed record ProviderName(string? Full);
}
