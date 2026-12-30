using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MangaOrganizer.Server;

// Qualification only. No production endpoint or background writer.
internal static class PinnedIntakeSmoke
{
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int Open(int parent, string path, int flags, uint mode);

    [DllImport("libc", EntryPoint = "linkat", SetLastError = true)]
    private static extern int Link(int source, string path, int target, string name, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Sync(int fd);

    private static SafeFileHandle Require(int fd)
    {
        if (fd < 0) throw new IOException($"Pinned intake open failed: errno {Marshal.GetLastPInvokeError()}");
        return new SafeFileHandle((IntPtr)fd, true);
    }

    private static void Publish(string path, string identity, Guid release, VerifiedArchive archive,
        Action authorize, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsIntakeSmoke.Publish(path, identity, release, archive, authorize, token);
            return;
        }
        if (!OperatingSystem.IsLinux() || release == Guid.Empty || !Path.IsPathFullyQualified(path) ||
            archive.Bytes.Length is < 1 or > ReviewedPageTransfer.ChapterLimit + 65536)
            throw new InvalidDataException();
        const int cwd = -100, cloexec = 0x80000, anonymous = 0x400000, followSource = 0x400;
        var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        int directory = arm ? 0x4000 : 0x10000, noFollow = arm ? 0x8000 : 0x20000;
        using var root = Require(Open(cwd, path, directory | noFollow | cloexec, 0));
        int parent = root.DangerousGetHandle().ToInt32();
        void Check()
        {
            authorize();
            token.ThrowIfCancellationRequested();
            if (RegularFile.LinuxDirectoryIdentity(root) != identity ||
                RegularFile.DirectoryIdentity(path) != identity)
                throw new InvalidDataException();
        }
        Check();
        // O_TMPFILE has no entry an external process can exchange or a scanner can see.
        using var file = Require(Open(parent, ".", anonymous | directory | cloexec | 2, 0x180));
        using var stream = new FileStream(file, FileAccess.ReadWrite);
        for (int offset = 0; offset < archive.Bytes.Length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            stream.Write(archive.Bytes.AsSpan(offset, Math.Min(65536, archive.Bytes.Length - offset)));
        }
        stream.Flush(true);
        stream.Position = 0;
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != archive.Digest)
            throw new InvalidDataException();
        var source = $"/proc/self/fd/{file.DangerousGetHandle().ToInt32()}";
        Check();
        // Non-root linkat via this process's own descriptor. Never replace a target.
        if (Link(cwd, source, parent, $"episode-{release:D}.cbz", followSource) != 0)
            throw new IOException($"Pinned intake link failed: errno {Marshal.GetLastPInvokeError()}");
        GC.KeepAlive(stream);
        if (Sync(parent) != 0) throw new IOException("Publication uncertain; reconcile before retry.");
        GC.KeepAlive(root);
    }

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
