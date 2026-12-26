using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using SharpCompress.Archives.Rar;
using SharpCompress.Crypto;

namespace MangaOrganizer.Server;

internal sealed record ArchivePage(string Name, int Width, int Height, long Length, uint? Checksum);
internal sealed record ReaderManifest(IReadOnlyList<ArchivePage> Pages, string Fingerprint)
{
    public static ReaderManifest Create(IReadOnlyList<ArchivePage> pages) => new(pages,
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { BookReader.PageRevision, Pages = pages }))));
}

internal sealed record ReaderBook(string Title, ReaderManifest Manifest, ReaderSource Source)
{
    public IReadOnlyList<ArchivePage> Pages => Manifest.Pages;
    public ReaderInitialPage? InitialPage { get; init; }
}

internal sealed record ReaderInitialPage(int Index, RasterImage Image);

internal sealed partial class BookReader(LibraryStore store) : IDisposable
{
    // Increment when changes to page order or rendering need new client cache keys.
    public const int PageRevision = 1;
    private const long MaxDecodedArchiveBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxCachedPageBytes = 12 * 1024 * 1024;
    private const int MaxInitialPageBytes = 256 * 1024;
    private readonly MemoryCache manifests = new(new MemoryCacheOptions { SizeLimit = 24_000 });
    private readonly MemoryCache verifiedStamps = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly MemoryCache looseDigests = new(new MemoryCacheOptions { SizeLimit = 8192 });
    private readonly MemoryCache pageImages = new(new MemoryCacheOptions { SizeLimit = 64 * 1024 * 1024 });
    private readonly MemoryCache pageThumbnails = new(new MemoryCacheOptions { SizeLimit = 16 * 1024 * 1024 });
    // Fixed stripes bound bookkeeping even for arbitrarily many distinct content IDs.
    // Cache hits never acquire a stripe; a miss rechecks after waiting.
    private readonly SemaphoreSlim[] manifestMissGates = CreateMissGates();
    private readonly SemaphoreSlim[] pageMissGates = CreateMissGates();

    private static SemaphoreSlim[] CreateMissGates() =>
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim MissGate(SemaphoreSlim[] gates, int hash) =>
        gates[(int)((uint)hash % (uint)gates.Length)];

    public ReaderBook? Open(string contentId, CancellationToken cancellationToken, string? preferredFile = null, Guid? root = null,
        string? series = null, Guid? publishedRoot = null, int? initialPage = null, Action<ReaderSource>? prepare = null)
    {
        var indexed = IndexedManifest(contentId);
        if (indexed is not null)
            return OpenSource(contentId, cancellationToken, preferredFile, root, series, publishedRoot, initialPage, prepare, indexed);
        var gate = MissGate(manifestMissGates, StringComparer.Ordinal.GetHashCode(contentId));
        gate.Wait(cancellationToken);
        try
        {
            // Do not share a ReaderBook or source validation across requests. Only
            // the verified manifest is reusable, after the first reader publishes it.
            return OpenSource(contentId, cancellationToken, preferredFile, root, series, publishedRoot, initialPage, prepare,
                IndexedManifest(contentId));
        }
        finally { gate.Release(); }
    }

    private ReaderBook? OpenSource(string contentId, CancellationToken cancellationToken, string? preferredFile, Guid? root,
        string? series, Guid? publishedRoot, int? initialPage, Action<ReaderSource>? prepare, ReaderManifest? indexed)
    {
        var sources = store.ReadSources(contentId, publishedRoot).OrderByDescending(source => source.FileId == preferredFile)
            .ThenByDescending(source => source.RootId == root && source.SeriesKey == series)
            .ThenByDescending(source => source.RootId == root);
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = MediaFiles.Resolve(source.RootPath, source.RelativePath);
            if (file is null) continue;
            var prepareImage = initialPage.HasValue && indexed is not null && source.Format is "cbz" or "zip";
            if (prepareImage) prepare?.Invoke(source);
            var book = source.Format == LooseImagePages.Format
                ? ReadLoose(file, source, cancellationToken, archive =>
                    MakeBook(indexed ?? BuildReaderManifest(BuildManifest(archive, cancellationToken))))
                : ReadVerified(file, source, contentId, cancellationToken, stream =>
                {
                    var opened = MakeBook(indexed ?? BuildReaderManifest(BuildManifest(stream, cancellationToken)));
                    if (!prepareImage || opened is null) return opened;
                    var index = Math.Clamp(initialPage!.Value, 0, opened.Pages.Count - 1);
                    return ReadInitialPage(stream, opened.Pages[index]) is { } image
                        ? opened with { InitialPage = new(index, image) } : opened;
                });
            if (book is null) continue;
            if (indexed is null)
            {
                store.SavePageManifest(contentId, book.Manifest);
                CacheManifest(contentId, book.Manifest);
            }
            return book;

            ReaderBook? MakeBook(ReaderManifest? manifest) => manifest is null ? null : new(file.Name, manifest, source);
        }
        return null;
    }

    internal ReaderBook? ReadIndexedBook(string contentId, string fileId, Guid publishedRoot)
    {
        var source = store.ReadSources(contentId, publishedRoot).FirstOrDefault(item => item.FileId == fileId);
        return source is not null && IndexedManifest(contentId) is { } manifest
            ? new(Path.GetFileName(source.RelativePath), manifest, source) : null;
    }

    public RasterImage? Page(string contentId, int index, CancellationToken cancellationToken, out int? pageCount, Guid? publishedRoot = null)
        => Page(contentId, index, cancellationToken, out pageCount, out _, publishedRoot);

    internal RasterImage? Page(string contentId, int index, CancellationToken cancellationToken, out int? pageCount,
        out string? manifestFingerprint, Guid? publishedRoot = null, string? expectedManifest = null)
    {
        var manifest = CachedManifest(contentId);
        if (manifest is null || index < 0 || index >= manifest.Pages.Count)
            manifest = Open(contentId, cancellationToken, publishedRoot: publishedRoot)?.Manifest;
        pageCount = manifest?.Pages.Count;
        manifestFingerprint = manifest?.Fingerprint;
        return manifest is not null && (expectedManifest is null || manifest.Fingerprint == expectedManifest) &&
            index >= 0 && index < manifest.Pages.Count
            ? Page(contentId, manifest.Pages[index], cancellationToken, publishedRoot, manifest.Pages, index) : null;
    }

    internal byte[]? PageThumbnail(string content, string manifest, int index, Guid root, CancellationToken cancellation)
    {
        var key = (content, manifest, index);
        if (pageThumbnails.TryGetValue<byte[]>(key, out var cached))
            return VerifyArchive(content, cancellation, root) ? cached : null;
        if (Page(content, index, cancellation, out _, out _, root, manifest) is not { } page ||
            CoverCache.EncodePageThumbnail(page) is not { Length: > 0 and <= 512_000 } thumbnail) return null;
        pageThumbnails.Set(key, thumbnail, new MemoryCacheEntryOptions
        {
            Size = thumbnail.Length,
            SlidingExpiration = TimeSpan.FromMinutes(5),
        });
        return thumbnail;
    }

    internal bool MatchesIndexedPage(string content, string manifest, int index) =>
        IndexedManifest(content) is { } indexed && indexed.Fingerprint == manifest && index < indexed.Pages.Count;

    private RasterImage? Page(string contentId, ArchivePage expected, CancellationToken cancellationToken, Guid? publishedRoot,
        IReadOnlyList<ArchivePage>? pages = null, int index = 0)
    {
        var key = (contentId, expected.Name);
        if (pageImages.TryGetValue<RasterImage>(key, out _))
            return ReadPageSource(contentId, expected, cancellationToken, publishedRoot, pages, index);
        var gate = MissGate(pageMissGates, key.GetHashCode());
        gate.Wait(cancellationToken);
        try
        {
            // ReadPageSource checks the cache again and still verifies the actual
            // eligible file; the gate covers the final identity check and publish.
            return ReadPageSource(contentId, expected, cancellationToken, publishedRoot, pages, index);
        }
        finally { gate.Release(); }
    }

    private RasterImage? ReadPageSource(string contentId, ArchivePage expected, CancellationToken cancellationToken, Guid? publishedRoot,
        IReadOnlyList<ArchivePage>? pages, int index)
    {
        var key = (contentId, expected.Name);
        foreach (var source in store.ReadSources(contentId, publishedRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = MediaFiles.Resolve(source.RootPath, source.RelativePath);
            if (file is null) continue;
            pageImages.TryGetValue<RasterImage>(key, out var cached);
            var page = source.Format == LooseImagePages.Format
                ? ReadLoose(file, source, cancellationToken, archive => PageRead.Single(ReadImage(archive, expected, checkChecksum: false)))
                : ReadVerified(file, source, contentId, cancellationToken,
                stream => cached is not null ? new PageRead(cached) : ReadVerifiedPage(stream, expected, pages, index, cancellationToken, Missing),
                expected.Checksum.HasValue ? stream => ReadChecksumPage(stream, source, expected, pages, index, cached, cancellationToken, Missing) : null,
                cached is null && source.Format == "pdf" ? archive => PageRead.Single(ReadImage(archive, expected, checkChecksum: false)) : null);
            if (page is null || page.Image.Width != expected.Width || page.Image.Height != expected.Height) continue;
            // Publish pages only after the open file and its path have passed the final identity check.
            if (page.Cacheable) CachePage(key, page.Image);
            if (page.Ahead is not null)
                foreach (var (name, image) in page.Ahead) CachePage((contentId, name), image);
            return page.Image;
        }
        return null;

        bool Missing(string name) => !pageImages.TryGetValue<RasterImage>((contentId, name), out _);
    }

    private void CachePage((string Content, string Name) key, RasterImage image)
    {
        if (image.Bytes.Length <= MaxCachedPageBytes)
            pageImages.Set(key, image, new MemoryCacheEntryOptions { Size = image.Bytes.Length, SlidingExpiration = TimeSpan.FromMinutes(2) });
    }

    public bool VerifyArchive(string contentId, CancellationToken cancellationToken, Guid? publishedRoot)
    {
        foreach (var source in store.ReadSources(contentId, publishedRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = MediaFiles.Resolve(source.RootPath, source.RelativePath);
            if (file is null) continue;
            var verified = source.Format == LooseImagePages.Format
                ? ReadLoose(file, source, cancellationToken, _ => source)
                : ReadVerified(file, source, contentId, cancellationToken, _ => source);
            if (verified is not null) return true;
        }
        return false;
    }

    private T? ReadLoose<T>(FileInfo path, ReaderSource source, CancellationToken cancellationToken, Func<ComicArchive, T?> read) where T : class
    {
        using var archive = LooseImagePages.Open(path, source.Size, source.ModifiedAt, cancellationToken, out var digest, pageDigests: looseDigests);
        return archive is not null && digest.AsSpan().SequenceEqual(source.Hash) ? read(archive) : null;
    }

    public void Dispose()
    {
        manifests.Dispose();
        verifiedStamps.Dispose();
        pageImages.Dispose();
        pageThumbnails.Dispose();
        looseDigests.Dispose();
        alignmentCache.Dispose();
        readerLayouts.Dispose();
        readerWindows.Dispose();
        simpleChapterMappings.Dispose();
    }

    internal ReaderManifest? CachedManifest(string contentId) =>
        manifests.TryGetValue<ReaderManifest>(contentId, out var manifest) ? manifest : null;

    private ReaderManifest? IndexedManifest(string contentId)
    {
        var cached = CachedManifest(contentId);
        if (cached is not null) return cached;
        var stored = store.ReadPageManifest(contentId);
        if (stored is not null) CacheManifest(contentId, stored);
        return stored;
    }

    private void CacheManifest(string contentId, ReaderManifest manifest) =>
        manifests.Set(contentId, manifest, new MemoryCacheEntryOptions
        {
            Size = manifest.Pages.Count,
            SlidingExpiration = TimeSpan.FromMinutes(12),
        });

    private static ReaderManifest? BuildReaderManifest(IReadOnlyList<ArchivePage>? pages) =>
        pages is null ? null : ReaderManifest.Create(pages);

    private static RasterImage? ReadInitialPage(FileStream stream, ArchivePage page)
    {
        if (page.Length > MaxInitialPageBytes) return null;
        try
        {
            // ReadVerified checked the archive and validates the file again after this callback.
            return ReadImage(stream, page, checkChecksum: false) is { } image && image.Bytes.Length <= MaxInitialPageBytes &&
                image.Width == page.Width && image.Height == page.Height ? image : null;
        }
        catch (Exception error) when (ArchivePages.IsUnreadable(error)) { return null; }
    }

    private static RasterImage? ReadImage(Stream stream, ArchivePage expected, bool checkChecksum)
    {
        using var archive = ArchivePages.Open(stream);
        return archive is null ? null : ReadImage(archive, expected, checkChecksum);
    }

    private static RasterImage? ReadImage(ComicArchive archive, ArchivePage expected, bool checkChecksum)
    {
        // The manifest already checked name uniqueness and natural order.
        var entry = archive.Entries.FirstOrDefault(entry => entry.FullName == expected.Name);
        if (entry is null || entry.Length != expected.Length || checkChecksum && entry.Checksum != expected.Checksum) return null;
        var page = ArchivePages.Read(entry, ArchivePages.MaxPageBytes);
        if (page is null || checkChecksum && Crc32Stream.Compute(page.Bytes) != expected.Checksum) return null;
        return ConvertPage(page);
    }

    private static RasterImage? ConvertPage(RasterImage page) => page.MediaType != JpegXl.MediaType ? page :
        JpegXl.ToJpeg(page) is { } jpeg ? page with { Bytes = jpeg, MediaType = "image/jpeg" } : null;

    private T? ReadVerified<T>(FileInfo file, ReaderSource source, string contentId, CancellationToken cancellationToken,
        Func<FileStream, T?> read, Func<FileStream, T?>? verifyPage = null, Func<ComicArchive, T?>? readPdf = null) where T : class
    {
        try
        {
            string? verifiedStamp = null;
            var result = RegularFile.Read(file, source.Size, source.ModifiedAt.UtcDateTime, handle =>
            {
                var stamp = RegularFile.ScanStamp(handle);
                using var stream = new FileStream(handle, FileAccess.Read);
                if (stream.Length != source.Size) return null;
                if (stamp is not null && (stamp == source.ScanStamp || verifiedStamps.TryGetValue((contentId, stamp), out _)))
                    return read(stream);
                // On shares without a reliable stamp, verify the requested page against the indexed archive's checksum.
                if (stamp is null && verifyPage is not null) return verifyPage(stream);

                // Legacy records and filesystems without a reliable change stamp still need a content check.
                verifiedStamp = stamp;
                if (readPdf is not null && PdfPages.CanBufferForVerification(stream))
                {
                    using var pdf = PdfPages.OpenVerified(stream, source.Hash, cancellationToken);
                    return pdf is null ? null : readPdf(pdf);
                }
                if (!MediaFiles.HashReaderFile(stream, cancellationToken).AsSpan().SequenceEqual(source.Hash)) return null;
                stream.Position = 0;
                return read(stream);
            });
            if (result is not null && verifiedStamp is not null)
                verifiedStamps.Set((contentId, verifiedStamp), true, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(12) });
            return result;
        }
        catch (Exception error) when (ArchivePages.IsUnreadable(error))
        {
            return null;
        }
    }

    private static IReadOnlyList<ArchivePage>? BuildManifest(Stream stream, CancellationToken cancellationToken)
    {
        using var archive = ArchivePages.Open(stream);
        return archive is null ? null : BuildManifest(archive, cancellationToken);
    }

    private static IReadOnlyList<ArchivePage>? BuildManifest(ComicArchive archive, CancellationToken cancellationToken)
    {
        var entries = ArchivePages.Entries(archive).ToArray();
        return BuildManifest(archive, entries, CoverArt.ArchiveCoverCandidates(archive, entries), cancellationToken);
    }

    internal static IReadOnlyList<ArchivePage>? BuildManifest(ComicArchive archive, IReadOnlyList<ComicEntry> entries,
        IEnumerable<ComicEntry> covers, CancellationToken cancellationToken)
    {
        var coverCandidates = covers
            .Distinct().Select((entry, rank) => (entry.FullName, Rank: rank))
            .ToDictionary(candidate => candidate.FullName, candidate => candidate.Rank, StringComparer.Ordinal);
        var pages = new List<ArchivePage>();
        var coverIndex = 0;
        var coverRank = int.MaxValue;
        long totalBytes = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Length > ArchivePages.MaxPageBytes) continue;
            totalBytes += entry.Length;
            if (totalBytes > MaxDecodedArchiveBytes) return null;
        }

        var solidSizes = archive.SolidRar is { } solid && archive.SequentialDecodedBytes <= MaxDecodedArchiveBytes
            ? ReadSolidPageSizes(solid, entries, cancellationToken) : null;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dimensions = solidSizes is null ? ArchivePages.ReadPageSize(entry, ArchivePages.MaxPageBytes) :
                solidSizes.TryGetValue(entry.FullName, out var indexed) ? indexed : ((int Width, int Height)?)null;
            if (dimensions is not { } size) continue;
            if (coverCandidates.TryGetValue(entry.FullName, out var rank) && rank < coverRank)
            {
                coverIndex = pages.Count;
                coverRank = rank;
            }
            pages.Add(new(entry.FullName, size.Width, size.Height, entry.Length, entry.Checksum));
        }

        if (coverIndex > 0)
        {
            var cover = pages[coverIndex];
            pages.RemoveAt(coverIndex);
            pages.Insert(0, cover);
        }
        return pages.Count > 0 ? pages : null;
    }

    private static Dictionary<string, (int Width, int Height)>? ReadSolidPageSizes(RarArchive rar,
        IReadOnlyList<ComicEntry> entries, CancellationToken cancellationToken)
    {
        var remaining = entries.Where(entry => entry.Length is >= 2 and <= ArchivePages.MaxPageBytes)
            .ToDictionary(entry => entry.FullName, entry => entry.Length, StringComparer.Ordinal);
        var sizes = new Dictionary<string, (int Width, int Height)>(StringComparer.Ordinal);
        if (remaining.Count == 0) return sizes;
        try
        {
            ArchivePages.VisitSolidRar(rar, cancellationToken, (name, length, open) =>
            {
                if (!remaining.Remove(name, out var expectedLength) || expectedLength != length) return true;
                (int Width, int Height)? size;
                using (var stream = open()) size = RasterImage.ReadPageSize(stream, (int)length);
                if (size is { } pageSize) sizes.Add(name, pageSize);
                return remaining.Count > 0;
            });
        }
        catch (Exception error) when (ArchivePages.IsUnreadable(error)) { return null; }
        return sizes;
    }
}
