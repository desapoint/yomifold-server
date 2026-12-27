using MangaOrganizer.Server;
using SkiaSharp;
using System.IO.Compression;
using System.Text.Json;

internal static class ReviewedTransferSmoke
{
    private sealed class GeneratedProvider(byte[] image) : IReviewedPageProvider
    {
        public Task<PageSession> OpenAsync(TransferGrant grant, Action authorize, CancellationToken token)
        {
            authorize();
            int next = 0;
            return Task.FromResult(new PageSession((index, limit, ct) =>
            {
                if (index != next++ || limit < image.Length) throw new InvalidDataException();
                return Task.FromResult(new PagePayload(image,"image/png"));
            }, ct => next == grant.Release.Pages ? Task.CompletedTask : throw new InvalidDataException()));
        }
    }

    internal static async Task Run(string data, NativeExtensionStore store, Guid owner, TransferKey key)
    {
        const string origin = "https://uploads.mangadex.org";
        string[] files = ["1.png","2.png","3.png","4.png"];
        byte[] Plan(string host, string[] names) => JsonSerializer.SerializeToUtf8Bytes(new {
            result = "ok", baseUrl = host, chapter = new { hash = new string('a', 32), data = names }
        });
        foreach (var bad in new[] { Plan("http://uploads.mangadex.org",files), Plan(origin+".invalid",files),
            Plan("https://127.0.0.1",files), Plan(origin+"/../",files), Plan(origin,["../x.png","a.png","b.png","c.png"]),
            Plan(origin,["a.png","a.png","b.png","c.png"]), Plan(origin,["a.png"]) })
        {
            try { MangaDexPageProvider.Plan(bad,4); throw new Exception("Invalid transfer plan accepted."); }
            catch (InvalidDataException) { }
        }
        using var bitmap = new SKBitmap(16,16);
        bitmap.Erase(SKColors.Gold);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png,100);
        var png = encoded.ToArray();
        foreach (var invalid in new[] { png[..^4], new byte[ReviewedPageTransfer.PageLimit+1], "<html>"u8.ToArray() })
        {
            try { ReviewedPageTransfer.Validate(invalid,"image/png"); throw new Exception("Invalid page accepted."); }
            catch (InvalidDataException) { }
        }
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new ReviewedPageTransfer(new MangaDexPageProvider(async (url,type,limit,ct) =>
        {
            blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite,ct);
            return png;
        }));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = store.AcquireReviewedAsync(key,owner,paused,cancel.Token);
        await blocked.Task.WaitAsync(cancel.Token);
        try { await store.AcquireReviewedAsync(key,owner,paused,cancel.Token); throw new Exception("Concurrent transfer."); }
        catch (NativeExtensionFailure e) when (e.Status == 429) { }
        cancel.Cancel();
        try { await pending; throw new Exception("Cancellation ignored."); }
        catch (OperationCanceledException) { }
        byte[] Revision(int version) => JsonSerializer.SerializeToUtf8Bytes(new {
            result = "ok", data = new { type = "chapter", id = key.ReleaseId,
                relationships = new[] { new { type = "manga", id = key.Link.RemoteId } },
                attributes = new { version, chapter = "2", volume = (string?)null, translatedLanguage = "en",
                    title = key.Link.SourceId, pages = 4, externalUrl = (string?)null } }
        });
        try
        {
            MangaDexPageProvider.CheckRevision(Revision(2),store.AuthorizeTransfer(key,owner));
            throw new Exception("Unexpected source revision accepted.");
        }
        catch (InvalidDataException) { }
        bool offline = true;
        var generated = new ReviewedPageTransfer(new MangaDexPageProvider((uri,type,limit,ct) =>
        {
            if (uri.AbsolutePath == "/chapter/" + key.ReleaseId) return Task.FromResult(Revision(1));
            if (type == "application/json") return Task.FromResult(Plan(origin,files));
            if (uri.GetLeftPart(UriPartial.Authority) != origin || type != "image/png" ||
                limit > ReviewedPageTransfer.PageLimit) throw new Exception("Unexpected request.");
            if (offline && uri.AbsolutePath.EndsWith("/3.png")) throw new IOException();
            return Task.FromResult(png);
        }));
        try { await store.AcquireReviewedAsync(key,owner,generated,default); throw new Exception("Incomplete transfer."); }
        catch (IOException) { }
        offline = false;
        var first = await store.AcquireReviewedAsync(key,owner,generated,default);
        var second = await store.AcquireReviewedAsync(key,owner,generated,default);
        var independent = await store.AcquireReviewedAsync(key,owner,
            new ReviewedPageTransfer(new GeneratedProvider(png)),default);
        if (independent.Digest != first.Digest) throw new Exception("Provider-specific archive.");
        using var archive = new ZipArchive(new MemoryStream(first.Bytes));
        if (archive.Entries.Count != 4 || archive.Entries[0].Name != "0001.png" || first.Digest != second.Digest)
            throw new Exception("Unstable transfer.");
        await ReadWhileTransferring(data,first,store,key,owner,generated);
        Console.WriteLine("Passed generated page transfer, cancellation, contention, outage and deterministic retry.");
    }

    private static async Task ReadWhileTransferring(string data, VerifiedArchive archive, NativeExtensionStore store,
        TransferKey key, Guid owner, ReviewedPageTransfer generated)
    {
        var sandbox = Directory.CreateTempSubdirectory("transfer-read-");
        try
        {

            var folder = sandbox.CreateSubdirectory("library").FullName;

            var library = new LibraryStore(data, () => [folder]);
            var root = library.ReadRoots().Single(r => r.Path == folder);
            var file = Path.Combine(folder, "Generated Ch. 1.cbz");
            await File.WriteAllBytesAsync(file,archive.Bytes);
            if (!library.TryQueue(root.Id)) throw new Exception("Scan unavailable.");
            library.Refresh(new(root.Id,folder),new ScanProgress(true),false,default);
            var reopened = new LibraryStore(data, () => []);
            using var db = ServerStore.CreateConnection(data);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT content_id FROM library_file WHERE root_id=$root AND content_id IS NOT NULL";
            command.Parameters.AddWithValue("$root",root.Id);
            var id = command.ExecuteScalar() as string ?? throw new Exception("No scanned chapter.");
            using var reader = new BookReader(reopened);
            double Measure()
            {
                var start = System.Diagnostics.Stopwatch.StartNew();
                for (var i = 0; i < 80; i++)
                {
                    var page = reader.Page(id,i % 4,default,out var count);
                    if (count != 4 || page?.Width != 16) throw new Exception("Local read failed.");
                }
                return start.Elapsed.TotalMilliseconds;
            }
            Measure();
            var idle = Measure();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var task = store.AcquireReviewedAsync(key,owner,generated,timeout.Token);
            await Task.Delay(650,timeout.Token);
            var busy = Measure();
            await task;
            Console.WriteLine($"Generated CBZ restart: 80 warm reads {idle:F2} ms idle, {busy:F2} ms during transfer.");
        }
        finally { sandbox.Delete(true); }
    }
}
