using MangaOrganizer.Server;
using System.Text.Json;

internal static class ReaderPolicySmoke
{
    static readonly Guid Work = Guid.Parse("11111111-1111-4111-8111-111111111111");
    static DiscoverySource Key(string source) =>
        new(MangaDexDiscovery.Package, MangaDexDiscovery.Signer, source, MangaDexDiscovery.Stock169);

    internal static async Task<ReaderBridge> Transcript(string source, byte[] frames, Action<ReaderPermission>? check = null)
    {
        using var input = new MemoryStream(frames);
        byte[] Read()
        {
            byte[] size = new byte[4];
            input.ReadExactly(size);
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(size);
            if (length is <= 0 or > 8192) throw new InvalidDataException();
            var data = new byte[length];
            input.ReadExactly(data);
            return data;
        }
        var catalog = Read();
        var selected = Guid.Parse("22222222-2222-4222-8222-222222222222");
        int count = 0;
        var release = new ReaderRelease(Key(source), Work, selected, 1,
            InstalledSourceWorker.FactoryLanguage(Key(source))!, 2);
        var grants = new HashSet<ReaderPermission> { new(release, ReaderOperation.Manifest), new(release, ReaderOperation.Image) };
        var layout = await StockReaderPolicy.PrepareOffline(Key(source), Work, selected, catalog,
            (uri, _) =>
            {
                if (!uri.Query.StartsWith($"?limit=10&offset={count++ * 10}&", StringComparison.Ordinal) ||
                    !uri.Query.Contains("&contentRating%5B%5D=safe&")) throw new InvalidDataException();
                return Task.FromResult(Read());
            }, permission =>
            {
                if (!grants.Contains(permission)) throw new InvalidDataException();
                check?.Invoke(permission);
            }, (uri, _) =>
            {
                if (count != 2 || uri.AbsoluteUri != $"https://api.mangadex.org/at-home/server/{selected:D}")
                    throw new InvalidDataException();
                return Task.FromResult(Read());
            }, default);
        if (input.Position != input.Length) throw new InvalidDataException();
        return layout;
    }

    internal static async Task VerifyReport(ReaderBridge layout, string report)
    {
        var parts = report.Split('\t');
        var row = layout.Release;
        if (parts.Length != 7 || parts[0] != "\u0001\u0002\u0003R1" || parts[1] != row.Language ||
            parts[2] != $"/manga/{row.Work:D}" || parts[3] != $"/chapter/{row.Chapter:D}" || parts[6] != "factory=62")
            throw new InvalidDataException();
        using var bitmap = new SkiaSharp.SKBitmap(16, 16);
        for (int index = 0; index < row.Pages; index++)
        {
            bitmap.Erase(index == 0 ? SkiaSharp.SKColors.Red : SkiaSharp.SKColors.Green);
            using var jpeg = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
            var image = await layout.Read(parts[4..^1], index, (uri, type, limit, token) =>
            {
                string name = index == 0 ? "one.jpg" : "two.jpg";
                if (uri.AbsoluteUri != $"https://pages.example.invalid/data/{new string('a', 32)}/{name}")
                    throw new InvalidDataException();
                return Task.FromResult(jpeg.ToArray());
            }, default);
            if (!image.Bytes.SequenceEqual(jpeg.ToArray())) throw new InvalidDataException();
        }
    }

    internal static async Task BridgeControls(string source, byte[] frames, string report)
    {
        var paths = report.Split('\t')[4..^1];
        bool manifest = false, image = true;
        void Check(ReaderPermission permission)
        {
            if (!(permission.Operation switch
                {
                    ReaderOperation.Manifest => manifest,
                    ReaderOperation.Image => image,
                    _ => false
                })) throw new UnauthorizedAccessException();
        }
        static async Task Denied(Func<Task> action)
        {
            try { await action(); }
            catch (UnauthorizedAccessException) { return; }
            throw new Exception("Missing independent reader authorization");
        }
        await Denied(() => Transcript(source, frames, Check));
        manifest = true;
        image = false;
        var bridge = await Transcript(source, frames, Check);
        int requests = 0;
        using var bitmap = new SkiaSharp.SKBitmap(16, 16);
        bitmap.Erase(SkiaSharp.SKColors.Green);
        using var jpeg = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
        Task<byte[]> Fetch(Uri uri, string type, int limit, CancellationToken token)
        {
            requests++;
            image = false;
            return Task.FromResult(jpeg.ToArray());
        }
        await Denied(() => bridge.Read(paths, 0, Fetch, default));
        image = true;
        manifest = false;
        await Denied(() => bridge.Read(paths, 0, Fetch, default));
        await Denied(() => Task.FromResult(bridge.Frames()));
        if (requests != 0) throw new Exception("Grant denial reached transport");
        manifest = true;
        await Denied(() => bridge.Read(paths, 0, Fetch, default));
        if (requests != 1) throw new Exception("Image revocation was not exercised");
        image = true;
        using var stop = new CancellationTokenSource();
        try
        {
            await bridge.Read(paths, 1, (_, _, _, _) =>
            {
                stop.Cancel();
                return Task.FromResult(jpeg.ToArray());
            }, stop.Token);
            throw new Exception("Cancelled image returned");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal static async Task Controls()
    {
        var key = Key("2499283573021220255");
        byte[] Title(string rating) => JsonSerializer.SerializeToUtf8Bytes(new { result = "ok", data = new[] {
            new { type = "manga", id = Work, attributes = new { contentRating = rating } } } });
        async Task Deny(Func<Task> test)
        {
            try { await test(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Unsafe evidence accepted");
        }
        int calls = 0;
        Task<IReadOnlyList<ReaderRelease>> Load(string fault) =>
            StockReaderPolicy.Feed(key, Work, Title(fault == "title" ? "suggestive" : "safe"), (uri, _) =>
            {
                int offset = 10 * calls++;
                if (calls > 2 || !uri.Query.Contains($"limit=10&offset={offset}&translatedLanguage%5B%5D=en&contentRating%5B%5D=safe&") ||
                    uri.Query.Split("contentRating").Length != 2) throw new Exception("Unexpected request");
                var data = Enumerable.Range(offset, offset == 0 ? 10 : 1).Select(i => new
                {
                    type = "chapter", id = $"22222222-2222-4222-8222-{(fault == "repeat" && i == 10 ? 0 : i):D12}",
                    relationships = new[] { new { type = "manga", id = fault == "parent" ? Guid.Empty : Work } },
                    attributes = new { version = 1, pages = 2, translatedLanguage = fault == "language" ? "fr" : "en",
                        contentRating = fault == "rating" && i == 10 ? "erotica" : "safe",
                        externalUrl = fault == "external" ? "https://other.invalid" : null, isUnavailable = false }
                });
                return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new { result = "ok", response = "collection",
                    total = fault == "large" ? 51 : fault == "changed" && offset > 0 ? 12 : 11, limit = 10,
                    offset = fault == "offset" ? 1 : offset, data = fault == "short" ? data.Take(1) : data }));
            }, default);
        foreach (string fault in new[] { "title", "rating", "parent", "repeat", "language", "external", "large", "changed", "offset", "short" })
        {
            calls = 0;
            await Deny(() => Load(fault));
            if (fault == "title" && calls != 0) throw new Exception("Feed before safe title");
        }
        calls = 0;
        var rows = await Load("");
        if (calls != 2 || rows.Count != 11 || !rows[^1].Chapter.ToString().EndsWith("0010")) throw new Exception();
        var release = rows[0];
        ReaderLayout Layout(string origin, string name) => StockReaderPolicy.OfflineManifest(release,
            JsonSerializer.SerializeToUtf8Bytes(new { result = "ok", baseUrl = origin,
                chapter = new { hash = new string('a', 32), data = new[] { "one.jpg", name } } }));
        const string approved = "https://pages.example.invalid";
        foreach (var host in new[] { "http://pages.example.invalid", approved + "@localhost", approved + ".evil.invalid", "https://127.0.0.1" })
            await Deny(() => Task.FromResult(Layout(host, "two.jpg")));
        foreach (var file in new[] { "../two.jpg", "%2ftwo.jpg", "one.jpg", "two.jpg?key=x", "//other.invalid/two.jpg" })
            await Deny(() => Task.FromResult(Layout(approved, file)));
        var layout = Layout(approved, "two.jpg");
        var paths = new[] { "one.jpg", "two.jpg" }.Select(name => $"/data/{new string('a', 32)}/{name}").ToArray();
        layout.Match(release, paths);
        await Deny(() => { layout.Match(rows[1], paths); return Task.CompletedTask; });
        await Deny(() => { layout.Match(release with { Version = 2 }, paths); return Task.CompletedTask; });
        await Deny(() => { layout.Match(release, paths.Reverse().ToArray()); return Task.CompletedTask; });
        await Deny(() => { Layout(approved, "changed.jpg").Match(release, paths); return Task.CompletedTask; });
        using var bitmap = new SkiaSharp.SKBitmap(16, 16);
        bitmap.Erase(SkiaSharp.SKColors.Blue);
        using var jpeg = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
        int reads = 0;
        Task<byte[]> Fetch(Uri uri, string type, int limit, CancellationToken token)
        {
            if (uri.AbsoluteUri != approved + paths[1] || type != "image/jpeg" || limit != ReviewedPageTransfer.PageLimit)
                throw new Exception("Unexpected image request");
            reads++;
            return Task.FromResult(jpeg.ToArray());
        }
        await Deny(() => layout.Read(release, paths, 2, () => {}, Fetch, default));
        await Deny(() => layout.Read(release, [paths[0], "//other.invalid"], 1, () => {}, Fetch, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await layout.Read(release, paths, 1, () => {}, Fetch, cancelled.Token);
            throw new Exception("Cancelled image request accepted");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        if (reads != 0) throw new Exception("Image requested before validation");
        var payload = await layout.Read(release, paths, 1, () => {}, Fetch, default);
        if (reads != 1 || !payload.Bytes.SequenceEqual(jpeg.ToArray())) throw new Exception();
        int checks = 0;
        await Deny(() => layout.Read(release, paths, 1, () =>
        {
            if (++checks > 1) throw new InvalidDataException();
        }, Fetch, default));
        await Deny(() => layout.Read(release, paths, 1, () => {}, (_, _, _, _) => Task.FromResult(new byte[24]), default));
        Console.WriteLine("Safe title, paged release identity, manifest origin and ordered layout checks passed.");
    }
}
