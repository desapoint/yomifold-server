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
    private string? accessToken;
    private string? refreshToken;
    private DateTimeOffset expires;
    private DateTimeOffset retryAt;

    // The provider transport serializes requests, including token exchanges.
    internal async ValueTask<string?> Authorize(Uri apiOrigin, string? rejected, CancellationToken cancellationToken)
    {
        if (new[] { username, password, clientId, clientSecret }.All(string.IsNullOrEmpty)) return null;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) ||
            string.IsNullOrWhiteSpace(clientId) || string.IsNullOrEmpty(clientSecret))
            throw new MetadataLookupException("Configure all four MangaDex personal-client credentials.", kind: "authentication");

        var now = DateTimeOffset.UtcNow;
        if (accessToken is not null && accessToken != rejected && now < expires) return accessToken;
        if (now < retryAt) throw new MetadataLookupException("MangaDex authentication is temporarily unavailable.", retryAt, kind: "authentication");

        // A loopback provider override keeps its fixture tokens and credentials on the same machine.
        var endpoint = apiOrigin.IsLoopback ? new Uri(apiOrigin, TokenPath) : AuthEndpoint;
        if (refreshToken is { } existing && await Exchange(endpoint, new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = existing,
            }, cancellationToken)) return accessToken;
        refreshToken = null;
        if (!await Exchange(endpoint, new()
            {
                ["grant_type"] = "password",
                ["username"] = username!,
                ["password"] = password!,
            }, cancellationToken))
        {
            retryAt = now.AddMinutes(5);
            throw new MetadataLookupException("MangaDex rejected the personal-client credentials. Check the server configuration.", kind: "authentication");
        }
        return accessToken;
    }

    private async Task<bool> Exchange(Uri endpoint, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        form["client_id"] = clientId!;
        form["client_secret"] = clientSecret!;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.UserAgent.ParseAdd("Yomifold/1.0");
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var now = DateTimeOffset.UtcNow;
            retryAt = response.Headers.RetryAfter?.Date ?? now.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
            throw new MetadataLookupException("MangaDex is temporarily limiting authentication.", retryAt, kind: "rate-limited");
        }
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            retryAt = DateTimeOffset.UtcNow.AddMinutes(5);
            throw new MetadataLookupException("MangaDex refused personal-client authentication.", kind: "authentication");
        }
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.BadRequest)
            throw new MetadataLookupException("MangaDex authentication is unavailable.", kind: "authentication");

        using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        if (!response.IsSuccessStatusCode)
        {
            if (body.RootElement.Text("error", 50) == "invalid_grant") return false;
            retryAt = DateTimeOffset.UtcNow.AddMinutes(5);
            throw new MetadataLookupException("MangaDex rejected the personal-client configuration.", kind: "authentication");
        }
        if (body.RootElement.Text("access_token", 8192) is not { } token ||
            token.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            throw new MetadataLookupException("MangaDex returned an invalid access token.", kind: "authentication");

        var lifetime = body.RootElement.Number("expires_in", 86_400) ?? 900;
        expires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, lifetime - 30));
        accessToken = token;
        refreshToken = body.RootElement.Text("refresh_token", 8192) ?? refreshToken;
        return true;
    }

    public void Dispose() => http.Dispose();
}
