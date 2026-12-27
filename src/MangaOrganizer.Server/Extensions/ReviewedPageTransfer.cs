using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace MangaOrganizer.Server;

internal sealed record TransferKey(ChapterLink Link, string RefreshedAt, string ReleaseId, string ChapterId);
internal sealed record TransferGrant(TransferKey Key, DiscoverySource Source, SourceRelease Release);
internal sealed record TransferPage(Uri Address, string Type, string Suffix);
internal sealed record VerifiedArchive(byte[] Bytes, string Digest, string[] PageDigests);

// No URLs, filenames or output paths from a browser or APK. Only a reviewed release
// and a fixed, host-controlled adapter may reach the transport.
internal sealed class ReviewedPageTransfer
{
    internal delegate Task<byte[]> Fetch(Uri uri, string type, int limit, CancellationToken token);
    private readonly Fetch fetch;
    private readonly bool production;
    private static readonly SemaphoreSlim Slot = new(1, 1);
    internal const int PageLimit = 8 * 1024 * 1024;
    internal const int ChapterLimit = 64 * 1024 * 1024;
    private const int MaxPages = 128;
    private const string Origin = "https://uploads.mangadex.org";

    internal ReviewedPageTransfer(NativeExtensionTransport transport) : this(async (uri, type, limit, token) =>
    {
        using var body = new MemoryStream();
        await transport.FetchAsync(uri, body, limit, TimeSpan.FromSeconds(12), token, requiredMediaType: type);
        return body.ToArray();
    }) { production = true; }

    internal ReviewedPageTransfer(Fetch fetch) => this.fetch = fetch;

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
            pages.Add(new(new Uri($"{Origin}/data/{hash}/{name}"), suffix == "jpg" ? "image/jpeg" : "image/png", suffix));
        }
        return pages.ToArray();
    }

    internal static void Validate(byte[] bytes, string type)
    {
        if (bytes.Length is < 24 or > PageLimit ||
            !(type == "image/jpeg" && bytes[0] == 255 && bytes[1] == 216 ||
              type == "image/png" && bytes.AsSpan().StartsWith(new byte[] {137,80,78,71,13,10,26,10})
                && bytes.AsSpan().EndsWith(new byte[] {0,0,0,0,73,69,78,68,174,66,96,130})))
            throw new InvalidDataException();
        var page = RasterImage.Inspect(bytes) ?? throw new InvalidDataException();
        if (page.MediaType != type || (long)page.Width * page.Height > 12_000_000) throw new InvalidDataException();
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.Info.Width != page.Width || codec.Info.Height != page.Height || codec.FrameCount > 1)
            throw new InvalidDataException();
        var info = new SKImageInfo(page.Width, page.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        if (codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success) throw new InvalidDataException();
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

    internal async Task<VerifiedArchive> AcquireAsync(TransferGrant grant, Action authorize, CancellationToken token)
    {
        if (!await Slot.WaitAsync(0, token)) throw new NativeExtensionFailure(429, "Another chapter transfer is active.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var ct = deadline.Token;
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
            using var output = new MemoryStream();
            List<string> digests = [];
            var remaining = ChapterLimit;
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var page in pages)
                {
                    await Task.Delay(400, ct);
                    authorize();
                    if (remaining <= 0) throw new InvalidDataException();
                    var bytes = await fetch(page.Address, page.Type, Math.Min(PageLimit, remaining), ct);
                    ct.ThrowIfCancellationRequested();
                    if (bytes.Length > remaining) throw new InvalidDataException();
                    remaining -= bytes.Length;
                    Validate(bytes, page.Type);
                    digests.Add(Convert.ToHexStringLower(SHA256.HashData(bytes)));
                    var entry = zip.CreateEntry($"{digests.Count:D4}.{page.Suffix}", CompressionLevel.NoCompression);
                    entry.LastWriteTime = new DateTimeOffset(2000,1,1,0,0,0,TimeSpan.Zero);
                    using var stream = entry.Open();
                    await stream.WriteAsync(bytes, ct);
                }
            }
            ct.ThrowIfCancellationRequested();
            authorize();
            CheckRevision(await fetch(metadata, "application/json", 65536, ct), grant);
            ct.ThrowIfCancellationRequested();
            var archive = output.ToArray();
            return new(archive, Convert.ToHexStringLower(SHA256.HashData(archive)), digests.ToArray());
        }
        finally { Slot.Release(); }
    }
}

internal sealed partial class NativeExtensionStore
{
    internal TransferGrant AuthorizeTransfer(TransferKey key, Guid owner)
    {
        var link = key.Link ?? throw ReviewChanged();
        var (source, snapshot) = ReadSnapshot(link);
        if (source == null || !snapshot.CurrentPackage || snapshot.RefreshedAt != key.RefreshedAt ||
            string.IsNullOrWhiteSpace(key.ChapterId)) throw ReviewChanged();
        var release = snapshot.Feed.Releases.SingleOrDefault(r => r.Id == key.ReleaseId) ?? throw ReviewChanged();
        RequireOption(source, true);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var review = ReviewState(tx, link, owner, source, snapshot);
        if (review.Matches.GetValueOrDefault(release.Id) != key.ChapterId ||
            !review.Targets.Any(t => t.Id == key.ChapterId && !t.Local)) throw ReviewChanged();
        return new(key, source, release);
    }

    internal async Task<VerifiedArchive> AcquireReviewedAsync(TransferKey key, Guid owner,
        ReviewedPageTransfer transfer, CancellationToken token)
    {
        var grant = AuthorizeTransfer(key, owner);
        var result = await transfer.AcquireAsync(grant, () =>
        {
            // Indexed identity checks per request. Resolve full local coverage only
            // at admission and completion, outside network waits.
            var link = key.Link;
            using var db = Open();
            using var cmd = Command(db, null, """
                SELECT 1 FROM extension_chapter_match m
                JOIN extension_chapter_snapshot s USING(package_name,source_id,remote_id,package_sha256)
                JOIN extension_work_link l USING(package_name,source_id,remote_id)
                JOIN native_extension_installed i ON i.package_name=m.package_name AND i.signer=l.signer
                    AND i.sha256=m.package_sha256 AND i.state='verified-stored-runtime-unavailable'
                LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
                WHERE m.package_name=$pkg AND m.source_id=$id AND m.remote_id=$remote
                    AND m.package_sha256=$hash AND l.signer=$signer AND COALESCE(r.work_id,l.work_id)=$work
                    AND m.release_id=$release AND m.chapter_id=$chapter AND m.release_json=$json
                    AND s.refreshed_at=$at AND COALESCE((SELECT enabled FROM native_extension_settings
                        WHERE singleton=1),$fallback)=1
                """, ("$pkg",link.Package), ("$id",link.SourceId), ("$remote",link.RemoteId),
                ("$hash",grant.Source.PackageSha256), ("$signer",grant.Source.Signer), ("$work",link.WorkId),
                ("$release",key.ReleaseId), ("$chapter",key.ChapterId), ("$json",JsonSerializer.Serialize(grant.Release)),
                ("$at",key.RefreshedAt), ("$fallback",configured == "1"));
            if (LockedOff || cmd.ExecuteScalar() == null) throw ReviewChanged();
        }, token);
        token.ThrowIfCancellationRequested();
        if (AuthorizeTransfer(key, owner) != grant) throw ReviewChanged();
        return result;
    }
}
