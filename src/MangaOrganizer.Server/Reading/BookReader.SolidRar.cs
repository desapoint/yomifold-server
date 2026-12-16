namespace MangaOrganizer.Server;

internal sealed partial class BookReader
{
    private const int SolidRarReadAheadEntries = 7;
    private const int SolidRarReadAheadBytes = 8 * 1024 * 1024;
    private const int SolidRarHashReadAheadStart = 12;

    private sealed record PageRead(RasterImage Image, List<(string Name, RasterImage Image)>? Ahead = null, bool Cacheable = true)
    {
        public static PageRead? Single(RasterImage? image, bool cacheable = true) =>
            image is null ? null : new(image, Cacheable: cacheable);
    }

    private static PageRead? ReadVerifiedPage(FileStream stream, ArchivePage expected, IReadOnlyList<ArchivePage>? pages,
        int index, CancellationToken cancellationToken)
    {
        using var archive = ArchivePages.Open(stream);
        if (archive is null) return null;
        return pages is not null && CanReadAhead(archive, index)
            ? ReadSolidRarBatch(archive, pages, index, cancellationToken)
            : PageRead.Single(ReadImage(archive, expected, checkChecksum: false));
    }

    private static PageRead? ReadChecksumPage(FileStream stream, ReaderSource source, ArchivePage expected,
        IReadOnlyList<ArchivePage>? pages, int index, RasterImage? cached, CancellationToken cancellationToken)
    {
        using var archive = ArchivePages.Open(stream);
        if (archive is null) return null;
        // Near the beginning the existing page check can cost less than hashing the entire archive.
        if (pages is not null && CanReadAhead(archive, index) &&
            (cached is not null || index >= SolidRarHashReadAheadStart && index < pages.Count - 1))
        {
            // A page CRC can validate an individual read. Reusing or filling a batch requires
            // checking the indexed identity of the whole archive on this same file handle.
            stream.Position = 0;
            var verified = MediaFiles.HashReaderFile(stream, cancellationToken).AsSpan().SequenceEqual(source.Hash);
            stream.Position = 0;
            if (verified)
                return cached is not null ? new(cached) : ReadSolidRarBatch(archive, pages, index, cancellationToken);
        }
        return PageRead.Single(ReadImage(archive, expected, checkChecksum: true), cacheable: false);
    }

    private static bool CanReadAhead(ComicArchive archive, int index) => index > 0 && archive.SolidRar is not null &&
        archive.SequentialDecodedBytes <= MaxDecodedArchiveBytes;

    private static PageRead? ReadSolidRarBatch(ComicArchive archive, IReadOnlyList<ArchivePage> pages, int index,
        CancellationToken cancellationToken)
    {
        var expected = pages[index];
        var upcoming = pages.Skip(index + 1).Take(SolidRarReadAheadEntries).ToDictionary(page => page.Name, StringComparer.Ordinal);
        var prefetched = new List<(string Name, RasterImage Image)>();
        var entriesLeft = SolidRarReadAheadEntries;
        var bytesLeft = (long)SolidRarReadAheadBytes;
        RasterImage? requested = null;
        try
        {
            ArchivePages.VisitSolidRar(archive.SolidRar!, cancellationToken, (name, length, open) =>
            {
                if (requested is null)
                {
                    if (name != expected.Name) return true;
                    var image = ReadSolidRarImage(expected, length, open);
                    requested = image is null ? null : ConvertPage(image);
                    return requested is not null && upcoming.Count > 0;
                }

                if (length < 0 || length > bytesLeft) return false;
                bytesLeft -= length;
                entriesLeft--;
                if (upcoming.Remove(name, out var page) && ReadSolidRarImage(page, length, open) is { } next &&
                    next.MediaType != JpegXl.MediaType)
                    prefetched.Add((name, next));
                return entriesLeft > 0 && upcoming.Count > 0 && bytesLeft > 0;
            });
        }
        catch (Exception error) when (ArchivePages.IsUnreadable(error))
        {
            // A damaged look-ahead entry must not discard a successfully read requested page.
        }
        return requested is null ? null : new(requested, prefetched);
    }

    private static RasterImage? ReadSolidRarImage(ArchivePage expected, long length, Func<Stream> open)
    {
        if (length != expected.Length || length is < 2 or > ArchivePages.MaxPageBytes) return null;
        using var stream = open();
        var image = RasterImage.Read(stream, length, ArchivePages.MaxPageBytes);
        return image?.Width == expected.Width && image.Height == expected.Height ? image : null;
    }
}
