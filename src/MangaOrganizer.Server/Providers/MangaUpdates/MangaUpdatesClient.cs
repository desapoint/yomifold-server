using System.Text.Json;

namespace MangaOrganizer.Server;

// One shared upstream connection, cache, request gate and cooldown for this
// service. Capability adapters own mapping into their application contracts.
internal sealed class MangaUpdatesClient(string? localEndpoint)
    : MetadataProviderClient(new Uri("https://api.mangaupdates.com/"), localEndpoint)
{
    public override string Id => MangaUpdatesProvider.Definition.Id;

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)> SearchSeries(string title,
        CancellationToken cancellationToken)
    {
        var response = await Request("v1/series/search", cancellationToken, new { search = title, perpage = 8 })
            ?? throw new MetadataLookupException("MangaUpdates search is unavailable.");
        return (response.Json, response.ObservedAt);
    }

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)?> ReadSeries(string id,
        CancellationToken cancellationToken, bool refresh)
    {
        var response = await Request($"v1/series/{id}", cancellationToken, refresh: refresh);
        return response is null ? null : (response.Json, response.ObservedAt);
    }
}
