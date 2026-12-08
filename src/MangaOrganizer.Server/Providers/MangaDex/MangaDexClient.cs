using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class MangaDexClient(string? localEndpoint, MangaDexPersonalClient personalClient)
    : ProviderHttpClient(new Uri("https://api.mangadex.org/"), localEndpoint, MangaDexProvider.Definition.Id,
        new(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3)))
{
    private const string Includes = "includes%5B%5D=author&includes%5B%5D=artist&includes%5B%5D=cover_art";

    public override string Id => MangaDexProvider.Definition.Id;
    protected override ValueTask<string?> Authorize(Uri apiOrigin, CancellationToken cancellationToken, ProviderRequestDemand demand) =>
        personalClient.Authorize(apiOrigin, cancellationToken, demand);
    protected override void RejectAuthorization(string token) => personalClient.Reject(token);
    protected override bool IsAuthorizationCurrent(string? token) => personalClient.IsCurrent(token);

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)> SearchSeries(string title,
        CancellationToken cancellationToken, ProviderRequestPriority priority)
    {
        var response = await Request($"manga?limit=8&title={Uri.EscapeDataString(title)}&{Includes}", cancellationToken, priority: priority)
            ?? throw new MetadataLookupException("MangaDex search is unavailable.");
        return (response.Json, response.ObservedAt);
    }

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)?> ReadSeries(string id,
        CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var response = await Request($"manga/{id}?{Includes}", cancellationToken, refresh: refresh, priority: priority);
        return response is null ? null : (response.Json, response.ObservedAt);
    }

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)?> ReadSummary(string id,
        CancellationToken cancellationToken, ProviderRequestPriority priority)
    {
        // No expanded author, artist or cover relationships, and no cover
        // fallback request. A cached full listing can satisfy the same fields.
        var response = CachedGet($"manga/{id}?{Includes}") ?? await Request($"manga/{id}", cancellationToken, priority: priority);
        return response is null ? null : (response.Json, response.ObservedAt);
    }

    internal string? CachedCover(string mangaId, JsonElement relationship)
    {
        var filename = relationship.Get("attributes").Text("fileName", 200);
        if (!IsCoverFilename(filename) && ResourceId(relationship) is { } coverId &&
            CachedGet($"cover/{coverId}") is { } response)
            filename = CoverFilename(response.Json, coverId);
        return CoverUrl(mangaId, filename);
    }

    private static string? CoverFilename(JsonElement response, string coverId)
    {
        var cover = response.Get("data");
        return ResourceId(cover) == coverId && cover.Text("type", 20) == "cover_art"
            ? cover.Get("attributes").Text("fileName", 200) : null;
    }

    private static string? CoverUrl(string mangaId, string? filename) =>
        IsCoverFilename(filename) ? $"https://uploads.mangadex.org/covers/{mangaId}/{filename}" : null;

    internal async Task<string?> ReadCover(string mangaId, JsonElement relationship, CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var filename = relationship.Get("attributes").Text("fileName", 200);
        if (!IsCoverFilename(filename) && ResourceId(relationship) is { } coverId)
        {
            try
            {
                var response = await Request($"cover/{coverId}", cancellationToken, refresh: refresh, priority: priority);
                if (response is not null) filename = CoverFilename(response.Json, coverId);
            }
            catch (MetadataLookupException)
            {
                // The listing is usable when its optional cover lookup is unavailable.
            }
            catch (ProviderRequestDeferredException)
            {
                // Optional enrichment must not defer the metadata lookup itself.
            }
        }
        return CoverUrl(mangaId, filename);
    }

    internal static bool IsCoverFilename(string? filename) => filename is { Length: > 0 and <= 200 } &&
        filename[0] != '.' && !filename.Contains("..", StringComparison.Ordinal) &&
        filename.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_') &&
        Path.GetExtension(filename).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp";

    internal static string? ResourceId(JsonElement item) =>
        Guid.TryParseExact(item.Text("id", 36), "D", out var id) && id != Guid.Empty ? id.ToString("D") : null;
}
