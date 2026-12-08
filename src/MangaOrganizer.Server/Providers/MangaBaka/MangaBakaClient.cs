using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class MangaBakaClient(string? localEndpoint)
    : ProviderHttpClient(new Uri("https://api.mangabaka.org/"), localEndpoint, MangaBakaProvider.Definition.Id,
        new(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3)))
{
    public override string Id => MangaBakaProvider.Definition.Id;

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)> SearchSeries(string title,
        CancellationToken cancellationToken, ProviderRequestPriority priority)
    {
        var response = await Request($"v2/series/search?limit=8&q={Uri.EscapeDataString(title)}", cancellationToken, priority: priority)
            ?? throw new MetadataLookupException("MangaBaka search is unavailable.");
        return (response.Json, response.ObservedAt);
    }

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)?> ReadSeries(string id,
        CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var response = await Request($"v2/series/{id}?schema=full", cancellationToken, refresh: refresh, priority: priority);
        return response is null ? null : (response.Json, response.ObservedAt);
    }
}
