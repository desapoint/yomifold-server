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

internal sealed record ReaderPermission(ReaderRelease Release, ReaderOperation Operation);
internal enum ReaderOperation { Feed, Manifest, Image }

internal sealed class ReaderBridge(ReaderLayout layout, byte[] frames, ReaderConsent consent, Guid[] order)
{
    internal ReaderRelease Release => layout.Release;

    internal ReaderConsent Consent => consent;
    internal byte[] Command(Guid owner)
    {
        consent.Require(owner, new(Release, ReaderOperation.Image));
        using var body = new MemoryStream();
        var bytes = new byte[8];
        body.WriteByte(1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, long.Parse(Release.Source.SourceId,
            System.Globalization.CultureInfo.InvariantCulture));
        body.Write(bytes);
        body.Write(Release.Work.ToByteArray(bigEndian: true));
        body.Write(Release.Chapter.ToByteArray(bigEndian: true));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, Release.Version);
        body.Write(bytes, 0, 4);
        body.WriteByte(checked((byte)Release.Pages));
        body.WriteByte(checked((byte)order.Length));
        foreach (var id in order) body.Write(id.ToByteArray(bigEndian: true));
        body.Write(Frames(owner));
        if (body.Length + 36 > 16352) throw new InvalidDataException();
        var payload = body.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, payload.Length);
        return [.. bytes.AsSpan(0, 4), .. System.Security.Cryptography.SHA256.HashData(payload), .. payload];
    }

    internal byte[] Frames(Guid owner)
    {
        consent.Require(owner, new(Release, ReaderOperation.Manifest));
        return frames.ToArray();
    }

    internal Task<PagePayload> Read(Guid owner, IReadOnlyList<string> paths, int index,
        Func<Uri, string, int, CancellationToken, Task<byte[]>> fetch, CancellationToken token) =>
        layout.Read(Release, paths, index, () =>
        {
            consent.Require(owner, new(Release, ReaderOperation.Image));
        }, fetch, token);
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

    internal static async Task<ReaderBridge> PrepareOffline(Guid owner, ReaderConsent consent,
        byte[] catalog, ReaderTransport feed, ReaderTransport manifest, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        token = deadline.Token;
        async Task<byte[]> Metadata(Uri uri, ReaderTransport transport, CancellationToken ct)
        {
            if (uri.GetLeftPart(UriPartial.Authority) != "https://api.mangadex.org" ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) throw new InvalidDataException();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            request.CancelAfter(TimeSpan.FromSeconds(8));
            var reply = await transport(uri, "application/json", 8192, request.Token);
            request.Token.ThrowIfCancellationRequested();
            return reply.Accept(uri, "application/json", 8192);
        }
        Require(catalog.Length <= 8192);
        var snapshot = catalog.ToArray();
        var rows = new List<JsonElement>();
        var release = consent.Release;
        var selected = release.Chapter;
        var feedGrant = new ReaderPermission(release, ReaderOperation.Feed);
        async Task<byte[]> Fetch(Uri uri, CancellationToken ct)
        {
            consent.Require(owner, feedGrant);
            var body = await Metadata(uri, feed, ct);
            consent.Require(owner, feedGrant);
            return body;
        }
        var releases = await Collect(release.Source, release.Work, snapshot, Fetch, token, rows);
        Require(releases.Contains(release));
        using var projected = new MemoryStream();
        using (var writer = new Utf8JsonWriter(projected))
        {
            writer.WriteStartObject();
            writer.WriteString("result", "ok");
            writer.WriteString("response", "collection");
            writer.WriteStartArray("data");
            foreach (var row in rows) writer.WriteRawValue(row.GetRawText());
            writer.WriteEndArray();
            writer.WriteNumber("total", rows.Count);
            writer.WriteNumber("limit", 500);
            writer.WriteNumber("offset", 0);
            writer.WriteEndObject();
        }
        Require(projected.Length <= 8192);
        var permission = new ReaderPermission(release, ReaderOperation.Manifest);
        token.ThrowIfCancellationRequested();
        consent.Require(owner, permission);
        var reply = await Metadata(new Uri($"https://api.mangadex.org/at-home/server/{selected:D}"), manifest, token);
        token.ThrowIfCancellationRequested();
        consent.Require(owner, permission);
        Require(reply.Length <= 8192);
        var document = reply.ToArray();
        var layout = OfflineManifest(release, document);
        using var frames = new MemoryStream();
        var size = new byte[4];
        foreach (var part in new[] { snapshot, projected.ToArray(), document })
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(size, part.Length);
            frames.Write(size);
            frames.Write(part);
        }
        Require(frames.Length <= 16352);
        return new ReaderBridge(layout, frames.ToArray(), consent, releases.Select(r => r.Chapter).ToArray());
    }

    internal static Task<IReadOnlyList<ReaderRelease>> Feed(DiscoverySource source, Guid work,
        byte[] catalog, Func<Uri, CancellationToken, Task<byte[]>> request, CancellationToken token) =>
        Collect(source, work, catalog, request, token, null);

    private static async Task<IReadOnlyList<ReaderRelease>> Collect(DiscoverySource source, Guid work,
        byte[] catalog, Func<Uri, CancellationToken, Task<byte[]>> request, CancellationToken token, List<JsonElement>? projection)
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
                projection?.Add(row);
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
