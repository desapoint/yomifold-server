using System.Security.Cryptography;

namespace MangaOrganizer.Server;

internal static class PinnedIntakeSmoke
{
    private static void Publish(string path, string identity, Guid release, VerifiedArchive archive,
        Action authorize, CancellationToken token) =>
        PinnedArchivePublication.Publish(path, identity, release, archive, authorize, token, _ => { });

    internal static void Run(DirectoryInfo sandbox, VerifiedArchive archive, Guid release, CancellationToken token)
    {
        var path = sandbox.CreateSubdirectory("pinned").FullName;
        var parked = Path.Combine(sandbox.FullName, "parked");
        var identity = RegularFile.DirectoryIdentity(path) ?? throw new InvalidDataException();
        var target = Path.Combine(path, $"episode-{release:D}.cbz");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        int calls = 0;
        try
        {
            Publish(path, identity + "-stale", release, archive, () => { }, token);
            throw new Exception("Stale directory identity accepted.");
        }
        catch (InvalidDataException) { }
        try
        {
            Publish(path, identity, release, archive with { Digest = "invalid" }, () => { }, token);
            throw new Exception("Wrong digest accepted.");
        }
        catch (InvalidDataException) { }
        try
        {
            Publish(path, identity, release, archive, () =>
            {
                if (++calls == 2) throw new UnauthorizedAccessException("Decision revoked.");
            }, token);
            throw new Exception("Revoked decision accepted.");
        }
        catch (UnauthorizedAccessException e) when (calls == 2 && e.Message == "Decision revoked.") { }
        calls = 0;
        try
        {
            Publish(path, identity, release, archive, () => { if (++calls == 2) stop.Cancel(); }, stop.Token);
            throw new Exception("Cancelled intake published.");
        }
        catch (OperationCanceledException) when (calls == 2 && !token.IsCancellationRequested) { }
        calls = 0;
        bool moveDenied = false;
        try
        {
            Publish(path, identity, release, archive, () =>
            {
                if (++calls != 2) return;
                try { Directory.Move(path, parked); }
                catch (IOException) when (OperatingSystem.IsWindows()) { moveDenied = true; throw; }
                Directory.CreateDirectory(path);
            }, token);
            throw new Exception("Changed destination accepted.");
        }
        catch (InvalidDataException) when (calls == 2) { }
        catch (IOException) when (moveDenied && !Directory.Exists(parked))
        {
            // Destination replacement was denied by the directory share mode.
            Directory.Move(path, parked);
            Directory.CreateDirectory(path);
        }
        if (Directory.EnumerateFileSystemEntries(path).Any() || Directory.EnumerateFileSystemEntries(parked).Any())
            throw new InvalidDataException();
        Directory.Delete(path);
        Directory.Move(parked, path);
        File.WriteAllBytes(target, [42]);
        try
        {
            Publish(path, identity, release, archive, () => { }, token);
            throw new Exception("Collision accepted.");
        }
        catch (IOException error) when (error.Message is "Pinned intake link failed: errno 17" or "Relative publication failed: C0000035") { }
        if (!File.ReadAllBytes(target).SequenceEqual(new byte[] { 42 })) throw new InvalidDataException();
        File.Delete(target);
        Publish(path, identity, release, archive, () => { }, token);
        using var input = File.OpenRead(target);
        if (Directory.EnumerateFileSystemEntries(path).Count() != 1 ||
            Convert.ToHexStringLower(SHA256.HashData(input)) != archive.Digest)
            throw new InvalidDataException();
        Console.WriteLine("Pinned intake passed cancellation, revocation, replacement, collision and digest checks.");
    }
}
