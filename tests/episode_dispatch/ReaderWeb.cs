using SkiaSharp;

namespace MangaOrganizer.Server;

internal sealed partial class NativeExtensionStore
{
    private string? stockReaderRoot;
    private const string StockWork = "11111111-1111-4111-8111-111111111111";
    private static readonly DiscoverySource StockKey = new(MangaDexDiscovery.Package, MangaDexDiscovery.Signer,
        "2499283573021220255", MangaDexDiscovery.Stock169);

    private async Task SeedReader(string root, string work)
    {
        var key = StockKey;
        NativeExtensionSource[] rows = [new(key.SourceId, "MangaDex", "en")];
        var entry = new NativeExtensionEntry(key.Package, "MangaDex", 106009, "1.6.9", "1.6", "https://example.invalid", rows);
        var apk = ArtifactPath(key.PackageSha256);
        File.Copy(Path.Combine(root, "tachiyomi-all.mangadex-v1.6.9.apk"), apk);
        if (await verifier.VerifyAsync(apk, entry, key.Signer, default) != key.PackageSha256)
            throw new InvalidDataException();
        using var db = Open();
        Execute(db, null, """
            INSERT INTO native_extension_installed VALUES ($pkg,'fixture','https://example.invalid','MangaDex',106009,'1.6.9','1.6',$signer,$sha,$sources,'now','verified-stored-runtime-unavailable');
            INSERT INTO extension_work_link VALUES ($pkg,$src,$remote,$signer,$sha,$work,'now');
            """, ("$pkg", key.Package), ("$src", key.SourceId), ("$signer", key.Signer),
            ("$sha", key.PackageSha256), ("$sources", Serialize(rows)), ("$remote", StockWork), ("$work", work));
    }

    partial void ResolveReaderProfile(ExtensionSelection hit, ref ReaderProfile? profile)
    {
        if (stockReaderRoot == null || hit.Source != StockKey || hit.RemoteId != StockWork) return;
        using var file = File.OpenRead(Path.Combine(stockReaderRoot, "factory-en-reader.bin"));
        byte[] Frame()
        {
            var header = new byte[4];
            file.ReadExactly(header);
            int n = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header);
            if (n is < 1 or > 8192) throw new InvalidDataException();
            var body = new byte[n];
            file.ReadExactly(body);
            return body;
        }
        var catalog = Frame();
        var first = Frame();
        var second = Frame();
        var manifest = Frame();
        if (file.Position != file.Length) throw new InvalidDataException();
        var release = new ReaderRelease(StockKey, Guid.Parse(StockWork),
            Guid.Parse("22222222-2222-4222-8222-222222222222"), 1, "en", 2);
        Task<ReaderReply> Fetch(Uri uri, string type, int limit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] bytes;
            if (uri.AbsolutePath == $"/manga/{StockWork}/feed" && uri.Host == "api.mangadex.org" &&
                uri.Query.Contains("&contentRating%5B%5D=safe&"))
                bytes = uri.Query.Contains("&offset=0&") ? first :
                    uri.Query.Contains("&offset=10&") ? second : throw new InvalidDataException();
            else if (uri.AbsoluteUri == $"https://api.mangadex.org/at-home/server/{release.Chapter:D}") bytes = manifest;
            else
            {
                const string prefix = "https://pages.example.invalid/data/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/";
                using var image = new SKBitmap(64, 90);
                image.Erase(uri.AbsoluteUri switch
                {
                    prefix + "one.jpg" => SKColors.Blue,
                    prefix + "two.jpg" => SKColors.Green,
                    _ => throw new InvalidDataException()
                });
                using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 90);
                bytes = jpeg.ToArray();
            }
            return Task.FromResult(new ReaderReply(uri, 200, type, bytes));
        }
        profile = new(release, "Chapter 1 · Sample", catalog, Fetch, Fetch, Fetch);
    }
}

// The isolated WebUI build only. No outbound search route in this build.
internal sealed partial class InstalledSourceWorker
{
    private static async Task<byte[]> Fixture(string name, CancellationToken token)
    {
        if (name != "factory-preview-full.bin") throw new InvalidDataException();
        var root = Environment.GetEnvironmentVariable("OFFLINE_READER_INPUTS") ?? throw new InvalidDataException();
        var bytes = await File.ReadAllBytesAsync(Path.Combine(root, name), token);
        if (bytes.Length is < 8193 or > 16352) throw new InvalidDataException();
        return System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(bytes)
            .Replace("11111111-1111-4111-8111-000000000000", "11111111-1111-4111-8111-111111111111"));
    }
}
