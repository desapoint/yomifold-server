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
