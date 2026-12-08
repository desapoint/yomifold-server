using System.Net;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class MangaDexPersonalClient(string? username, string? password, string? clientId, string? clientSecret) : IDisposable
{
    private const string TokenPath = "/realms/mangadex/protocol/openid-connect/token";
    private static readonly Uri AuthEndpoint = new("https://auth.mangadex.org" + TokenPath);
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 64 * 1024,
    };
    // Authentication has its own host policy. The token state is immutable
    // for lock-free cache hits; refresh credentials are only accessed under
    // the authentication scheduler's gate.
    private readonly ProviderRequestScheduler requests = new("MangaDex authentication",
        new(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3),
            ExecutionBudget: ProviderRequestTimeouts.AuthenticationExecution));
    private sealed record Access(string Token, DateTimeOffset Expires);
    private Access? access;
    private string? refreshToken;
    private DateTimeOffset retryAt;

    private string? CurrentToken()
    {
        var current = Volatile.Read(ref access);
        return current is not null && DateTimeOffset.UtcNow < current.Expires ? current.Token : null;
    }

    internal bool IsCurrent(string? token) => token is null || CurrentToken() == token;

    internal void Reject(string token)
    {
        // Another request may already have renewed the rejected token.
        // Never invalidate that newer token.
        while (Volatile.Read(ref access) is { } current && current.Token == token)
            if (ReferenceEquals(Interlocked.CompareExchange(ref access, null, current), current)) return;
    }

    internal async ValueTask<string?> Authorize(Uri apiOrigin, CancellationToken cancellationToken, ProviderRequestDemand demand)
    {
        if (new[] { username, password, clientId, clientSecret }.All(string.IsNullOrEmpty)) return null;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) ||
            string.IsNullOrWhiteSpace(clientId) || string.IsNullOrEmpty(clientSecret))
            throw new MetadataLookupException("Configure all four MangaDex personal-client credentials.", kind: "authentication");

        cancellationToken.ThrowIfCancellationRequested();
        if (CurrentToken() is { } token) return token;
        // A loopback override keeps fixture tokens and credentials local.
        var endpoint = apiOrigin.IsLoopback ? new Uri(apiOrigin, TokenPath) : AuthEndpoint;
        return await requests.RunOperationAsync<string?>(demand.Priority, cancellationToken, async overall =>
        {
            try
            {
                // Refresh and password fallback are individual exchanges.
                // Release the gate between them so explicit actions can win.
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    string? cached = null;
                    using var lease = await requests.EnterRequestAsync(demand, overall,
                        cacheReady: () =>
                        {
                            cached = CurrentToken();
                            if (cached is not null) return true;
                            if (DateTimeOffset.UtcNow < retryAt)
                                throw new MetadataLookupException("MangaDex authentication is temporarily unavailable.", retryAt, kind: "authentication");
                            return false;
                        });
                    if (cached is not null) return cached;
                    var existing = refreshToken;
                    var form = existing is not null ? new Dictionary<string, string>
                    {
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = existing,
                    } : new Dictionary<string, string>
                    {
                        ["grant_type"] = "password",
                        ["username"] = username!,
                        ["password"] = password!,
                    };
                    if (await requests.ExecuteAsync(overall, network => Exchange(endpoint, form, network)))
                        return Volatile.Read(ref access)?.Token ??
                            throw new MetadataLookupException("MangaDex returned no usable access token.", kind: "authentication");
                    if (existing is not null)
                    {
                        refreshToken = null;
                        continue;
                    }
                    retryAt = DateTimeOffset.UtcNow.AddMinutes(5);
                    throw new MetadataLookupException("MangaDex rejected the personal-client credentials. Check the server configuration.",
                        retryAt, kind: "authentication");
                }
                throw new MetadataLookupException("MangaDex authentication failed.", kind: "authentication");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
            {
                throw new MetadataLookupException("MangaDex authentication is unavailable.", kind: "authentication");
            }
        });
    }

    private async Task<bool> Exchange(Uri endpoint, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        form["client_id"] = clientId!;
        form["client_secret"] = clientSecret!;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.UserAgent.ParseAdd("Yomifold/1.0");
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw requests.RateLimited(response.Headers.RetryAfter);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            retryAt = DateTimeOffset.UtcNow.AddMinutes(5);
            throw new MetadataLookupException("MangaDex refused personal-client authentication.", retryAt, kind: "authentication");
        }
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.BadRequest)
            throw new MetadataLookupException("MangaDex authentication is unavailable.", kind: "authentication");

        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (body.RootElement.Text("error", 50) == "invalid_grant") return false;
            retryAt = DateTimeOffset.UtcNow.AddMinutes(5);
            throw new MetadataLookupException("MangaDex rejected the personal-client configuration.", retryAt, kind: "authentication");
        }
        if (body.RootElement.Text("access_token", 8192) is not { } token ||
            token.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            throw new MetadataLookupException("MangaDex returned an invalid access token.", kind: "authentication");

        var lifetime = body.RootElement.Number("expires_in", 86_400) ?? 900;
        refreshToken = body.RootElement.Text("refresh_token", 8192) ?? refreshToken;
        if (lifetime <= 0) throw new MetadataLookupException("MangaDex returned an expired access token.", kind: "authentication");
        Volatile.Write(ref access, new Access(token, DateTimeOffset.UtcNow.AddSeconds(lifetime - Math.Min(30, lifetime / 2))));
        return true;
    }

    public void Dispose()
    {
        http.Dispose();
        requests.Dispose();
    }
}
