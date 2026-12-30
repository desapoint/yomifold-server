using System.Security.Cryptography;

namespace MangaOrganizer.Server;

// Internal trusted journal data only. Never deserialize this from a request or an intake folder.
internal sealed record ArchiveReceipt(TransferGrant Grant, Guid Decision, string DirectoryId,
    PhysicalFile File, int Length, string Digest, string? Ticket = null, string? ReviewFingerprint = null,
    Guid? Preparing = null)
{
    // Read-only evidence for review, never authority to move, delete or republish the path.
    internal void Verify(string folder, TransferGrant current, Guid decision, Action authorize, CancellationToken token)
    {
        if (decision == Guid.Empty || Decision != decision || Grant != current ||
            !Guid.TryParseExact(current.Key.ReleaseId, "D", out var id) || id == Guid.Empty ||
            current.Release.Id != current.Key.ReleaseId || !Path.IsPathFullyQualified(folder) ||
            string.IsNullOrWhiteSpace(DirectoryId) || File is not { Links: 1, Index: > 0 } ||
            Length is < 1 or > ReviewedPageTransfer.ChapterLimit + 65536 || Digest is not { Length: 64 })
            throw new InvalidDataException();

        void Check()
        {
            token.ThrowIfCancellationRequested();
            authorize();
            if (RegularFile.DirectoryIdentity(folder) != DirectoryId) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
        }

        Check();
        var target = new FileInfo(Path.Combine(folder, $"episode-{id:D}.cbz"));
        if (!target.Exists || target.Length != Length) throw new InvalidDataException();
        var modified = target.LastWriteTimeUtc;
        var actual = RegularFile.Read<string>(target, Length, modified, handle =>
        {
            if (RegularFile.Identity(handle) != File || RandomAccess.GetLength(handle) != Length) return null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            for (int offset = 0; offset < Length;)
            {
                token.ThrowIfCancellationRequested();
                int n = RandomAccess.Read(handle, buffer.AsSpan(0, Math.Min(buffer.Length, Length - offset)), offset);
                if (n == 0) return null;
                hash.AppendData(buffer, 0, n);
                offset += n;
            }
            if (RegularFile.Identity(handle) != File || RandomAccess.GetLength(handle) != Length) return null;
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        });
        if (actual != Digest) throw new InvalidDataException();
        Check();
        if (RegularFile.Identity(target, Length, modified) != File) throw new InvalidDataException();
    }
}
