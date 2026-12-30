using System.Security.Cryptography;
using System.Text.Json;

namespace MangaOrganizer.Server;

// Controlled temporary directories only. The durable record precedes the no-replace link.
internal static class IntakeRecoverySmoke
{
    private sealed record Receipt(TransferKey Key, string Decision, string DirectoryId,
        PhysicalFile File, string Digest, string Name);

    internal static async Task<string> Run(string sandbox, string folder, TransferKey key,
        VerifiedArchive archive, CancellationToken token, Action authorize)
    {
        var release = Guid.ParseExact(key.ReleaseId, "D");
        var destination = Path.Combine(folder, $"episode-{release:D}.cbz");
        var folderId = RegularFile.DirectoryIdentity(folder) ?? throw new InvalidDataException();
        var decision = Guid.NewGuid().ToString("N");
        var receipt = Path.Combine(sandbox, "intent.json");
        if (archive.Bytes.Length is < 1 or > ReviewedPageTransfer.ChapterLimit + 65536)
            throw new InvalidDataException();

        PhysicalFile Verify(string path)
        {
            var file = new FileInfo(path);
            if (file.Length != archive.Bytes.Length ||
                RegularFile.Identity(file, file.Length, file.LastWriteTimeUtc) is not { Links: 1 } id)
                throw new InvalidDataException();
            using var input = File.OpenRead(path);
            if (Convert.ToHexStringLower(SHA256.HashData(input)) != archive.Digest)
                throw new InvalidDataException();
            return id;
        }

        void Publish(string currentDecision, CancellationToken ct)
        {
            void Check()
            {
                authorize();
                if (currentDecision != decision) throw new InvalidDataException();
            }
            PinnedArchivePublication.Publish(folder, folderId, release, archive, Check, ct, file =>
            {
                var intent = new Receipt(key, decision, folderId, file, archive.Digest, Path.GetFileName(destination));
                using var journal = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(journal, intent);
                journal.Flush(true);
            });
        }

        void Reconcile(string currentDecision)
        {
            authorize();
            using var journal = File.OpenRead(receipt);
            var intent = JsonSerializer.Deserialize<Receipt>(journal) ?? throw new InvalidDataException();
            if (intent.Key != key || intent.Decision != currentDecision || intent.Digest != archive.Digest ||
                intent.Name != Path.GetFileName(destination) || RegularFile.DirectoryIdentity(folder) != intent.DirectoryId ||
                Verify(destination) != intent.File) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
        }

        try { Publish(decision, new CancellationToken(true)); throw new InvalidDataException(); }
        catch (OperationCanceledException) { }
        if (File.Exists(receipt) || Directory.EnumerateFileSystemEntries(folder).Any()) throw new InvalidDataException();
        await File.WriteAllBytesAsync(destination, [42], token);
        try { Publish(decision, token); throw new Exception("Overwrote existing file"); }
        catch (IOException) { }
        if (!File.ReadAllBytes(destination).SequenceEqual(new byte[] { 42 })) throw new InvalidDataException();
        try { Reconcile(decision); throw new Exception("Adopted unrelated file"); }
        catch (InvalidDataException) { }
        // The fixture owns the collision and explicitly clears it after reconciliation failed.
        File.Delete(destination);
        File.Delete(receipt);
        Publish(decision, token);
        try { Reconcile("revoked"); throw new Exception("Accepted revoked decision"); }
        catch (InvalidDataException) { }
        Reconcile(decision);
        // A byte-identical copy at the same name is still not the approved physical file.
        var parked = Path.Combine(folder, ".parked");
        File.Move(destination, parked);
        File.Copy(parked, destination);
        try { Reconcile(decision); throw new Exception("Adopted replacement with identical bytes"); }
        catch (InvalidDataException) { }
        File.Delete(destination);
        File.Move(parked, destination);
        Reconcile(decision);
        if (Directory.EnumerateFileSystemEntries(folder).Count() != 1) throw new InvalidDataException();
        Console.WriteLine("Recovered staged and published CBZ with unchanged physical identity.");
        return destination;
    }
}
