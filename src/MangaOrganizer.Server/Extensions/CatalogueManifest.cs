using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

// Only the resource compiled into this server can supply authority. Never read
// a review from the data folder, the repository index or the installed APK.
internal static class CatalogueManifest
{
    private sealed record Entry(string Package, string Signer, string Sha, int Size, int Code, string Version,
        string Library, string Dex, [property: JsonPropertyName("entry")] string EntryPoint, int Count, string InventoryHash,
        Dictionary<string, CatalogueRoute?> Operations, bool Filters);

    internal static Dictionary<string, ReviewedCatalogue> Load()
    {
        var result = new Dictionary<string, ReviewedCatalogue>(StringComparer.Ordinal);
        using var stream = typeof(CatalogueManifest).Assembly.GetManifestResourceStream("Yomifold.Catalogues.json");
        if (stream == null || stream.Length is < 2 or > 131072) return result;
        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                RespectRequiredConstructorParameters = true,
                RespectNullableAnnotations = true,
                AllowDuplicateProperties = false,
                MaxDepth = 6
            };
            var entries = JsonSerializer.Deserialize<Entry[]>(stream, options);
            if (entries == null || entries.Length > 64) return result;
            foreach (var row in entries)
            {
                if (row is null) throw new InvalidDataException();
                var ops = row.Operations;
                if (row.Count is < 1 or > 32 || row.Size is < 1 or > 524288 ||
                    row.Library != "1.6" || row.Code < 1 || ops.Count == 0 ||
                    ops.Keys.Any(k => k is not ("popular" or "latest" or "search")) ||
                    row.Filters && !ops.ContainsKey("search") ||
                    new[] { row.Dex, row.Sha, row.Signer, row.InventoryHash }.Any(hash =>
                        hash.Length != 64 || !hash.All(char.IsAsciiHexDigitLower)))
                    throw new InvalidDataException();
                foreach (var route in ops.Values) route?.Target(1);
                var policy = "review-v1-" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(row)));
                result.Add(row.Sha, new(row.Package, row.Signer, row.Sha, row.Size, row.Code,
                    row.Version, row.Library, policy,
                    new(ops.ContainsKey("popular"), ops.ContainsKey("latest"), ops.ContainsKey("search"), row.Filters),
                    Popular: ops.GetValueOrDefault("popular"), Latest: ops.GetValueOrDefault("latest"),
                    Search: ops.GetValueOrDefault("search"), Entry: row.EntryPoint, Count: row.Count,
                    InventoryHash: row.InventoryHash, Dex: row.Dex));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or UriFormatException)
        {
            result.Clear();
        }
        return result;
    }
}
