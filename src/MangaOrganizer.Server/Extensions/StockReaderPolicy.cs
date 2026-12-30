using System.Text.Json;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

// No HTTP client or credentials. A broker must independently authorize every request.
internal sealed record ReaderRelease(DiscoverySource Source, Guid Work, Guid Chapter, int Version, string Language, int Pages);
internal sealed class ReaderLayout
{
    internal ReaderRelease Release { get; }
    private readonly string[] paths;
    private readonly string origin;

    internal ReaderLayout(ReaderRelease release, string approvedOrigin, IEnumerable<string> locators)
    {
        Release = release;
        origin = approvedOrigin;
        paths = locators.ToArray();
        if (origin != "https://pages.example.invalid" || paths.Length is < 1 or > 128 || paths.Length != release.Pages ||
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length ||
            paths.Any(path => !Regex.IsMatch(path, @"\A/[a-zA-Z0-9_-]+/[a-zA-Z0-9_-]+/[a-zA-Z0-9_-]+\.(jpg|png)\z")))
            throw new InvalidDataException();
    }

    // Compare every position before accepting any page. Never resolve an APK URL.
    internal void Match(ReaderRelease selected, IReadOnlyList<string> result)
    {
        if (Release != selected || !paths.SequenceEqual(result)) throw new InvalidDataException();
    }

    internal async Task<PagePayload> Read(ReaderRelease selected, IReadOnlyList<string> result, int index,
        Action authorize, Func<Uri, string, int, CancellationToken, Task<byte[]>> fetch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        authorize();
        Match(selected, result);
        var target = Page(selected, index);
        var type = target.AbsolutePath.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/jpeg";
        var bytes = await fetch(target, type, ReviewedPageTransfer.PageLimit, token);
        token.ThrowIfCancellationRequested();
        ReviewedPageTransfer.Validate(bytes, type);
        authorize();
        token.ThrowIfCancellationRequested();
        return new PagePayload(bytes, type);
    }

    private Uri Page(ReaderRelease selected, int index)
    {
        if (selected != Release || (uint)index >= paths.Length) throw new InvalidDataException();
        return new Uri(origin + paths[index]);
    }
}

internal static class StockReaderPolicy
{
    private static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException("Invalid reader evidence.");
    }

    private static JsonElement Parse(byte[] bytes)
    {
        Require(bytes.Length is > 0 and <= 8192);
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
        var root = doc.RootElement;
        Require(root.GetProperty("result").GetString() == "ok");
        return root.Clone();
    }

    private static Guid Id(JsonElement row, string type)
    {
        Require(row.GetProperty("type").GetString() == type);
        var raw = row.GetProperty("id").GetString();
        Require(Guid.TryParseExact(raw, "D", out var id) && id != Guid.Empty && raw == id.ToString("D"));
        return id;
    }

    internal static async Task<IReadOnlyList<ReaderRelease>> Feed(DiscoverySource source, Guid work,
        byte[] catalog, Func<Uri, CancellationToken, Task<byte[]>> request, CancellationToken token)
    {
        var language = InstalledSourceWorker.FactoryLanguage(source);
        Require(language is "en" or "fr");
        var title = Parse(catalog).GetProperty("data").EnumerateArray().Single(row => Id(row, "manga") == work);
        Require(title.GetProperty("attributes").GetProperty("contentRating").GetString() == "safe");
        var releases = new List<ReaderRelease>();
        var seen = new HashSet<Guid>();
        const int limit = 10;
        int? total = null;
        for (var offset = 0; offset < 50; offset += limit)
        {
            token.ThrowIfCancellationRequested();
            var uri = new Uri($"https://api.mangadex.org/manga/{work:D}/feed?limit={limit}&offset={offset}" +
                $"&translatedLanguage%5B%5D={language}&contentRating%5B%5D=safe&includeUnavailable=0" +
                "&includeFuturePublishAt=0&order%5Bvolume%5D=desc&order%5Bchapter%5D=desc");
            var raw = await request(uri, token);
            token.ThrowIfCancellationRequested();
            var page = Parse(raw);
            int count = page.GetProperty("total").GetInt32();
            total ??= count;
            var rows = page.GetProperty("data");
            Require(count is >= 0 and <= 50 && count == total && page.GetProperty("offset").GetInt32() == offset &&
                page.GetProperty("limit").GetInt32() == limit && page.GetProperty("response").GetString() == "collection" &&
                rows.GetArrayLength() == Math.Min(limit, count - offset));
            foreach (var row in rows.EnumerateArray())
            {
                var id = Id(row, "chapter");
                var a = row.GetProperty("attributes");
                var parent = row.GetProperty("relationships").EnumerateArray()
                    .Single(r => r.GetProperty("type").GetString() == "manga");
                int version = a.GetProperty("version").GetInt32();
                Require(version > 0);
                int pages = a.GetProperty("pages").GetInt32();
                Require(Id(parent, "manga") == work && seen.Add(id) && pages is >= 1 and <= 128 &&
                    a.GetProperty("translatedLanguage").GetString() == language &&
                    a.GetProperty("externalUrl").ValueKind == JsonValueKind.Null &&
                    !a.GetProperty("isUnavailable").GetBoolean() &&
                    (!a.TryGetProperty("contentRating", out var rating) || rating.GetString() == "safe"));
                releases.Add(new(source, work, id, version, language!, pages));
            }
            if (releases.Count == total) return releases.AsReadOnly();
        }
        throw new InvalidDataException();
    }

    internal static ReaderLayout OfflineManifest(ReaderRelease selected, byte[] bytes)
    {
        const string origin = "https://pages.example.invalid";
        var root = Parse(bytes);
        Require(root.GetProperty("baseUrl").GetString() == origin);
        var chapter = root.GetProperty("chapter");
        var hash = chapter.GetProperty("hash").GetString();
        Require(hash is not null && Regex.IsMatch(hash, @"\A[a-f0-9]{32}\z"));
        return new ReaderLayout(selected, origin, chapter.GetProperty("data").EnumerateArray().Select(file =>
        {
            var name = file.GetString();
            Require(name is { Length: > 0 and <= 128 });
            return $"/data/{hash}/{name}";
        }));
    }
}
