using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed class EHentaiClient(string? localEndpoint)
    : MetadataProviderClient(new Uri("https://api.e-hentai.org/"), localEndpoint)
{
    public override string Id => EHentaiProvider.Definition.Id;
    protected override bool CacheResponses => false;

    internal async Task<JsonElement> ReadGallery(long id, string token, CancellationToken cancellationToken)
    {
        var request = new { method = "gdata", gidlist = new object[][] { [id, token] }, @namespace = 1 };
        var response = await Request("api.php", cancellationToken, request)
            ?? throw new MetadataLookupException("E-Hentai gallery metadata is unavailable.");
        return response.Json;
    }
}
