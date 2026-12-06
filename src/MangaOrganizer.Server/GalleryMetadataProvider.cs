using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record GalleryMetadata(string Title, string? AlternateTitle, string? Category, string[] Tags);

internal sealed partial class GalleryMetadataProvider(string? localEndpoint) :
    MetadataProviderClient(new Uri("https://api.e-hentai.org/"), localEndpoint)
{
    public override string Id => "e-hentai";
    protected override bool CacheResponses => false;

    internal static bool TryReadGalleryLink(string? input, out long id, out string token)
    {
        id = 0;
        token = "";
        if (input is not { Length: > 0 and <= 240 } || !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps || url.Host is not ("e-hentai.org" or "www.e-hentai.org")
            || !url.IsDefaultPort || url.UserInfo.Length != 0) return false;
        var path = GalleryPath().Match(url.AbsolutePath);
        if (!path.Success || !long.TryParse(path.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return false;
        token = path.Groups[2].Value.ToLowerInvariant();
        return true;
    }

    public async Task<GalleryMetadata?> ReadGallery(long id, string token, CancellationToken cancellationToken)
    {
        var request = new { method = "gdata", gidlist = new object[][] { [id, token] }, @namespace = 1 };
        var response = await Request("api.php", cancellationToken, request)
            ?? throw new MetadataLookupException("E-Hentai gallery metadata is unavailable.");
        var results = response.Json.RequiredArray("gmetadata", Id);
        var gallery = results.EnumerateArray().FirstOrDefault();
        if (gallery.Identifier("gid") != id.ToString(CultureInfo.InvariantCulture))
            throw new MetadataLookupException("E-Hentai did not return the requested gallery.");
        if (gallery.Text("error", 300) is not null || gallery.Get("expunged").ValueKind == JsonValueKind.True)
            return null;
        if (!string.Equals(gallery.Text("token", 20), token, StringComparison.OrdinalIgnoreCase) ||
            gallery.Text("title", 300) is not { } title)
            throw new MetadataLookupException("E-Hentai did not return usable gallery metadata.");
        var tags = gallery.Items("tags").Select(tag => GalleryTag(tag.TextValue(100))).Where(tag => tag?.Length <= 100).Names();
        return new(title, gallery.Text("title_jpn", 300), gallery.Text("category", 80), tags);
    }

    private static string? GalleryTag(string? raw)
    {
        if (raw is null || raw.Any(char.IsControl)) return null;
        var separator = raw.IndexOf(':');
        if (separator < 1) return raw;
        var name = raw[(separator + 1)..].Trim();
        if (name.Length == 0) return null;
        return raw[..separator] switch
        {
            "parody" when name.Equals("original", StringComparison.OrdinalIgnoreCase) => null,
            "parody" => $"Parody: {name}",
            "character" => $"Character: {name}",
            "artist" => $"Artist: {name}",
            "group" => $"Group: {name}",
            _ => raw,
        };
    }

    [GeneratedRegex(@"^/g/([1-9][0-9]{0,18})/([0-9a-fA-F]{10})/?$", RegexOptions.CultureInvariant)]
    private static partial Regex GalleryPath();
}
