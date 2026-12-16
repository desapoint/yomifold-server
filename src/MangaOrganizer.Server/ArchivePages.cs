using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace MangaOrganizer.Server;

internal sealed record ComicEntry(string FullName, long Length, Func<Stream> Open, uint? Checksum,
    (int Width, int Height)? Dimensions = null, Func<RasterImage?>? Render = null)
{
    public string Name => Path.GetFileName(FullName);
}

internal sealed class ComicArchive(IDisposable backend, IReadOnlyList<ComicEntry> entries, bool preservePageOrder = false) : IDisposable
{
    public IReadOnlyList<ComicEntry> Entries { get; } = entries;
    public bool PreservePageOrder { get; } = preservePageOrder;
    public RarArchive? SolidRar { get; init; }
    public long? SequentialDecodedBytes { get; init; }
    public bool HasRejectedPages { get; init; }
    public void Dispose() => backend.Dispose();
}

internal static class ArchivePages
{
    internal const int MaxEntryCount = 4096;
    internal const uint MaxCentralDirectory = 4 * 1024 * 1024;
    internal const int MaxPageBytes = 64 * 1024 * 1024;
    private static readonly StringComparer PageOrder = CultureInfo.InvariantCulture.CompareInfo.GetStringComparer(
        CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    public static bool Supports(string extension) => extension is "cbz" or "zip" or "cbr" or "rar" or "cb7" or "7z" or "pdf" or "epub" or LooseImagePages.Format;

    public static ComicArchive? Open(Stream stream, bool inspectStructure = false)
    {
        IDisposable? backend = null;
        try
        {
            RarArchive? solidRar = null;
            Span<byte> signature = stackalloc byte[8];
            stream.Position = 0;
            var count = stream.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false);
            if (signature[..count].StartsWith("%PDF-"u8)) return PdfPages.Open(stream);
            var isSevenZip = signature[..count].StartsWith<byte>([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]);
            var isRar4 = signature[..count].StartsWith("Rar!\u001a\u0007\0"u8);
            var isRar5 = signature[..count].StartsWith("Rar!\u001a\u0007\u0001\0"u8);
            IEnumerable<ComicEntry> entries;
            long? sequentialBytes = null;
            var rejectedPages = false;
            if (isRar4 || isRar5)
            {
                if (!RarBounds.CanOpen(stream, isRar5)) return null;
                stream.Position = 0;
                var rar = RarArchive.Open(stream, new ReaderOptions { LeaveStreamOpen = true });
                backend = rar;
                var solid = rar.IsSolid;
                if (solid && rar.Entries.Any(entry => entry.IsEncrypted || !entry.IsComplete)) return null;
                if (solid)
                {
                    solidRar = rar;
                    sequentialBytes = TotalDecodedBytes(rar.Entries.Where(entry => !entry.IsDirectory).Select(entry => entry.Size));
                }
                rejectedPages = inspectStructure && rar.Entries.Any(entry => !entry.IsDirectory && (entry.IsEncrypted || !entry.IsComplete) &&
                    entry.Key is { } name && RasterImage.IsPageName(name));
                entries = rar.Entries.Where(entry => !entry.IsDirectory && entry.IsComplete && !entry.IsEncrypted && entry.Key is not null)
                    .Select(entry => new ComicEntry(entry.Key!.Replace('\\', '/'), entry.Size, solid ? () => OpenSolidRarPage(rar, entry) : entry.OpenEntryStream, RarChecksum(entry)));
            }
            else if (isSevenZip)
            {
                if (!SevenZipBounds.CanOpen(stream)) return null;
                stream.Position = 0;
                var sevenZip = SevenZipArchive.Open(stream, new ReaderOptions { LeaveStreamOpen = true });
                backend = sevenZip;
                if (inspectStructure) sequentialBytes = TotalDecodedBytes(sevenZip.Entries.Where(entry => !entry.IsDirectory).Select(entry => entry.Size));
                rejectedPages = inspectStructure && sevenZip.Entries.Any(entry => !entry.IsDirectory && !entry.IsAnti && entry.IsEncrypted &&
                    entry.Key is { } name && RasterImage.IsPageName(name));
                entries = sevenZip.Entries.Where(entry => !entry.IsDirectory && !entry.IsAnti && !entry.IsEncrypted && entry.Key is not null)
                    .Select(entry => new ComicEntry(entry.Key!.Replace('\\', '/'), entry.Size, entry.OpenEntryStream, null));
            }
            else
            {
                var zip = OpenZip(stream);
                if (zip is null) return null;
                backend = zip;
                rejectedPages = inspectStructure && zip.Entries.Any(entry => ((entry.ExternalAttributes >> 16) & 0xF000) is not (0 or 0x8000 or 0x4000) &&
                    RasterImage.IsPageName(entry.FullName));
                entries = zip.Entries.Where(entry => ((entry.ExternalAttributes >> 16) & 0xF000) is 0 or 0x8000)
                    .Select(entry => new ComicEntry(entry.FullName.Replace('\\', '/'), entry.Length, entry.Open, entry.Crc32));
                if (EpubPages.IsEpub(zip))
                {
                    var epub = EpubPages.Open(zip, entries.Where(entry => IsSafeName(entry.FullName)).ToArray());
                    if (epub is not null) backend = null;
                    return epub;
                }
            }
            var accepted = new List<ComicEntry>();
            foreach (var entry in entries)
            {
                if (IsSafeName(entry.FullName)) accepted.Add(entry);
                // Finder metadata, thumbnails, and hidden files are intentional reader exclusions.
                else if (inspectStructure && RasterImage.IsPageName(entry.FullName) &&
                    (entry.FullName.Contains(':') || entry.FullName.Contains('\0') || entry.FullName.Split('/').Any(part => part is ".." or "")))
                    rejectedPages = true;
            }
            var result = new ComicArchive(backend, accepted)
            {
                SolidRar = solidRar, SequentialDecodedBytes = sequentialBytes, HasRejectedPages = rejectedPages,
            };
            backend = null;
            return result;
        }
        catch (Exception error) when (IsUnreadable(error) || error is ArgumentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
        finally
        {
            backend?.Dispose();
        }
    }

    private static long TotalDecodedBytes(IEnumerable<long> lengths)
    {
        long total = 0;
        foreach (var length in lengths)
        {
            if (length < 0 || length > long.MaxValue - total) return long.MaxValue;
            total += length;
        }
        return total;
    }

    // Let the decoder advance in physical order. The entry stream is scoped to a single visit.
    internal static void VisitSolidRar(RarArchive rar, CancellationToken cancellationToken,
        Func<string, long, Func<Stream>, bool> visit)
    {
        using var reader = rar.ExtractAllEntries();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.MoveToNextEntry()) break;
            if (!reader.Entry.IsDirectory && reader.Entry.Key is { } name &&
                !visit(name.Replace('\\', '/'), reader.Entry.Size, reader.OpenEntryStream)) break;
        }
    }

    private static Stream OpenSolidRarPage(RarArchive rar, RarArchiveEntry expected)
    {
        using var reader = rar.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            if (reader.Entry.IsDirectory || reader.Entry.Key != expected.Key) continue;
            using var entry = reader.OpenEntryStream();
            var bytes = new byte[(int)expected.Size];
            entry.ReadExactly(bytes);
            if (entry.ReadByte() >= 0) throw new InvalidDataException("RAR entry exceeded its declared size.");
            return new MemoryStream(bytes, writable: false);
        }
        throw new InvalidDataException("RAR entry could not be located.");
    }

    private static uint? RarChecksum(RarArchiveEntry entry)
    {
        try
        {
            return (uint)entry.Crc;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static ZipArchive? OpenZip(Stream stream)
    {
        // Read the bounded ZIP footer before ZipArchive loads the central directory.
        const int footerSize = 22;
        if (stream.Length < footerSize) return null;

        var buffer = new byte[(int)Math.Min(stream.Length, ushort.MaxValue + footerSize)];
        var tailOffset = stream.Length - buffer.Length;
        stream.Position = tailOffset;
        stream.ReadExactly(buffer);
        for (var offset = buffer.Length - footerSize; offset >= 0; offset--)
        {
            ReadOnlySpan<byte> footer = buffer.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != 0x06054B50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(footer[20..]) != footer.Length - footerSize)
            {
                continue;
            }

            var entries = BinaryPrimitives.ReadUInt16LittleEndian(footer[10..]);
            var directorySize = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]);
            var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(footer[8..]) != entries || entries > MaxEntryCount ||
                directorySize > MaxCentralDirectory || (long)directoryOffset + directorySize != tailOffset + offset)
            {
                return null;
            }

            stream.Position = 0;
            return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }

        return null;
    }

    public static IEnumerable<ComicEntry> Entries(ComicArchive archive) => archive.PreservePageOrder ? archive.Entries : archive.Entries
        .Where(entry => RasterImage.IsPageName(entry.FullName))
        .GroupBy(entry => entry.FullName, StringComparer.Ordinal)
        .Where(group => group.Count() == 1)
        .Select(group => group.Single())
        .OrderBy(entry => entry.FullName, PageOrder)
        .ThenBy(entry => entry.FullName, StringComparer.Ordinal);

    public static RasterImage? Read(ComicEntry entry, int maxBytes)
    {
        if (entry.Length > maxBytes) return null;
        if (entry.Render is { } render) return render();

        try
        {
            using var stream = entry.Open();
            return RasterImage.Read(stream, entry.Length, maxBytes);
        }
        catch (Exception error) when (IsUnreadable(error))
        {
            return null;
        }
    }

    public static (int Width, int Height)? ReadPageSize(ComicEntry entry, int maxBytes)
    {
        if (entry.Dimensions is { } size) return size;
        if (entry.Length is < 2 || entry.Length > maxBytes) return null;
        try
        {
            using var stream = entry.Open();
            return RasterImage.ReadPageSize(stream, (int)entry.Length);
        }
        catch (Exception error) when (IsUnreadable(error))
        {
            return null;
        }
    }

    public static bool IsUnreadable(Exception error) => error is IOException or InvalidDataException or NotSupportedException or
        System.Xml.XmlException or InvalidFormatException or IncompleteArchiveException or MultipartStreamRequiredException or System.Security.Cryptography.CryptographicException;

    private static bool IsSafeName(string name) => !name.Contains(':') && !name.Contains('\0') &&
        name.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase));
}
