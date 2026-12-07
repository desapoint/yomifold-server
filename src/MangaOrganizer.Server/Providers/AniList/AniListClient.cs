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
    private static readonly TimeSpan MinimumRequestSpacing = TimeSpan.FromSeconds(3);
    private readonly SemaphoreSlim requestGate = new(1);
    private int interactiveRequests;
    private DateTimeOffset rateLimitUntil;
    private DateTimeOffset nextRequestAt;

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
            Timeout = TimeSpan.FromSeconds(12),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MangaOrganizer/0.1");
    }

    public void Dispose()
    {
        client.Dispose();
        requestGate.Dispose();
    }

    // Preserve the existing artwork transport and loopback fixture behavior
    // until artwork is extracted into an independent capability.
    internal Task<HttpResponseMessage> GetArtwork(Uri asset, CancellationToken cancellationToken)
    {
        var url = endpoint.IsLoopback
            ? new UriBuilder(endpoint) { Path = asset.AbsolutePath, Query = asset.Query }.Uri
            : asset;
        return client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    internal async Task<MetadataData?> Request(string query, object variables, CancellationToken cancellationToken, bool queued = false)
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
