using System.Security.Cryptography;

namespace MangaOrganizer.Server;

// Only builds with a manifest embedded by the publisher may use this package.
// Installing files beside a standard build cannot opt it in.
internal static class PrivateApkTool
{
    private const string Resource = "Yomifold.PrivateVerifier.sha256";
    internal static readonly string Root = Path.Combine(AppContext.BaseDirectory, "apk-verifier");
    internal static readonly string Java = Path.Combine(Root, "runtime", "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
    internal static readonly bool Packaged = typeof(PrivateApkTool).Assembly.GetManifestResourceInfo(Resource) != null;
    private static readonly Lazy<bool> Ready = new(Check);
    internal static bool Available => Ready.Value;

    internal static bool Check() => CheckAt(Root);

    internal static bool CheckAt(string root)
    {
        var java = Path.Combine(root, Path.GetRelativePath(Root, Java));
        if (!Packaged || !(OperatingSystem.IsLinux() || OperatingSystem.IsWindows())) return false;
        try
        {
            using var reader = new StreamReader(typeof(PrivateApkTool).Assembly.GetManifestResourceStream(Resource)!);
            if (!File.Exists(java) || !File.Exists(Path.Combine(root, "apksig.jar")) ||
                !File.Exists(Path.Combine(root, "VerifyPackage.class"))) return false;
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(java) & (UnixFileMode.UserExecute |
                UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) return false;
            var files = new HashSet<string>(StringComparer.Ordinal);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length < 66 || line[64] != ' ') return false;
                string path = line[65..];
                if (!files.Add(path) || Path.IsPathRooted(path) || path.Split('/').Any(s => s is "" or "." or "..")) return false;
                using var input = File.OpenRead(Path.Combine(root, path));
                if (!Convert.ToHexString(SHA256.HashData(input)).Equals(line[..64], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return (!OperatingSystem.IsLinux() || files.Contains("isolate.so")) &&
                files.Contains("apksig.jar") && files.Contains("VerifyPackage.class") &&
                files.Contains(Path.GetRelativePath(Root, Java).Replace('\\', '/')) &&
                Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                    .All(path => files.Contains(Path.GetRelativePath(root, path).Replace('\\', '/')));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
