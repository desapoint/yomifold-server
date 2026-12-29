using System.Security.Cryptography;
using System.Text.Json;

namespace MangaOrganizer.Server;

// Controlled temporary directories only. Path-based renames are not safe for
// owner folders whose ancestors can change while a transfer is in progress.
internal static class IntakeRecoverySmoke
{
    private sealed record Receipt(TransferKey Key, string Decision, string DirectoryId,
        PhysicalFile File, string Digest, string Name);

    internal static async Task Run(string sandbox, string destination, TransferKey key,
        VerifiedArchive archive, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(destination)!;
        var folderId = RegularFile.DirectoryIdentity(folder) ?? throw new InvalidDataException();
        var decision = Guid.NewGuid().ToString("N");
        var receipt = Path.Combine(sandbox, "intent.json");
        var stage = Path.Combine(folder, "." + decision + ".partial");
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

        async Task Prepare(CancellationToken ct)
        {
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write))
            {
                await output.WriteAsync(archive.Bytes, ct);
                output.Flush(true);
            }
            var intent = new Receipt(key, decision, folderId, Verify(stage), archive.Digest,
                Path.GetFileName(destination));
            using var journal = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(journal, intent);
            journal.Flush(true);
        }

        bool Resume(string currentDecision)
        {
            using var journal = File.OpenRead(receipt);
            var intent = JsonSerializer.Deserialize<Receipt>(journal) ?? throw new InvalidDataException();
            if (intent.Key != key || intent.Decision != currentDecision || intent.Digest != archive.Digest ||
                intent.Name != Path.GetFileName(destination) || RegularFile.DirectoryIdentity(folder) != intent.DirectoryId)
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            if (File.Exists(stage))
            {
                if (Verify(stage) != intent.File) throw new InvalidDataException();
                File.Move(stage, destination, overwrite: false);
                return true;
            }
            if (Verify(destination) != intent.File) throw new InvalidDataException();
            return false;
        }

        try { await Prepare(new CancellationToken(true)); throw new InvalidDataException(); }
        catch (OperationCanceledException) { File.Delete(stage); }
        await Prepare(token);
        try { Resume("revoked"); throw new Exception("Accepted revoked decision"); }
        catch (InvalidDataException) { }
        await File.WriteAllBytesAsync(destination, [42], token);
        try { Resume(decision); throw new Exception("Overwrote existing file"); }
        catch (IOException) { }
        if (!File.ReadAllBytes(destination).SequenceEqual(new byte[] { 42 })) throw new InvalidDataException();
        File.Delete(destination);
        // Lose the acknowledgement after rename. Reopen the durable intent and
        // reconcile the same file before handing it to the ordinary scanner.
        if (!Resume(decision) || Resume(decision) || File.Exists(stage)) throw new InvalidDataException();
        Console.WriteLine("Recovered staged and published CBZ with unchanged physical identity.");
    }
}
