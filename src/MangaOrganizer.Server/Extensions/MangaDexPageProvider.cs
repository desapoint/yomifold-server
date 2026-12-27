using System.Text.Json;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal sealed record TransferPage(Uri Address, string Type);
// No URLs, filenames or output paths from a browser or APK. Only a reviewed release
// and a fixed, host-controlled adapter may reach the transport.
internal sealed class MangaDexPageProvider : IReviewedPageProvider
{
    internal delegate Task<byte[]> Fetch(Uri uri, string type, int limit, CancellationToken token);
    private readonly Fetch fetch;
    private readonly bool production;
    private const int MaxPages = ReviewedPageTransfer.MaxPages;
    private const string Origin = "https://uploads.mangadex.org";

    internal MangaDexPageProvider(NativeExtensionTransport transport) : this(async (uri, type, limit, token) =>
    {
        using var body = new MemoryStream();
        await transport.FetchAsync(uri, body, limit, TimeSpan.FromSeconds(12), token, requiredMediaType: type);
        return body.ToArray();
    }) { production = true; }

    internal MangaDexPageProvider(Fetch fetch) => this.fetch = fetch;

    internal static TransferPage[] Plan(byte[] json, int count)
    {
        if (count is < 1 or > MaxPages || json.Length > 65536) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = doc.RootElement;
        if (root.GetProperty("result").GetString() != "ok" ||
            root.GetProperty("baseUrl").GetString() is not (Origin or "https://uploads.mangadex.org/")) throw new InvalidDataException();
        var chapter = root.GetProperty("chapter");
        var hash = chapter.GetProperty("hash").GetString() ?? "";
        var files = chapter.GetProperty("data");
        if (files.GetArrayLength() != count || !Regex.IsMatch(hash, @"\A[a-f0-9]{32}\z"))
            throw new InvalidDataException();
        var names = new HashSet<string>(StringComparer.Ordinal);
        List<TransferPage> pages = [];
        foreach (var entry in files.EnumerateArray())
        {
            string name = entry.GetString() ?? "";
            if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]{1,150}\.(jpg|png)\z") || !names.Add(name))
                throw new InvalidDataException();
            var suffix = name[^3..];
            pages.Add(new(new Uri($"{Origin}/data/{hash}/{name}"), suffix == "jpg" ? "image/jpeg" : "image/png"));
        }
        return pages.ToArray();
    }

    internal static void CheckRevision(byte[] body, TransferGrant grant)
    {
        if (body.Length > 65536) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        var root = doc.RootElement;
        var chapter = root.GetProperty("data");
        var attributes = chapter.GetProperty("attributes");
        if (root.GetProperty("result").GetString() != "ok" || chapter.GetProperty("type").GetString() != "chapter" ||
            chapter.GetProperty("relationships").EnumerateArray().Single(x =>
                x.GetProperty("type").GetString() == "manga").GetProperty("id").GetString() != grant.Key.Link.RemoteId ||
            attributes.GetProperty("externalUrl").ValueKind != JsonValueKind.Null ||
            new SourceRelease(chapter.GetProperty("id").GetString()!, attributes.GetProperty("version").GetInt32(),
                attributes.GetProperty("chapter").GetString(), attributes.GetProperty("volume").GetString(),
                attributes.GetProperty("translatedLanguage").GetString()!, attributes.GetProperty("title").GetString(),
                attributes.GetProperty("pages").GetInt32()) != grant.Release) throw new InvalidDataException();
    }

    public async Task<PageSession> OpenAsync(TransferGrant grant, Action authorize, CancellationToken ct)
    {
        var release = grant.Release;
        if (!Guid.TryParseExact(release.Id, "D", out var id) || id == Guid.Empty ||
            release.Pages is < 1 or > MaxPages || grant.Key.ReleaseId != release.Id) throw new InvalidDataException();
        if (production && (grant.Source.Package != MangaDexDiscovery.Package ||
            grant.Source.Signer != MangaDexDiscovery.Signer ||
            grant.Source.PackageSha256 is not (MangaDexDiscovery.Revision or MangaDexDiscovery.Revision169)))
            throw new InvalidDataException();
        authorize();
        var metadata = new Uri($"https://api.mangadex.org/chapter/{id:D}");
        CheckRevision(await fetch(metadata, "application/json", 65536, ct), grant);
        await Task.Delay(400, ct);
        authorize();
        var endpoint = new Uri($"https://api.mangadex.org/at-home/server/{id:D}?forcePort443=true");
        var manifest = await fetch(endpoint, "application/json", 65536, ct);
        var pages = Plan(manifest, release.Pages);
        return new PageSession(async (index,limit,token) =>
        {
            var page = pages[index];
            return new PagePayload(await fetch(page.Address, page.Type, limit, token), page.Type);
        }, async token => CheckRevision(await fetch(metadata, "application/json", 65536, token), grant));
    }
}
