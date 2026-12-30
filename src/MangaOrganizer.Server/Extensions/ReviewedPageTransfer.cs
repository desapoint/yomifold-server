using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SkiaSharp;

namespace MangaOrganizer.Server;

internal sealed record TransferKey(ChapterLink Link, string RefreshedAt, string ReleaseId, string ChapterId);
internal sealed record TransferGrant(TransferKey Key, DiscoverySource Source, SourceRelease Release);
internal sealed record VerifiedArchive(byte[] Bytes, string Digest, string[] PageDigests);

// Host-only session. A worker may never select a destination, filename or filesystem path.
internal sealed record PagePayload(byte[] Bytes, string Type);
internal sealed record PageSession(Func<int,int,CancellationToken,Task<PagePayload>> Read,
    Func<CancellationToken,Task> CheckRevision);
internal interface IReviewedPageProvider
{
    Task<PageSession> OpenAsync(TransferGrant grant, Action authorize, CancellationToken token);
}

internal sealed class ReviewedPageTransfer(IReviewedPageProvider provider)
{
    private static readonly SemaphoreSlim Slot = new(1, 1);
    internal const int PageLimit = 8 * 1024 * 1024;
    internal const int ChapterLimit = 64 * 1024 * 1024;
    internal const int MaxPages = 128;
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

    internal async Task<VerifiedArchive> AcquireAsync(TransferGrant grant, Action authorize, CancellationToken token)
    {
        if (!await Slot.WaitAsync(0, token)) throw new NativeExtensionFailure(429, "Another chapter transfer is active.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var ct = deadline.Token;
            var release = grant.Release;
            if (release.Pages is < 1 or > MaxPages || grant.Key.ReleaseId != release.Id)
                throw new InvalidDataException();
            authorize();
            var session = await provider.OpenAsync(grant, authorize, ct);
            using var output = new MemoryStream();
            List<string> digests = [];
            var remaining = ChapterLimit;
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                // Only host-pinned attribution. Never accept archive metadata from the worker.
                if (InstalledSourceWorker.Qualified(grant.Source))
                    zip.Comment = "Pepper&Carrot by David Revoy | https://www.peppercarrot.com/ | " +
                        "CC BY 4.0 https://creativecommons.org/licenses/by/4.0/ | Original page images, packaged as CBZ";
                for (var index = 0; index < release.Pages; index++)
                {
                    await Task.Delay(400, ct);
                    authorize();
                    if (remaining <= 0) throw new InvalidDataException();
                    var page = await session.Read(index, Math.Min(PageLimit, remaining), ct);
                    var bytes = page.Bytes;
                    ct.ThrowIfCancellationRequested();
                    if (bytes.Length > remaining) throw new InvalidDataException();
                    remaining -= bytes.Length;
                    Validate(bytes, page.Type);
                    digests.Add(Convert.ToHexStringLower(SHA256.HashData(bytes)));
                    var suffix = page.Type == "image/jpeg" ? "jpg" : "png";
                    var entry = zip.CreateEntry($"{digests.Count:D4}.{suffix}", CompressionLevel.NoCompression);
                    entry.LastWriteTime = new DateTimeOffset(2000,1,1,0,0,0,TimeSpan.Zero);
                    using var stream = entry.Open();
                    await stream.WriteAsync(bytes, ct);
                }
            }
            ct.ThrowIfCancellationRequested();
            authorize();
            await session.CheckRevision(ct);
            ct.ThrowIfCancellationRequested();
            var archive = output.ToArray();
            return new(archive, Convert.ToHexStringLower(SHA256.HashData(archive)), digests.ToArray());
        }
        finally { Slot.Release(); }
    }
}

internal sealed partial class NativeExtensionStore
{
    internal TransferGrant AuthorizeTransfer(TransferKey key, Guid owner) =>
        ResolveTransfer(key, owner, episodeJournal: false);

    private TransferGrant ResolveTransfer(TransferKey key, Guid owner, bool episodeJournal)
    {
        var link = key.Link ?? throw ReviewChanged();
        var (source, snapshot) = ReadSnapshot(link);
        if (source == null || !snapshot.CurrentPackage || snapshot.RefreshedAt != key.RefreshedAt ||
            string.IsNullOrWhiteSpace(key.ChapterId)) throw ReviewChanged();
        var release = snapshot.Feed.Releases.SingleOrDefault(r => r.Id == key.ReleaseId) ?? throw ReviewChanged();
        // Generic providers must never acquire an isolated episode.
        if (InstalledSourceWorker.Qualified(source))
        {
            if (!episodeJournal || release.EpisodePath == null || release.LayoutDigest is not { Length: 64 } ||
                release.Language != link.RemoteId) throw ReviewChanged();
            DirectReading.CheckPath(link.RemoteId, release.EpisodePath);
            CheckDirect(source);
        }
        else RequireOption(source, true);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var review = ReviewState(tx, link, owner, source, snapshot);
        if (review.Matches.GetValueOrDefault(release.Id) != key.ChapterId ||
            !review.Targets.Any(t => t.Id == key.ChapterId && !t.Local)) throw ReviewChanged();
        return new(key, source, release);
    }

    private void CheckTransfer(Microsoft.Data.Sqlite.SqliteConnection db,
        Microsoft.Data.Sqlite.SqliteTransaction? tx, TransferGrant grant)
    {
        var key = grant.Key;
        var link = key.Link;
        using var cmd = Command(db, tx, """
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
    }

    internal async Task<VerifiedArchive> AcquireReviewedAsync(TransferKey key, Guid owner,
        ReviewedPageTransfer transfer, CancellationToken token)
    {
        var grant = AuthorizeTransfer(key, owner);
        var result = await transfer.AcquireAsync(grant, () =>
        {
            // Indexed identity checks per request. Resolve full local coverage only
            // at admission and completion, outside network waits.
            using var db = Open();
            CheckTransfer(db, null, grant);
        }, token);
        token.ThrowIfCancellationRequested();
        if (AuthorizeTransfer(key, owner) != grant) throw ReviewChanged();
        return result;
    }
}
