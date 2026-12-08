using System.Text.Json;

namespace MangaOrganizer.Server;

// One shared upstream connection, cache, request gate and cooldown for this
// service. Capability adapters own mapping into their application contracts.
internal sealed class MangaUpdatesClient(string? localEndpoint)
    : ProviderHttpClient(new Uri("https://api.mangaupdates.com/"), localEndpoint, MangaUpdatesProvider.Definition.Id,
        new(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3)))
{
    public override string Id => MangaUpdatesProvider.Definition.Id;

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)> SearchSeries(string title,
        CancellationToken cancellationToken, ProviderRequestPriority priority)
    {
        var response = await Request("v1/series/search", cancellationToken, new { search = title, perpage = 8 }, priority: priority)
            ?? throw new MetadataLookupException("MangaUpdates search is unavailable.");
        return (response.Json, response.ObservedAt);
    }

    internal async Task<(JsonElement Json, DateTimeOffset ObservedAt)?> ReadSeries(string id,
        CancellationToken cancellationToken, bool refresh,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var response = await Request($"v1/series/{id}", cancellationToken, refresh: refresh, priority: priority);
        return response is null ? null : (response.Json, response.ObservedAt);
    }
}
