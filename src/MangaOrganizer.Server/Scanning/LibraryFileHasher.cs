using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace MangaOrganizer.Server;

internal sealed record IndexedDigest(byte[] Digest, string? Stamp, string? Chapters, string? ChapterSource, bool Reused = false)
{
    public string? ObservationStamp { get; init; }
    public ArchiveExtractionEvidence? Extraction { get; init; }
}

internal sealed class ScanSourceChangedException(string message = "A source file changed during the scan.",
    string? relativePath = null) : IOException(message)
{
    public string? RelativePath { get; } = relativePath;
}

internal static class LibraryFileHasher
{
    public static byte[]? Read(FileInfo file, long size, DateTime modifiedAt, byte[] buffer, CancellationToken cancellationToken,
        Action<int>? onBytesRead = null) =>
        RegularFile.Read(file, size, modifiedAt, handle => ReadDigest(handle, size, buffer, cancellationToken, onBytesRead));

    public static IndexedDigest? ReadForIndex(FileInfo file, long size, DateTime modifiedAt, byte[] buffer,
        CancellationToken cancellationToken, Action<int>? onBytesRead, string? volumePath, IndexedDigest? cached, bool refreshEvidence,
        Func<byte[], bool>? needsExtraction = null)
    {
        var observed = false;
        var result = RegularFile.Read(file, size, modifiedAt, handle =>
        {
            var stamp = RegularFile.ScanStamp(handle);
            var reuse = stamp is not null && cached?.Stamp == stamp;
            var digest = reuse ? cached!.Digest : ReadDigest(handle, size, buffer, cancellationToken, onBytesRead);
            if (digest is null) return null;
            observed = true;
            var observation = stamp is null && needsExtraction is not null ? RegularFile.ObservationStamp(handle) : null;
            var detectCoverage = volumePath is not null && (!reuse || refreshEvidence);
            var extract = needsExtraction?.Invoke(digest) == true;
            DetectedVolumeChapters? coverage = null;
            ArchiveExtractionEvidence? extraction = null;
            if (detectCoverage || extract)
            {
                try
                {
                    using var stream = new FileStream(handle, FileAccess.Read);
                    using var archive = ArchivePages.Open(stream, inspectStructure: extract);
                    if (detectCoverage) coverage = VolumeChapterDetection.Read(archive, volumePath!, cancellationToken);
                    if (extract) extraction = ArchiveStructureExtractor.Read(archive, cancellationToken);
                }
                catch (Exception error) when (ArchivePages.IsUnreadable(error))
                {
                    // An I/O failure does not invalidate a verified digest. Leave
                    // extraction absent so a later scan can retry it.
                }
            }
            var indexed = reuse && !refreshEvidence ? cached! with { Reused = true } :
                new IndexedDigest(digest, stamp, coverage is null ? null : JsonSerializer.Serialize(coverage.Chapters), coverage?.Source, reuse);
            return indexed with { ObservationStamp = observation, Extraction = extraction };
        });
        if (result is null && observed && needsExtraction is not null) throw new ScanSourceChangedException();
        return result;
    }

    internal static bool MatchesObservation(FileInfo file, long size, DateTime modifiedAt, byte[] buffer,
        CancellationToken cancellationToken, byte[] expectedDigest, string? stamp, string? observation) =>
        RegularFile.Read(file, size, modifiedAt, handle =>
        {
            var current = stamp is not null ? RegularFile.ScanStamp(handle) : RegularFile.ObservationStamp(handle);
            var expected = stamp ?? observation;
            if (expected is not null && current is not null) return current == expected ? expectedDigest : null;
            var digest = ReadDigest(handle, size, buffer, cancellationToken, null);
            return digest.AsSpan().SequenceEqual(expectedDigest) ? digest : null;
        }) is not null;

    private static byte[]? ReadDigest(SafeFileHandle handle, long size, byte[] buffer, CancellationToken cancellationToken, Action<int>? onBytesRead)
    {
        // Use offset-based reads so the handle remains open for validation after hashing.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long position = 0;
        while (position < size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, size - position)), position);
            if (read == 0)
            {
                return null;
            }

            hash.AppendData(buffer.AsSpan(0, read));
            onBytesRead?.Invoke(read);
            position += read;
        }

        return RandomAccess.GetLength(handle) == size ? hash.GetHashAndReset() : null;
    }
}
