using System.Buffers;
using System.Security.Cryptography;

namespace MangaOrganizer.Server;

internal static class MediaFiles
{
    private const int ReaderHashBlock = 1024 * 1024;
    private static readonly SemaphoreSlim ReaderReadAhead = new(2);

    public static FileInfo? Resolve(string root, string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath) || Path.IsPathRooted(relativePath)) return null;

        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        return LibraryScanner.Contains(root, fullPath) ? new FileInfo(fullPath) : null;
    }

    public static T? Read<T>(FileInfo file, long size, DateTimeOffset modifiedAt, Func<FileStream, T?> read) where T : class =>
        RegularFile.Read(file, size, modifiedAt.UtcDateTime, handle =>
        {
            using var stream = new FileStream(handle, FileAccess.Read);
            return stream.Length == size ? read(stream) : null;
        });

    public static byte[] Hash(Stream stream, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer.AsSpan(0, read));
            }
            return hash.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static byte[] HashReaderFile(FileStream stream, CancellationToken cancellationToken)
    {
        // Bound extra buffering and worker use. Other requests can keep verifying with the streaming path.
        if (stream.Length < 8L * ReaderHashBlock || Environment.ProcessorCount < 2 || !ReaderReadAhead.Wait(0))
            return Hash(stream, cancellationToken);

        var current = ArrayPool<byte>.Shared.Rent(ReaderHashBlock);
        var next = ArrayPool<byte>.Shared.Rent(ReaderHashBlock);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var handle = stream.SafeFileHandle;
            long offset = 0;
            cancellationToken.ThrowIfCancellationRequested();
            var count = RandomAccess.Read(handle, current.AsSpan(0, ReaderHashBlock), offset);
            while (count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                offset += count;
                var pending = RandomAccess.ReadAsync(handle, next.AsMemory(0, ReaderHashBlock), offset, cancellationToken);
                try
                {
                    hash.AppendData(current.AsSpan(0, count));
                }
                finally
                {
                    // Finish the outstanding read before returning either buffer to the pool.
                    count = pending.AsTask().GetAwaiter().GetResult();
                }
                (current, next) = (next, current);
            }
            return hash.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(current);
            ArrayPool<byte>.Shared.Return(next);
            ReaderReadAhead.Release();
        }
    }
}
