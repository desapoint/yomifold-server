using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MangaOrganizer.Server;

// GraphQL transport shared by AniList capability adapters. Interactive requests
// retain priority over queued lookups and use the original rate-limit gate.
internal sealed class AniListClient : IDisposable
{
    private readonly HttpClient client;
    private readonly Uri endpoint;
    private readonly ProviderRequestFlights<string, MetadataData?> flights = new();
    private readonly ProviderRequestScheduler requests = new(AniListProvider.Definition.Id,
        new(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3)));

    public AniListClient(string? localEndpoint)
    {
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
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MangaOrganizer/0.1");
    }

    public void Dispose()
    {
        client.Dispose();
        requests.Dispose();
    }

    internal async Task<MetadataData?> Request(string query, object variables, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var payload = JsonSerializer.Serialize(new { query, variables });
        return await requests.RunOperationAsync(priority, cancellationToken, subscriber =>
            flights.RunAsync(payload, priority, subscriber, async (demand, overall) =>
            {
                using var lease = await requests.EnterRequestAsync(demand, overall);
                return await requests.ExecuteAsync(overall, network => SendRequest(payload, network));
            }));
    }

    private async Task<MetadataData?> SendRequest(string payload, CancellationToken cancellationToken)
    {
        try
        {
            using var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(payload));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await client.PostAsync(endpoint, content, cancellationToken);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                throw requests.RateLimited(response.Headers.RetryAfter);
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
        catch (Exception error) when (error is HttpRequestException or JsonException)
        {
            throw new MetadataLookupException("The metadata provider could not be reached. Try again or enter details manually.");
        }
    }

    internal sealed record MetadataResponse(MetadataData? Data);
    internal sealed record MetadataData(ProviderPage? Page, ProviderMedia? Media);
    internal sealed record ProviderPage(ProviderMedia?[]? Media);
    internal sealed record ProviderMedia(int Id, ProviderTitle? Title, string? Description, string? Status, int? Chapters,
        int? Volumes, ProviderTag?[]? Tags, string?[]? Genres, string? Format, string? CountryOfOrigin, ProviderDate? StartDate,
        ProviderDate? EndDate, ProviderCover? CoverImage, ProviderStaff? Staff, string?[]? Synonyms, int? IdMal);
    internal sealed record ProviderTitle(string? English, string? Romaji, string? Native);
    internal sealed record ProviderTag(string? Name, bool? IsMediaSpoiler, bool? IsGeneralSpoiler);
    internal sealed record ProviderDate(int? Year);
    internal sealed record ProviderCover(string? Medium, string? Large, string? ExtraLarge);
    internal sealed record ProviderStaff(ProviderCredit?[]? Edges);
    internal sealed record ProviderCredit(string? Role, ProviderPerson? Node);
    internal sealed record ProviderPerson(ProviderName? Name);
    internal sealed record ProviderName(string? Full);
}
