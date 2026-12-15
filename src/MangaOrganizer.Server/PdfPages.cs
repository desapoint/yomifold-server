using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SkiaSharp;

namespace MangaOrganizer.Server;

internal static class PdfPages
{
    private const int MaxPdfBytes = 128 * 1024 * 1024;
    private const int MaxEdge = 2400;
    private static readonly object Gate = new();
    private static bool initialized;

    public static ComicArchive? Open(Stream stream)
    {
        var length = stream.Length;
        if (length is <= 0 or > MaxPdfBytes) return null;
        var bytes = new byte[(int)length];
        stream.Position = 0;
        stream.ReadExactly(bytes);
        return Open(bytes);
    }

    internal static bool CanBufferForVerification(Stream stream)
    {
        if (stream.Length is <= 0 or > MaxPdfBytes) return false;
        Span<byte> header = stackalloc byte[5];
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        stream.Position = 0;
        return read == header.Length && header.SequenceEqual("%PDF-"u8);
    }

    internal static ComicArchive? OpenVerified(Stream stream, byte[] expectedHash, CancellationToken cancellationToken)
    {
        var length = stream.Length;
        if (length is <= 0 or > MaxPdfBytes) return null;
        var bytes = new byte[(int)length];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int blockSize = 1024 * 1024;
        for (var offset = 0; offset < bytes.Length; offset += blockSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = bytes.AsSpan(offset, Math.Min(blockSize, bytes.Length - offset));
            stream.ReadExactly(block);
            hash.AppendData(block);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return hash.GetHashAndReset().AsSpan().SequenceEqual(expectedHash) ? Open(bytes) : null;
    }

    private static ComicArchive? Open(byte[] bytes)
    {
        var document = new Document(bytes);
        try
        {
            var entries = document.Entries();
            if (entries.Length > 0) return new ComicArchive(document, entries, preservePageOrder: true);
        }
        catch
        {
            document.Dispose();
            throw;
        }
        document.Dispose();
        return null;
    }

    private sealed class Document : IDisposable
    {
        private GCHandle buffer;
        private nint handle;

        public Document(byte[] bytes)
        {
            lock (Gate)
            {
                if (!initialized)
                {
                    FPDF_InitLibrary();
                    initialized = true;
                }
                buffer = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                try { handle = FPDF_LoadMemDocument64(buffer.AddrOfPinnedObject(), (nuint)bytes.Length, 0); }
                catch { buffer.Free(); throw; }
            }
        }

        public ComicEntry[] Entries()
        {
            lock (Gate)
            {
                if (handle == 0) return [];
                var count = FPDF_GetPageCount(handle);
                if (count is < 1 or > ArchivePages.MaxEntryCount) return [];
                var pages = new List<ComicEntry>(count);
                for (var index = 0; index < count; index++)
                {
                    if (FPDF_GetPageSizeByIndexF(handle, index, out var size) == 0 ||
                        !float.IsFinite(size.Width) || !float.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
                        return [];
                    var scale = Math.Min(2f, MaxEdge / Math.Max(size.Width, size.Height));
                    var width = Math.Max(1, (int)Math.Round(size.Width * scale));
                    var height = Math.Max(1, (int)Math.Round(size.Height * scale));
                    var number = index;
                    pages.Add(new($"page-{number + 1:D4}.jpg", 0, () => Stream.Null, null,
                        (width, height), () => Render(number, width, height)));
                }
                return pages.ToArray();
            }
        }

        private RasterImage? Render(int index, int width, int height)
        {
            lock (Gate)
            {
                var page = FPDF_LoadPage(handle, index);
                if (page == 0) return null;
                try
                {
                    using var pixels = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                    var bitmap = FPDFBitmap_CreateEx(width, height, 3, pixels.GetPixels(), pixels.RowBytes); // BGRx, with an opaque white background
                    if (bitmap == 0) return null;
                    try
                    {
                        FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF);
                        FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, 0);
                        using var jpeg = pixels.Encode(SKEncodedImageFormat.Jpeg, 90);
                        return jpeg is null ? null : new(jpeg.ToArray(), "image/jpeg", width, height);
                    }
                    finally { FPDFBitmap_Destroy(bitmap); }
                }
                finally { FPDF_ClosePage(page); }
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (handle != 0)
                {
                    FPDF_CloseDocument(handle);
                    handle = 0;
                }
                if (buffer.IsAllocated) buffer.Free();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PageSize { public float Width; public float Height; }

    private const string Native = "pdfium";
    [DllImport(Native)] private static extern void FPDF_InitLibrary();
    [DllImport(Native)] private static extern nint FPDF_LoadMemDocument64(nint data, nuint size, nint password);
    [DllImport(Native)] private static extern void FPDF_CloseDocument(nint document);
    [DllImport(Native)] private static extern int FPDF_GetPageCount(nint document);
    [DllImport(Native)] private static extern int FPDF_GetPageSizeByIndexF(nint document, int index, out PageSize size);
    [DllImport(Native)] private static extern nint FPDF_LoadPage(nint document, int index);
    [DllImport(Native)] private static extern void FPDF_ClosePage(nint page);
    [DllImport(Native)] private static extern nint FPDFBitmap_CreateEx(int width, int height, int format, nint scan, int stride);
    [DllImport(Native)] private static extern void FPDFBitmap_Destroy(nint bitmap);
    [DllImport(Native)] private static extern int FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, nuint color);
    [DllImport(Native)] private static extern void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y, int width, int height, int rotation, int flags);
}
