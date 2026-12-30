using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MangaOrganizer.Server;

// All names are single, generated components below a pinned directory.
internal static partial class PinnedArchivePublication
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Name
    {
        public ushort Length, Maximum;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Attributes
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Flags;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StatusBlock { public IntPtr Status, Information; }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref Attributes attributes,
        out StatusBlock status, IntPtr size, uint fileAttributes, uint sharing, uint disposition, uint options,
        IntPtr ea, uint eaLength);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out StatusBlock status,
        byte[] information, uint length, int informationClass);

    private static SafeFileHandle Stage(SafeFileHandle parent)
    {
        var component = $".intake-{Guid.NewGuid():N}.tmp";
        var length = checked((ushort)(component.Length * 2));
        var buffer = Marshal.StringToHGlobalUni(component);
        try
        {
            var name = Marshal.AllocHGlobal(Marshal.SizeOf<Name>());
            try
            {
                Marshal.StructureToPtr(new Name { Length = length, Maximum = length, Buffer = buffer }, name, false);
                var attributes = new Attributes { Length = Marshal.SizeOf<Attributes>(),
                    RootDirectory = parent.DangerousGetHandle(), ObjectName = name, Flags = 0x40 };
                // FILE_CREATE with no sharing. Keep delete-on-close set even across the commit.
                const uint synchronous = 0x20, regular = 0x40, deleteOnClose = 0x1000, openReparse = 0x200000;
                const uint readWrite = 0xC0000000, delete = 0x10000, synchronize = 0x100000;
                var result = NtCreateFile(out var file, readWrite | delete | synchronize, ref attributes, out _, IntPtr.Zero,
                    0x80, 0, 2, synchronous | regular | deleteOnClose | openReparse, IntPtr.Zero, 0);
                GC.KeepAlive(parent);
                if (result != 0) throw new IOException($"Relative staging failed: {result:X8}");
                return file;
            }
            finally { Marshal.FreeHGlobal(name); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void PublishWindows(string path, string identity, Guid release, VerifiedArchive archive, Action authorize,
        CancellationToken token, Action<PhysicalFile> record, Action<Action>? commit)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !Path.IsPathRooted(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetFullPath(path) != path)
            throw new InvalidDataException();
        // Hold the directory without FILE_SHARE_DELETE. Refuse reparse points.
        const uint addFile = 2, traverse = 0x20, attributes = 0x80, shareReadWrite = 3;
        const uint openExisting = 3, backupSemantics = 0x02000000, openReparse = 0x00200000;
        using var parent = OpenDirectory(path, addFile | traverse | attributes, shareReadWrite, IntPtr.Zero,
            openExisting, backupSemantics | openReparse, IntPtr.Zero);
        if (parent.IsInvalid) throw new IOException($"Destination unavailable: {Marshal.GetLastPInvokeError()}");
        void Check()
        {
            authorize();
            token.ThrowIfCancellationRequested();
            if (RegularFile.WindowsDirectoryIdentity(parent) != identity || RegularFile.DirectoryIdentity(path) != identity)
                throw new InvalidDataException();
        }
        Check();
        using var file = Stage(parent);
        using var stream = new FileStream(file, FileAccess.ReadWrite);
        for (int i = 0; i < archive.Bytes.Length; i += 65536)
        {
            token.ThrowIfCancellationRequested();
            stream.Write(archive.Bytes.AsSpan(i, Math.Min(65536, archive.Bytes.Length - i)));
        }
        stream.Flush(true);
        stream.Position = 0;
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != archive.Digest) throw new InvalidDataException();
        if (RegularFile.Identity(file) is not { Links: 1, Index: > 0 } staged) throw new InvalidDataException();
        record.Invoke(staged);
        // FILE_LINK_INFORMATION on 64-bit Windows. ReplaceIfExists remains FALSE.
        var name = Encoding.Unicode.GetBytes($"episode-{release:D}.cbz");
        var link = new byte[20 + name.Length];
        BitConverter.TryWriteBytes(link.AsSpan(8), parent.DangerousGetHandle().ToInt64());
        BitConverter.TryWriteBytes(link.AsSpan(16), name.Length);
        name.CopyTo(link, 20);
        Check();
        void Place()
        {
            if (RegularFile.WindowsDirectoryIdentity(parent) != identity || RegularFile.DirectoryIdentity(path) != identity)
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            var result = NtSetInformationFile(file, out _, link, (uint)link.Length, 11);
            GC.KeepAlive(parent);
            if (result != 0) throw new IOException($"Relative publication failed: {result:X8}");
        }
        if (commit == null) Place(); else commit(Place);
    }
}
