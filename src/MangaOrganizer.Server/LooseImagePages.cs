using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal static class LooseImagePages
{
    public const string Format = "images";
    private const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;

    public static bool IsPage(FileInfo file) => !file.Name.StartsWith('.') && RasterImage.IsPageName(file.Name);

    public static LibraryFileFact? Describe(string relativePath, IReadOnlyList<FileInfo> pages)
    {
        if (Path.GetFileName(relativePath).Equals("Covers", StringComparison.OrdinalIgnoreCase) ||
            pages.Count is < 2 or > ArchivePages.MaxEntryCount ||
            pages.Any(file => file.Length is < 2 or > ArchivePages.MaxPageBytes) ||
            pages.All(file => CoverArt.SidecarNumber(file.Name) is not null)) return null;
        var size = pages.Sum(file => file.Length);
        return size > MaxTotalBytes ? null : new(relativePath, Format, size, pages.Max(file => file.LastWriteTimeUtc));
    }

    private static FileInfo[] List(FileInfo path)
    {
        if (!Directory.Exists(path.FullName)) return [];
        LibraryScanner.RequireRoot(path.FullName);
        var directory = new DirectoryInfo(path.FullName);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var pages = new List<FileInfo>();
        foreach (var file in directory.EnumerateFiles("*", options))
        {
            if (LibraryScanner.IsMediaExtension(file.Extension)) return [];
            if (!IsPage(file)) continue;
            pages.Add(file);
            if (pages.Count > ArchivePages.MaxEntryCount) return [];
        }
        return pages.OrderBy(file => file.Name, StringComparer.Ordinal).ToArray();
    }

    public static LibraryFileFact? Describe(FileInfo path, string relativePath)
    {
        try
        {
            return Describe(relativePath, List(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static ComicArchive? Open(FileInfo path, long size, DateTimeOffset modified, CancellationToken cancellationToken,
        out byte[]? digest, Action<int>? onBytesRead = null, bool hashPages = true, MemoryCache? pageDigests = null)
    {
        digest = null;
        try
        {
            var pages = List(path);
            var fact = Describe(path.Name, pages);
            if (fact is null || fact.Size != size || fact.ModifiedAt != modified) return null;

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData("Yomifold loose image release v1\0"u8);
            var entries = new List<ComicEntry>();
            var buffer = new byte[64 * 1024];
            Span<byte> length = stackalloc byte[4];
            foreach (var page in pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pageSize = page.Length;
                var pageDate = page.LastWriteTimeUtc;
                byte[]? pageDigest = null;
                if (hashPages && pageDigests is null)
                    pageDigest = LibraryFileHasher.Read(page, pageSize, pageDate, buffer, cancellationToken, onBytesRead);
                else if (hashPages && pageDigests is not null)
                {
                    pageDigests.TryGetValue<IndexedDigest>(page.FullName, out var cached);
                    var indexed = LibraryFileHasher.ReadForIndex(page, pageSize, pageDate, buffer, cancellationToken,
                        onBytesRead, null, cached, refreshEvidence: false);
                    pageDigest = indexed?.Digest;
                    if (indexed is { Stamp: not null, Reused: false })
                        pageDigests.Set(page.FullName, indexed, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(12) });
                }
                if (hashPages && pageDigest is null) return null;
                if (pageDigest is not null)
                {
                    var name = Encoding.UTF8.GetBytes(page.Name);
                    BinaryPrimitives.WriteInt32LittleEndian(length, name.Length);
                    hash.AppendData(length);
                    hash.AppendData(name);
                    hash.AppendData(pageDigest);
                }
                entries.Add(new(page.Name, pageSize, () => OpenPage(page, pageSize, pageDate, pageDigest), null));
            }
            if (hashPages) digest = hash.GetHashAndReset();
            return new ComicArchive(Stream.Null, entries);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Stream OpenPage(FileInfo page, long size, DateTimeOffset modified, byte[]? digest) =>
        MediaFiles.Read(page, size, modified, stream =>
        {
            var bytes = new byte[(int)size];
            stream.ReadExactly(bytes);
            return digest is null || SHA256.HashData(bytes).AsSpan().SequenceEqual(digest) ? new MemoryStream(bytes, writable: false) : null;
        }) ?? throw new IOException("The loose page changed after the scan.");
}
