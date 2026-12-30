using System.Globalization;
using System.Text.Json;

namespace MangaOrganizer.Server;

// A fixed public metadata adapter. No installed code, user credentials or repository URLs enter a request.
internal sealed partial class MangaDexDiscovery(NativeExtensionTransport transport) : IDiscoveryTransport, IChapterFeed, ISourceArtwork
{
    internal const string Package = "eu.kanade.tachiyomi.extension.all.mangadex";
    internal const string Signer = "9add655a78e96c4ec7a53ef89dccb557cb5d767489fac5e785d671a5a75d4da2";
    internal const string Revision = "302230f24066ef0ddd5c954d9c0a66e5386d7eba8b7beab8361e8204f9a4e729";
    internal const string Revision169 = "e9049cc86d2289565f228420777c2f09d1970b4753ed0dd999beb33719044b96";
    // Identity comparison only. Never include this digest in adapter routing.
    internal const string Stock169 = "2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04";
    internal static string[] StatusOptions => ["ongoing", "completed", "hiatus", "cancelled"];
    private const int Size = 3;
    private static readonly Uri Origin = new("https://api.mangadex.org/");
    private readonly SemaphoreSlim gate = new(1, 1);
    private long nextRequest;

    internal static ApprovedDiscovery Create(NativeExtensionTransport transport)
    {
        var adapter = new MangaDexDiscovery(transport);
        return new(new ExtensionDiscovery(adapter),
            key => Language(key) == null ? null : new(true, true, true, true), BuiltIn: true, Chapters: adapter, Artwork: adapter);
    }

    internal static bool Matches(NativeStoredExtension entry, NativeExtensionSource source) =>
        (entry.Sha256, entry.VersionCode, entry.VersionName) is (Revision, 106008, "1.6.8") or (Revision169, 106009, "1.6.9") &&
        source.Name == "MangaDex" &&
        source.Language is "all" or "en" or "fr" &&
        Language(new(entry.PackageName, entry.Signer, source.Id, entry.Sha256)) == source.Language;

    private static string? Language(DiscoverySource key) =>
        key.Package != Package || key.Signer != Signer || key.PackageSha256 is not (Revision or Revision169) ? null :
        key.SourceId switch {
            "6404943692147160087" => "all",
            "2499283573021220255" => "en",
            "4505830566611664829" => "fr",
            _ => null
        };

    internal static Uri Plan(DiscoverySource source, DiscoveryQuery query)
    {
        var lang = Language(source) ?? throw new InvalidOperationException();
        if (query.Page is < 1 or > 3333 || query.Text.Length > 256)
            throw new ArgumentException("Unsupported MangaDex request.");
        string order = query.Mode switch {
            DiscoveryMode.Popular => "followedCount",
            DiscoveryMode.Latest => "latestUploadedChapter",
            DiscoveryMode.Search when !string.IsNullOrWhiteSpace(query.Text) => "relevance",
            _ => throw new ArgumentException("Unsupported MangaDex mode.")
        };
        string offset = ((query.Page - 1) * Size).ToString(CultureInfo.InvariantCulture);
        var path = $"manga?limit={Size}&offset={offset}&contentRating%5B%5D=safe&includes%5B%5D=cover_art&order%5B{order}%5D=desc";
        if (query.Filters?.Count > 0)
        {
            if (query.Mode != DiscoveryMode.Search || query.Filters.Count != 1 ||
                !query.Filters.TryGetValue("status", out var status) || !StatusOptions.Contains(status))
                throw new ArgumentException("Unsupported search filter.");
            path += "&status%5B%5D=" + status;
        }
        if (lang != "all") path += "&availableTranslatedLanguage%5B%5D=" + lang;
        if (query.Mode == DiscoveryMode.Search) path += "&title=" + Uri.EscapeDataString(query.Text);
        return new Uri(Origin, path);
    }

    public async Task<DiscoveryPage> FetchAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
    {
        return await FetchPlan(source, Plan(source, query), query.Page, token);
    }

    string? ISourceArtwork.Provider(DiscoverySource source) => Language(source) == null ? null : "mangadex";

    string? ISourceArtwork.Validate(ExtensionSelection selected, string? url) =>
        Language(selected.Source) != null && MangaDexPolicies.ValidateCover(url) is { } address &&
        address.StartsWith($"https://uploads.mangadex.org/covers/{selected.RemoteId}/", StringComparison.Ordinal)
            ? address : null;

    Task<string?> ISourceArtwork.Lookup(ExtensionSelection selected, CancellationToken token) =>
        Language(selected.Source) != null && Guid.TryParseExact(selected.RemoteId, "D", out var id)
            ? LookupCover(selected.Source, id, token) : Task.FromResult<string?>(null);

    internal async Task<string?> LookupCover(DiscoverySource source, Guid id, CancellationToken token)
    {
        if (Language(source) == null || id == Guid.Empty) return null;
        var uri = new Uri(Origin, $"manga?limit=1&offset=0&ids%5B%5D={id:D}&contentRating%5B%5D=safe&includes%5B%5D=cover_art");
        var result = await FetchPlan(source, uri, 1, token);
        return result.Items.Count == 1 && result.Items[0].RemoteId == id.ToString("D") ? result.Items[0].Metadata?.Cover : null;
    }

    private async Task<DiscoveryPage> FetchPlan(DiscoverySource source, Uri destination, int page, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            long delay = nextRequest - Environment.TickCount64;
            if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), token);
            nextRequest = Environment.TickCount64 + 400;
            using var broker = new DiscoveryRequestBroker(transport, source, Origin, [destination], token);
            return Parse(await broker.ReadAsync(source, 0), page);
        }
        finally { gate.Release(); }
    }

    internal static DiscoveryPage Parse(byte[] body, int page)
    {
        using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        var root = doc.RootElement;
        var data = root.GetProperty("data");
        if (root.GetProperty("result").GetString() != "ok" || data.GetArrayLength() > Size ||
            root.GetProperty("offset").GetInt32() != (page - 1) * Size)
            throw new InvalidDataException();
        List<DiscoveryItem> items = [];
        foreach (var row in data.EnumerateArray())
        {
            var attributes = row.GetProperty("attributes");
            if (row.GetProperty("type").GetString() != "manga" ||
                attributes.GetProperty("contentRating").GetString() != "safe" ||
                !Guid.TryParseExact(row.GetProperty("id").GetString(), "D", out var id) || id == Guid.Empty) continue;
            var titles = attributes.GetProperty("title");
            var title = titles.TryGetProperty("en", out var en) ? en.GetString()
                : titles.EnumerateObject().Select(x => x.Value.GetString()).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(title) && title.Length <= 512 && !title.Any(char.IsControl))
            {
                static string? Text(JsonElement obj, string field, int limit) =>
                    obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(field, out var value) &&
                    value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text &&
                    text.Length <= limit ? text : null;
                string? cover = null;
                if (row.TryGetProperty("relationships", out var relations) && relations.ValueKind == JsonValueKind.Array)
                    foreach (var rel in relations.EnumerateArray())
                        if (Text(rel,"type",32) == "cover_art" && rel.TryGetProperty("attributes", out var art) &&
                            Text(art,"fileName",200) is { } file && MangaDexClient.IsCoverFilename(file))
                        {
                            cover = MangaDexPolicies.ValidateCover($"https://uploads.mangadex.org/covers/{id:D}/{file}");
                            break;
                        }
                var description = attributes.TryGetProperty("description", out var desc) ? Text(desc,"en",4096) : null;
                int? year = attributes.TryGetProperty("year", out var date) && date.ValueKind == JsonValueKind.Number &&
                    date.TryGetInt32(out var y) && y is > 0 and <= 9999 ? y : null;
                var metadata = new SourceMetadata(description,Text(attributes,"status",64),year,
                    Text(attributes,"originalLanguage",32),cover);
                items.Add(new(id.ToString("D"), title.Trim(), metadata == new SourceMetadata(null,null,null,null,null)
                    ? null : metadata));
            }
        }
        return new(items, page < 3333 && data.GetArrayLength() == Size && root.GetProperty("total").GetInt32() > page * Size);
    }
}
