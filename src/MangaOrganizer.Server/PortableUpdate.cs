using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace MangaOrganizer.Server;

internal static class PortableUpdate
{
    internal const string ApplyArgument = "--apply-portable-update";
    internal const string Manifest = ".manga-organizer-payload";
    private const long MaxExtractedBytes = 1536L * 1024 * 1024;
    private const int MaxFiles = 4096;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static string Executable => OperatingSystem.IsWindows() ? "MangaOrganizer.Server.exe" : "MangaOrganizer.Server";

    internal static string? AssetName => (OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture) switch
    {
        (true, _, Architecture.X64) => "MangaOrganizer-win-x64.zip",
        (_, true, Architecture.X64) => "MangaOrganizer-linux-x64.tar.gz",
        (_, true, Architecture.Arm64) => "MangaOrganizer-linux-arm64.tar.gz",
        _ => null,
    };

    internal static bool Supported =>
        AssetName is not null && Environment.ProcessPath is { } process &&
        PathComparer.Equals(process, Path.Combine(AppContext.BaseDirectory, Executable)) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, Manifest));

    internal static async Task ExtractAsync(string archive, string destination, CancellationToken cancellationToken)
    {
        await using var input = File.OpenRead(archive);
        if (OperatingSystem.IsWindows())
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var files = zip.Entries.Where(entry => entry.Name.Length != 0).ToArray();
            if (files.Length > MaxFiles || files.Sum(entry => entry.Length) > MaxExtractedBytes)
                throw new IOException("The portable update exceeds the extraction limits.");
            foreach (var entry in files)
            {
                if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new IOException("A symbolic link was found in the portable update.");
                var path = ResolvePath(destination, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var source = entry.Open();
                await using var output = new FileStream(path, FileMode.CreateNew);
                await source.CopyToAsync(output, cancellationToken);
            }
        }
        else
        {
            await using var compressed = new GZipStream(input, CompressionMode.Decompress);
            await using var tar = new TarReader(compressed);
            long bytes = 0;
            var files = 0;
            while (await tar.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
            {
                if (entry.EntryType == TarEntryType.Directory) continue;
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
                    throw new IOException("An unsupported entry was found in the portable update.");
                bytes += entry.Length;
                if (++files > MaxFiles || bytes > MaxExtractedBytes)
                    throw new IOException("The portable update exceeds the extraction limits.");
                var relative = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
                var path = ResolvePath(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using (var output = new FileStream(path, FileMode.CreateNew))
                    await entry.DataStream.CopyToAsync(output, cancellationToken);
                File.SetUnixFileMode(path, entry.Mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute));
            }
        }
        foreach (var relative in ReadManifest(destination))
            if (!File.Exists(ResolvePath(destination, relative))) throw new IOException("A portable update file is missing.");
    }

    internal static void Start(string stagedPayload, string[] startupArguments)
    {
        CheckInstall(AppContext.BaseDirectory, ReadManifest(stagedPayload));
        VerifyWritable(AppContext.BaseDirectory);
        UpdateProcess.StartHelper(stagedPayload, ApplyArgument, AppContext.BaseDirectory, [], startupArguments);
    }

    internal static void VerifyWritable(string directory)
    {
        var probe = Path.Combine(directory, ".manga-update-" + Guid.NewGuid().ToString("N"));
        using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
    }

    internal static void CopyPayload(string source, string target)
    {
        foreach (var relative in ReadManifest(source)) Copy(ResolvePath(source, relative), ResolvePath(target, relative));
    }

    internal static async Task ApplyAsync(string target, int parentId, string[] startupArguments)
    {
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        if (PathComparer.Equals(source, target)) throw new IOException("The update must be staged separately.");
        using var updating = OperatingSystem.IsWindows() ? WindowsServerControl.BeginUpdate(target) : null;
        var incoming = ReadManifest(source);
        var existing = CheckInstall(target, incoming);
        await UpdateProcess.WaitForServerAsync(parentId);

        var backup = Path.Combine(Path.GetDirectoryName(source)!, "previous");
        var touched = new HashSet<string>(PathComparer);
        try
        {
            Directory.CreateDirectory(backup);
            foreach (var relative in existing)
            {
                var current = ResolvePath(target, relative);
                if (File.Exists(current)) Copy(current, ResolvePath(backup, relative));
            }
            foreach (var relative in incoming)
            {
                var destination = ResolvePath(target, relative);
                Copy(ResolvePath(source, relative), destination);
                touched.Add(relative);
            }
            var obsolete = existing.Except(incoming, PathComparer).ToArray();
            VerifyPayload(target, incoming);
            var cleanup = RemoveObsolete(target, obsolete, relative => touched.Add(relative));
            VerifyPayload(target, incoming, obsolete);
            BackupMaintenance.RecordPayloadCleanup(target, cleanup);
            UpdateProcess.Restart(target, startupArguments, Path.GetDirectoryName(source));
            Console.WriteLine($"Updated Yomifold Server. Previous portable binaries: {backup}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"Portable update failed. Restoring the previous files from {backup}.");
            foreach (var relative in touched)
            {
                var from = ResolvePath(backup, relative);
                var destination = ResolvePath(target, relative);
                if (File.Exists(from)) Copy(from, destination);
                else File.Delete(destination);
            }
            UpdateProcess.Restart(target, startupArguments);
            throw;
        }
    }

    private static HashSet<string> CheckInstall(string target, HashSet<string> incoming)
    {
        var existing = ReadManifest(target);
        foreach (var relative in existing.Union(incoming, PathComparer))
        {
            var destination = ResolvePath(target, relative);
            if (Directory.Exists(destination) || !existing.Contains(relative) && File.Exists(destination))
                throw new IOException("The update would overwrite a file outside the installed payload.");
        }
        return existing;
    }

    internal static void ReconcileInstalledPayload(string root, string previousManifest)
    {
        var incoming = ReadManifest(root);
        var existing = previousManifest == "-" ? new HashSet<string>(PathComparer) : ReadManifest(root, previousManifest);
        var obsolete = existing.Except(incoming, PathComparer).ToArray();
        VerifyPayload(root, incoming);
        var cleanup = RemoveObsolete(root, obsolete);
        VerifyPayload(root, incoming, obsolete);
        BackupMaintenance.RecordPayloadCleanup(root, cleanup);
    }

    internal static void VerifyInstalledPayload(string root)
    {
        if (File.Exists(ResolvePath(root, Manifest))) VerifyPayload(root, ReadManifest(root));
    }

    private static PayloadCleanup RemoveObsolete(string root, IEnumerable<string> obsolete, Action<string>? removed = null)
    {
        int count = 0;
        long bytes = 0;
        foreach (var relative in obsolete)
        {
            var path = ResolvePath(root, relative);
            if (Directory.Exists(path)) throw new IOException("An obsolete payload file is now a directory.");
            if (!File.Exists(path)) continue;
            var size = new FileInfo(path).Length;
            File.Delete(path);
            removed?.Invoke(relative);
            count++;
            bytes += size;
        }
        return new(count, bytes, DateTimeOffset.UtcNow);
    }

    private static void VerifyPayload(string root, IEnumerable<string> incoming, IEnumerable<string>? obsolete = null)
    {
        foreach (var relative in incoming)
            if (!File.Exists(ResolvePath(root, relative))) throw new IOException("An installed payload file is missing: " + relative);
        if (obsolete is not null)
            foreach (var relative in obsolete)
                if (File.Exists(ResolvePath(root, relative)) || Directory.Exists(ResolvePath(root, relative)))
                    throw new IOException("An obsolete payload file remains: " + relative);
    }

    private static HashSet<string> ReadManifest(string root, string? snapshot = null)
    {
        var path = snapshot ?? ResolvePath(root, Manifest);
        UpgradeBackup.RequireOrdinaryPath(path);
        if (!File.Exists(path) || new FileInfo(path).Length > 512 * 1024)
            throw new IOException("The portable file manifest is missing or invalid.");
        var files = File.ReadAllLines(path).ToHashSet(PathComparer);
        if (files.Count > MaxFiles || !files.Contains(Manifest) || !files.Contains(Executable))
            throw new IOException("The portable file manifest is incomplete.");
        foreach (var relative in files) ResolvePath(root, relative);
        return files;
    }

    private static string ResolvePath(string root, string relative)
    {
        if (relative.Length is 0 or > 1024 || relative.Contains('\\') ||
            relative.Split('/').Any(part => part is "" or "." or ".." || part.Any(character => char.IsControl(character) || character is ':')))
            throw new IOException("A portable update contained an invalid path.");
        root = Path.TrimEndingDirectorySeparator(root);
        UpgradeBackup.RequireOrdinaryPath(root);
        var path = root;
        foreach (var segment in relative.Split('/'))
        {
            path = Path.Combine(path, segment);
            UpgradeBackup.RequireOrdinaryPath(path);
        }
        return path;
    }

    private static void Copy(string source, string destination)
    {
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
        var temporary = Path.Combine(parent, ".manga-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.Copy(source, temporary, overwrite: false);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, File.GetUnixFileMode(source));
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
