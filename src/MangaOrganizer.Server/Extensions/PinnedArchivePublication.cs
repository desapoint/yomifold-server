using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MangaOrganizer.Server;

// Internal only. No endpoint or queue may call this until durable owner approval is bound to the commit.
internal static partial class PinnedArchivePublication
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

    internal static void Publish(string path, string identity, Guid release, VerifiedArchive archive,
        Action authorize, CancellationToken token, Action<PhysicalFile> record, Action<Action>? commit = null)
    {
        ArgumentNullException.ThrowIfNull(authorize);
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(identity) || release == Guid.Empty || !Path.IsPathFullyQualified(path) ||
            archive.Bytes.Length is < 1 or > ReviewedPageTransfer.ChapterLimit + 65536)
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            PublishWindows(path, identity, release, archive, authorize, token, record, commit);
            return;
        }
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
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
        if (RegularFile.Identity(file) is not { Links: 0, Index: > 0 } staged) throw new InvalidDataException();
        record.Invoke(staged with { Links = 1 });
        var source = $"/proc/self/fd/{file.DangerousGetHandle().ToInt32()}";
        Check();
        // Non-root linkat via this process's own descriptor. Never replace a target.
        void Place()
        {
            if (RegularFile.LinuxDirectoryIdentity(root) != identity || RegularFile.DirectoryIdentity(path) != identity)
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            if (Link(cwd, source, parent, $"episode-{release:D}.cbz", followSource) != 0)
                throw new IOException($"Pinned intake link failed: errno {Marshal.GetLastPInvokeError()}");
        }
        if (commit == null) Place(); else commit(Place);
        GC.KeepAlive(stream);
        if (Sync(parent) != 0) throw new IOException("Publication uncertain; reconcile before retry.");
        GC.KeepAlive(root);
    }
}
