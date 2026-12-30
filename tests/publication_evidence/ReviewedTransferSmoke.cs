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
            if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
                PinnedIntakeSmoke.Run(sandbox, archive, Guid.Parse(key.ReleaseId), default);
            var incoming = sandbox.CreateSubdirectory("incoming").FullName;
            var intake = library.SaveFolder(null, new(incoming, "Incoming", "import", true, false))
                ?? throw new InvalidDataException();
            var grant = store.AuthorizeTransfer(key, owner);
            ArchiveReceipt? recorded = null;
            var staged = await IntakeRecoverySmoke.Run(sandbox.FullName, incoming, grant, archive, default, () =>
            {
                if (store.AuthorizeTransfer(key, owner) != grant) throw new InvalidDataException();
            }, intent =>
            {
                // Only this generated transfer seeds a destination without a live reader session.
                using var connection = ServerStore.CreateConnection(data);
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT root_id FROM library_folder WHERE path=$path";
                cmd.Parameters.AddWithValue("$path",incoming);
                string rootId = (string)cmd.ExecuteScalar()!;
                var fields = new[] { rootId, incoming, intent.DirectoryId };
                var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(fields)));
                cmd.CommandText = """
                    INSERT INTO extension_episode_destination
                    VALUES ($pkg,$src,$remote,$release,$owner,$work,$signer,$hash,$json,$root,$digest,$decision,'now')
                    """;
                cmd.Parameters.AddWithValue("$pkg",key.Link.Package);
                cmd.Parameters.AddWithValue("$src",key.Link.SourceId);
                cmd.Parameters.AddWithValue("$remote",key.Link.RemoteId);
                cmd.Parameters.AddWithValue("$release",key.ReleaseId);
                cmd.Parameters.AddWithValue("$owner",owner);
                cmd.Parameters.AddWithValue("$work",key.Link.WorkId);
                cmd.Parameters.AddWithValue("$signer",grant.Source.Signer);
                cmd.Parameters.AddWithValue("$hash",grant.Source.PackageSha256);
                cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(grant.Release));
                cmd.Parameters.AddWithValue("$root",rootId);
                cmd.Parameters.AddWithValue("$digest",digest);
                cmd.Parameters.AddWithValue("$decision",intent.Decision.ToString("D"));
                cmd.ExecuteNonQuery();
                var inspect = new TransferReviewRequest(key.Link,key.ReleaseId,intent.Decision.ToString("D"),"inspect");
                var plan = store.TransferReview(inspect,owner,default)!;
                var queue = inspect with { Action = "queue", Expected = plan.Fingerprint };
                var ticket = store.TransferReview(queue,owner,default)!.Ticket;
                if (ticket == null || store.TransferReview(inspect,owner,default)!.Intake != null ||
                    store.TransferReview(queue,owner,default)!.Ticket != ticket ||
                    store.SourceSeries(1,null,null,owner).Items.Count != 1 ||
                    store.SourceSeries(1,null,null,Guid.NewGuid()).Items.Count != 0) throw new InvalidDataException();
                try { store.TransferReview(queue with { Expected = "stale" },owner,default); throw new InvalidDataException(); }
                catch (NativeExtensionFailure) { }
                store.TransferReview(inspect with { Action = "cancel", Expected = ticket },owner,default);
                if (store.SourceSeries(1,null,null,owner).Items.Count != 0) throw new InvalidDataException();
                store.RecordIntent(owner,incoming,intent,default);
                store.RecordIntent(owner,incoming,intent,default);
                recorded = intent;
            });
            var receipt = recorded ?? throw new InvalidDataException();
            void Denied(Action action)
            {
                try { action(); throw new Exception("Unexpected journal access"); }
                catch (NativeExtensionFailure) { }
            }
            Denied(() => store.RecordIntent(owner,incoming,receipt with { Length = receipt.Length + 1 },default));
            Denied(() => store.RecoverIntent(Guid.NewGuid(),incoming,receipt.Decision,key,default));
            Denied(() => store.RecoverIntent(owner,folder,receipt.Decision,key,default));
            Denied(() => store.RecoverIntent(owner,incoming,Guid.NewGuid(),key,default));
            if (store.RecoverIntent(owner,incoming,receipt.Decision,key,default) != receipt)
                throw new InvalidDataException();
            var restart = new LibraryStore(data, () => []);
            if (!restart.TryQueue(intake.Id)) throw new InvalidDataException();
            restart.Refresh(new(intake.Id, incoming), new ScanProgress(true), false, default);
            using (var check = ServerStore.CreateConnection(data))
            {
                check.Open();
                using var query = check.CreateCommand();
                query.CommandText = "SELECT count(*) FROM library_file WHERE root_id=$id";
                query.Parameters.AddWithValue("$id", intake.Id);
                if (Convert.ToInt64(query.ExecuteScalar()) != 1) throw new InvalidDataException();
            }
            if (store.RecoverIntent(owner,incoming,receipt.Decision,key,default) != receipt)
                throw new InvalidDataException();
            using (var scan = ServerStore.CreateConnection(data))
            {
                scan.Open();
                using var tx = scan.BeginTransaction(deferred: true);
                var target = LibraryStore.LinkedChapterTargets(tx, key.Link.WorkId, owner).Single(t => t.Id == key.ChapterId);
                using var query = scan.CreateCommand();
                query.Transaction = tx;
                query.CommandText = "SELECT id,content_id FROM library_file WHERE root_id=$root";
                query.Parameters.AddWithValue("$root",intake.Id);
                using var row = query.ExecuteReader();
                if (!row.Read()) throw new InvalidDataException();
                var review = new ArchiveImportReview(row.GetString(0),row.GetString(1),target);
                row.Close();
                tx.Commit();
                void Stage(ArchiveImportReview choice) =>
                    store.StageReviewedArchive(owner,incoming,receipt.Decision,key,choice,default);
                Denied(() => Stage(review with { ContentId = "changed" }));
                Denied(() => Stage(review with { Chapter = target with { Label = "changed" } }));
                query.Transaction = null;
                query.Parameters.Clear();
                query.Parameters.AddWithValue("$file",review.FileId);
                query.Parameters.AddWithValue("$content",review.ContentId);
                query.CommandText = "INSERT INTO import_file_coverage VALUES ($file,$content,'manual','[]',0)";
                query.ExecuteNonQuery();
                Denied(() => Stage(review));
                query.CommandText = "DELETE FROM import_file_coverage WHERE file_id=$file AND volume='manual'";
                if (query.ExecuteNonQuery() != 1) throw new InvalidDataException();
                Stage(review);
                Denied(() => Stage(review));
                query.CommandText = "SELECT chapters FROM import_file_coverage WHERE file_id=$file AND content_id=$content";
                if (JsonSerializer.Deserialize<SeriesChapter[]>((string)query.ExecuteScalar()!)!.Single().CanonicalId != target.Id)
                    throw new InvalidDataException();
            }
            Console.WriteLine("Durable receipt and transactional Import draft, rollback and replay passed.");
            // Simulate a reviewed handoff in this disposable fixture only.
            var file = Path.Combine(folder, "Generated Ch. 1.cbz");
            File.Move(staged, file, overwrite: false);
            store.RevokeDestination(new(key.Link,key.ReleaseId,receipt.Decision.ToString("D")),owner);
            Denied(() => store.RecordIntent(owner,incoming,receipt,default));
            if (!restart.TryQueue(intake.Id)) throw new InvalidDataException();
            restart.Refresh(new(intake.Id, incoming), new ScanProgress(true), false, default);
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
