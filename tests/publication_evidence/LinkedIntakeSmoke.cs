using MangaOrganizer.Server;
using System.IO.Compression;
using System.Security.Cryptography;

// Rehearse ingestion from a disposable owner session. Never accept a destination,
// credentials, external URL or arbitrary file from the test caller.
internal static class LinkedIntakeSmoke
{
    private sealed class SessionPages(byte[][] images) : IReviewedPageProvider
    {
        public Task<PageSession> OpenAsync(TransferGrant grant, Action authorize, CancellationToken token)
        {
            int next = 0;
            return Task.FromResult(new PageSession((index, limit, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                authorize();
                if (index != next++ || images[index].Length > limit) throw new InvalidDataException();
                return Task.FromResult(new PagePayload(images[index], "image/jpeg"));
            }, ct => next == images.Length ? Task.CompletedTask : throw new InvalidDataException()));
        }
    }

    internal static async Task Run(Stream input)
    {
        using var frame = new BinaryReader(input);
        string ReadHex(int size) => Convert.ToHexStringLower(frame.ReadBytes(size));
        var source = InstalledSourceWorker.Profile with { PackageSha256 = ReadHex(32) };
        var work = ReadHex(16);
        var session = ReadHex(16);
        if (!InstalledSourceWorker.Qualified(source) || work.Length != 32 || session.Length != 32)
            throw new InvalidDataException();
        var expected = new Guid(frame.ReadBytes(16), bigEndian: true).ToString("D");
        int pathLength = frame.ReadByte();
        if (pathLength is < 1 or > 128) throw new InvalidDataException();
        string path = System.Text.Encoding.ASCII.GetString(frame.ReadBytes(pathLength));
        var images = new byte[6][];
        for (int i = 0; i < images.Length; i++)
        {
            int length = frame.ReadInt32();
            if (length is < 24 or > ReviewedPageTransfer.PageLimit) throw new InvalidDataException();
            images[i] = frame.ReadBytes(length);
            if (images[i].Length != length) throw new EndOfStreamException();
        }
        if (input.ReadByte() != -1) throw new InvalidDataException();

        // Session-scoped test grant only. This is not a persisted canonical mapping.
        var link = new ChapterLink(work, source.Package, source.SourceId, "en");
        var release = NativeExtensionStore.EpisodeRelease(new(source, "en"), path, "Potion of Flight", images);
        if (release.Id != expected ||
            NativeExtensionStore.EpisodeRelease(new(source, "en"), path, "Renamed", images).Id != expected ||
            NativeExtensionStore.EpisodeRelease(new(source, "fr"), path.Replace("/en/", "/fr/"), "Test", images).Id == expected ||
            NativeExtensionStore.EpisodeRelease(new(source, "en"), path, "Test", images.Reverse().ToArray()).Id == expected)
            throw new InvalidDataException("Episode identity is not bound to ordered images and language");
        var grant = new TransferGrant(new(link, session, release.Id, session), source, release);
        var transfer = new ReviewedPageTransfer(new SessionPages(images));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var archive = await transfer.AcquireAsync(grant, token.ThrowIfCancellationRequested, token);
        var repeat = await transfer.AcquireAsync(grant, token.ThrowIfCancellationRequested, token);
        if (archive.Digest != repeat.Digest || archive.PageDigests.Length != images.Length)
            throw new InvalidDataException();

        using (var zip = new ZipArchive(new MemoryStream(archive.Bytes)))
        {
            if (zip.Entries.Count != images.Length || !zip.Comment.Contains("Pepper&Carrot by David Revoy") ||
                !zip.Comment.Contains("https://www.peppercarrot.com/") ||
                !zip.Comment.Contains("https://creativecommons.org/licenses/by/4.0/"))
                throw new InvalidDataException("Missing source or license");
        }
        token.ThrowIfCancellationRequested();
        // Cold database setup and scan/readback are independent of acquisition.
        // The caller also enforces a 75-second cap across the entire process.
        using var intake = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var sandbox = Directory.CreateTempSubdirectory("linked-intake-");
        try
        {
            if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
                PinnedIntakeSmoke.Run(sandbox, archive, Guid.Parse(expected), intake.Token);
            var data = sandbox.CreateSubdirectory("data").FullName;
            var folder = sandbox.CreateSubdirectory("library").FullName;
            DatabaseMigrations.Apply(data);
            var library = new LibraryStore(data, () => [folder]);
            var root = library.ReadRoots().Single(r => r.Path == folder);
            var file = Path.Combine(folder, "Pepper and Carrot Ch. 1.cbz");
            await IntakeRecoverySmoke.Run(sandbox.FullName, file, grant.Key, archive, intake.Token);
            for (int i = 0; i < 2; i++)
            {
                if (!library.TryQueue(root.Id)) throw new InvalidOperationException();
                library.Refresh(new(root.Id, folder), new ScanProgress(true), false, intake.Token);
            }
            using var db = ServerStore.CreateConnection(data);
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT min(content_id) FROM library_file WHERE root_id=$root HAVING count(*)=1";
            query.Parameters.AddWithValue("$root", root.Id);
            var id = query.ExecuteScalar() as string ?? throw new InvalidDataException();
            using var reader = new BookReader(new LibraryStore(data, () => []));
            for (int i = 0; i < images.Length; i++)
            {
                var page = reader.Page(id, i, intake.Token, out var count);
                if (count != images.Length || page == null ||
                    !page.Bytes.AsSpan().SequenceEqual(images[i]) ||
                    Convert.ToHexStringLower(SHA256.HashData(page.Bytes)) != archive.PageDigests[i])
                    throw new InvalidDataException("Reopened page differed from linked release");
            }
            Console.WriteLine("Pepper&Carrot by David Revoy, CC BY 4.0, https://www.peppercarrot.com/ - six unchanged JPEGs, one CBZ after repeat scan.");
        }
        finally { sandbox.Delete(true); }
    }
}
