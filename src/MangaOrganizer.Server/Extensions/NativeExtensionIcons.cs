using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using SkiaSharp;

namespace MangaOrganizer.Server;

// Only repository metadata supplies destinations. The HTTP API accepts package identities.
internal sealed class NativeExtensionIcons : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 8 * 1024 * 1024 });
    private readonly SemaphoreSlim workers = new(3);
    private readonly SemaphoreSlim capacity = new(32);

    internal static Uri? Allowed(Uri index, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024) return null;
        Uri icon;
        try { icon = NativeExtensionTransport.ParseUrl(value); }
        catch (NativeExtensionFailure) { return null; }
        if (!icon.AbsolutePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        if (NativeExtensionTransport.SameOrigin(index, icon)) return icon;
        if (!index.IsDefaultPort || index.Host != "raw.githubusercontent.com" ||
            !icon.IsDefaultPort || icon.Host != "cdn.jsdelivr.net") return null;
        var source = index.AbsolutePath.Split('/');
        if (source.Length < 5 || !Regex.IsMatch(source[1], "^[A-Za-z0-9-]+$") ||
            !Regex.IsMatch(source[2], "^[A-Za-z0-9_.-]+$")) return null;
        var prefix = $"/gh/{source[1]}/{source[2]}-source@main/";
        if (!icon.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        const string launcher = @"^(?:(?:src/[A-Za-z0-9_-]+|lib-multisrc)/[A-Za-z0-9_-]+|core/src/main)/res/mipmap-(?:[lmh]|x{1,3}h)dpi/ic_launcher\.png$";
        return Regex.IsMatch(icon.AbsolutePath[prefix.Length..], launcher) ? icon : null;
    }

    internal async Task<byte[]?> GetAsync(NativeExtensionTransport transport, Uri icon, CancellationToken token)
    {
        if (cache.TryGetValue(icon, out byte[]? hit)) return hit;
        if (!await capacity.WaitAsync(0, token)) return null;
        try
        {
            if (!await workers.WaitAsync(TimeSpan.FromSeconds(6), token)) return null;
            try
            {
                if (cache.TryGetValue(icon, out hit)) return hit;
                byte[]? png = null;
                try
                {
                    using var output = new MemoryStream();
                    await transport.FetchAsync(icon, output, 256 * 1024, TimeSpan.FromSeconds(4), token);
                    png = Normalize(output.ToArray());
                }
                catch (Exception e) when (e is NativeExtensionFailure or IOException or ArgumentException or InvalidOperationException)
                {
                    // An optional icon cannot invalidate a working catalog.
                }
                token.ThrowIfCancellationRequested();
                cache.Set(icon, png, new MemoryCacheEntryOptions()
                    .SetAbsoluteExpiration(png == null ? TimeSpan.FromMinutes(2) : TimeSpan.FromHours(2))
                    .SetSize(2560 + (png?.Length ?? 0)));
                return png;
            }
            finally { workers.Release(); }
        }
        finally { capacity.Release(); }
    }

    internal static byte[]? Normalize(byte[] bytes)
    {
        if (bytes.Length < 33 || bytes.Length > 256 * 1024 ||
            !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 512 ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 512) return null;
        // Discard optional profiles, animation frames and text before decoding.
        using var clean = new MemoryStream();
        clean.Write(bytes, 0, 8);
        int offset = 8;
        while (offset <= bytes.Length - 12)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset));
            if (length < 0 || length > bytes.Length - offset - 12) return null;
            var kind = bytes.AsSpan(offset + 4, 4);
            if (kind.SequenceEqual("IHDR"u8) && (offset != 8 || length != 13)) return null;
            if (kind.SequenceEqual("tRNS"u8) || kind.SequenceEqual("IHDR"u8) || kind.SequenceEqual("IDAT"u8) ||
                kind.SequenceEqual("PLTE"u8) || kind.SequenceEqual("IEND"u8))
                clean.Write(bytes, offset, length + 12);
            offset += length + 12;
            if (!kind.SequenceEqual("IEND"u8)) continue;
            if (length != 0 || offset != bytes.Length) return null;
            using var bitmap = SKBitmap.Decode(clean.ToArray());
            if (bitmap == null) return null;
            var scale = Math.Min(1d, 96d / Math.Max(bitmap.Width, bitmap.Height));
            using var resized = bitmap.Resize(new SKImageInfo(Math.Max(1, (int)(bitmap.Width * scale)),
                Math.Max(1, (int)(bitmap.Height * scale))), SKSamplingOptions.Default);
            using var encoded = resized?.Encode(SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray();
        }
        return null;
    }

    public void Dispose()
    {
        cache.Dispose();
        workers.Dispose();
        capacity.Dispose();
    }
}
