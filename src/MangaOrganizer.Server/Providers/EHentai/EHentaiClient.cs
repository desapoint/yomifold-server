using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class EHentaiClient(string? localEndpoint)
    : ProviderHttpClient(new Uri("https://api.e-hentai.org/"), localEndpoint, EHentaiProvider.Definition.Id,
        new(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3)))
{
    public override string Id => EHentaiProvider.Definition.Id;
    protected override bool CacheResponses => false;

    internal async Task<JsonElement> ReadGallery(long id, string token, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var request = new { method = "gdata", gidlist = new object[][] { [id, token] }, @namespace = 1 };
        var response = await Request("api.php", cancellationToken, request, priority: priority)
            ?? throw new MetadataLookupException("E-Hentai gallery metadata is unavailable.");
        return response.Json;
    }
}
