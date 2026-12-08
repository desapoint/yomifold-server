using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal abstract class ProviderHttpClient : IDisposable
{
    private readonly HttpClient client;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 8 * 1024 * 1024 });
    private readonly ProviderRequestScheduler requests;
    private readonly ProviderRequestFlights<(string Path, string? Body, bool Refresh), ProviderResponse?> flights = new();

    protected ProviderHttpClient(Uri endpoint, string? localEndpoint, string provider, ProviderRequestPolicy policy)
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
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 2 * 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Yomifold/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        requests = new(provider, policy);
    }

    public abstract string Id { get; }
    protected virtual bool CacheResponses => true;
    protected virtual ValueTask<string?> Authorize(Uri apiOrigin, CancellationToken cancellationToken, ProviderRequestDemand demand) =>
        ValueTask.FromResult<string?>(null);
    protected virtual void RejectAuthorization(string token) { }
    protected virtual bool IsAuthorizationCurrent(string? token) => true;

    protected ProviderResponse? CachedGet(string path) =>
        cache.TryGetValue<ProviderResponse>((path, (string?)null), out var result) ? result : null;

    protected async Task<ProviderResponse?> Request(string path, CancellationToken cancellationToken, object? payload = null,
        bool refresh = false, ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = payload is null ? null : JsonSerializer.Serialize(payload);
        var key = (path, body);
        if (!refresh && cache.TryGetValue<ProviderResponse>(key, out var hit)) return hit;
        // Explicit refreshes coalesce with other refreshes, never with an
        // ordinary cached read. Payload is part of the identity (read-only POSTs).
        return await requests.RunOperationAsync(priority, cancellationToken, subscriber =>
            flights.RunAsync((path, body, refresh), priority, subscriber, async (demand, overall) =>
        {
            ProviderResponse? cached = null;
            try
            {
                var origin = client.BaseAddress!;
                var destination = new Uri(origin, path);
                if (destination.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority))
                    throw new MetadataLookupException($"Invalid {Id} request destination.");
                var authorizationChanges = 0;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    if (attempt == 0 && !refresh && cache.TryGetValue<ProviderResponse>(key, out cached)) return cached;
                    // Authentication owns a separate prioritized scheduler. Never hold
                    // the metadata API gate while waiting for or exchanging a token.
                    string? token;
                    try { token = await Authorize(origin, overall, demand); }
                    catch (MetadataLookupException) when (!refresh && cache.TryGetValue<ProviderResponse>(key, out cached))
                    {
                        return cached;
                    }
                    var cacheHit = false;
                    var authorizationChanged = false;
                    using var lease = await requests.EnterRequestAsync(demand, overall, cacheReady: () =>
                    {
                        cacheHit = !refresh && cache.TryGetValue<ProviderResponse>(key, out cached);
                        if (cacheHit) return true;
                        authorizationChanged = !IsAuthorizationCurrent(token);
                        return authorizationChanged;
                    });
                    if (cacheHit) return cached;
                    // Another request may have rejected this token while we were
                    // waiting for the API gate. Do not reserve a slot or send it.
                    if (authorizationChanged)
                    {
                        if (++authorizationChanges >= 3)
                            throw new MetadataLookupException($"{Id} credentials changed during scheduling.", kind: "authentication");
                        attempt--;
                        continue;
                    }
                    var result = await requests.ExecuteAsync<(bool Retry, ProviderResponse? Value)>(overall, async network =>
                    {
                        using var response = await Send(destination, body, token, network);
                        if (response.StatusCode == HttpStatusCode.Unauthorized && token is not null)
                        {
                            // Invalidate only the rejected token, without performing network
                            // work inside the metadata gate. Retry after both gates are released.
                            RejectAuthorization(token);
                            if (attempt == 0) return (true, null);
                            throw new MetadataLookupException($"{Id} rejected authentication.", kind: "authentication");
                        }
                        if (response.StatusCode == HttpStatusCode.NotFound && body is null) return (false, null);
                        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                            throw requests.RateLimited(response.Headers.RetryAfter);
                        if (!response.IsSuccessStatusCode) throw new MetadataLookupException($"{Id} rejected the request.");
                        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(network),
                            cancellationToken: network);
                        var value = new ProviderResponse(json.RootElement.Clone(), DateTimeOffset.UtcNow);
                        if (CacheResponses) cache.Set(key, value, new MemoryCacheEntryOptions
                        {
                            Size = 512 + 2L * json.RootElement.GetRawText().Length,
                            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15),
                        });
                        return (false, value);
                    });
                    if (!result.Retry) return result.Value;
                }
                throw new MetadataLookupException($"{Id} rejected the request.");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
            {
                throw new MetadataLookupException($"{Id} returned an unreadable response.");
            }
        }));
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
}
