using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class MangaBakaClient(string? localEndpoint)
    : MetadataProviderClient(new Uri("https://api.mangabaka.org/"), localEndpoint)
{
    public override string Id => MangaBakaProvider.Definition.Id;

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)> SearchSeries(string title,
        CancellationToken cancellationToken)
    {
        var response = await Request($"v2/series/search?limit=8&q={Uri.EscapeDataString(title)}", cancellationToken)
            ?? throw new MetadataLookupException("MangaBaka search is unavailable.");
        return (response.Json, response.ObservedAt);
    }

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)?> ReadSeries(string id,
        CancellationToken cancellationToken, bool refresh)
    {
        var response = await Request($"v2/series/{id}?schema=full", cancellationToken, refresh: refresh);
        return response is null ? null : (response.Json, response.ObservedAt);
    }
}
