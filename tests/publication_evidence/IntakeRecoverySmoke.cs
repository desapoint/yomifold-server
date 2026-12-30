using System.Text.Json;

namespace MangaOrganizer.Server;

// Controlled temporary directories only. The durable record precedes the no-replace link.
internal static class IntakeRecoverySmoke
{
    internal static async Task<string> Run(string sandbox, string folder, TransferGrant grant,
        VerifiedArchive archive, CancellationToken token, Action authorize, Action<ArchiveReceipt>? record = null)
    {
        var release = Guid.ParseExact(grant.Key.ReleaseId, "D");
        var destination = Path.Combine(folder, $"episode-{release:D}.cbz");
        var folderId = RegularFile.DirectoryIdentity(folder) ?? throw new InvalidDataException();
        var decision = Guid.NewGuid();
        var receipt = Path.Combine(sandbox, "intent.json");
        if (archive.Bytes.Length is < 1 or > ReviewedPageTransfer.ChapterLimit + 65536)
            throw new InvalidDataException();

        bool collision = true;
        void Publish(Guid currentDecision, CancellationToken ct)
        {
            void Check()
            {
                authorize();
                if (currentDecision != decision) throw new InvalidDataException();
            }
            PinnedArchivePublication.Publish(folder, folderId, release, archive, Check, ct, file =>
            {
                var intent = new ArchiveReceipt(grant, decision, folderId, file, archive.Bytes.Length, archive.Digest);
                if (!collision) record?.Invoke(intent);
                using var journal = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(journal, intent);
                journal.Flush(true);
            });
        }

        void Reconcile(Guid currentDecision)
        {
            using var journal = File.OpenRead(receipt);
            var intent = JsonSerializer.Deserialize<ArchiveReceipt>(journal) ?? throw new InvalidDataException();
            intent.Verify(folder, grant, currentDecision, authorize, token);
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
        collision = false;
        Publish(decision, token);
        try { Reconcile(Guid.NewGuid()); throw new Exception("Accepted revoked decision"); }
        catch (InvalidDataException) { }
        Reconcile(decision);
        var saved = JsonSerializer.Deserialize<ArchiveReceipt>(File.ReadAllBytes(receipt))!;
        foreach (var wrong in new[] {
            saved with { Length = saved.Length + 1 },
            saved with { DirectoryId = "replaced" },
            saved with { Digest = new string('0',64) },
            saved with { Grant = grant with { Source = grant.Source with { PackageSha256 = "changed" } } },
            saved with { Grant = grant with { Key = grant.Key with { ChapterId = "changed" } } }
        })
        {
            try { wrong.Verify(folder, grant, decision, authorize, token); throw new Exception("Accepted stale receipt"); }
            catch (InvalidDataException) { }
        }
        int checks = 0;
        try
        {
            saved.Verify(folder, grant, decision, () =>
            {
                if (++checks == 2) throw new UnauthorizedAccessException();
            }, token);
            throw new Exception("Ignored late revocation");
        }
        catch (UnauthorizedAccessException) when (checks == 2) { }
        try { saved.Verify(folder, grant, decision, authorize, new CancellationToken(true)); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { }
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
