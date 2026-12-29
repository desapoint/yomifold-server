using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

// Signed storage only. A packaged build never falls back to a different verifier.
internal sealed class NativeExtensionVerifier(IConfiguration config)
{
    private readonly string? apksigner = TrustedTool(config["YOMIFOLD_APKSIGNER_PATH"]);
    private readonly string? aapt2 = TrustedTool(config["YOMIFOLD_AAPT2_PATH"]);
    internal bool Available => PrivateApkTool.Packaged ? PrivateApkTool.Available : OperatingSystem.IsLinux() && apksigner is not null && aapt2 is not null;
    private static string? TrustedTool(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value) && File.Exists(value) ? Path.GetFullPath(value) : null;

    internal async Task<string> VerifyAsync(string path, NativeExtensionEntry entry, string signer, CancellationToken token)
    {
        if (!Available) throw new NativeExtensionFailure(409, "The signed APK verifier is unavailable. No extension is executed or installed without it.");
        try
        {
            using (var zip = ZipFile.OpenRead(path))
            {
                if (zip.Entries.Count is < 2 or > 4096) throw new NativeExtensionFailure(400, "Unsupported APK archive.");
                var names = new HashSet<string>(StringComparer.Ordinal);
                long uncompressed = 0;
                foreach (var file in zip.Entries)
                {
                    var name = file.FullName;
                    if (name.Length > 512 || name.StartsWith('/') || name.Contains('\\') ||
                        name.Split('/').Any(p => p is "." or "..") || !names.Add(name) ||
                        (file.ExternalAttributes >> 16 & 0xf000) == 0xa000 || name.StartsWith("lib/", StringComparison.Ordinal))
                        throw new NativeExtensionFailure(400, "Unsupported APK paths or native libraries.");
                    if (name == "AndroidManifest.xml" && file.Length > 1024 * 1024)
                        throw new NativeExtensionFailure(400, "APK manifest exceeds the verification limit.");
                    uncompressed = checked(uncompressed + file.Length);
                    if (uncompressed > 200L * 1024 * 1024) throw new NativeExtensionFailure(400, "APK expanded size exceeds limit.");
                }
                if (!names.Contains("AndroidManifest.xml") || !names.Contains("classes.dex"))
                    throw new NativeExtensionFailure(400, "APK manifest or DEX is missing.");
            }
            if (PrivateApkTool.Packaged)
            {
                if (!PrivateApkTool.Check()) throw new NativeExtensionFailure(409, "Private verifier integrity check failed.");
                var root = PrivateApkTool.Root;
                var classpath = root + Path.PathSeparator + Path.Combine(root, "apksig.jar");
                await using var apk = File.OpenRead(path);
                var digest = await RunAsync(PrivateApkTool.Java,
                    ["-XX:+DisableAttachMechanism", "-XX:+UseSerialGC", "-XX:-UsePerfData", "-XX:ActiveProcessorCount=2", "-Xmx256m", "-XX:MaxMetaspaceSize=64m",
                     "-Xshare:off", "-XX:ReservedCodeCacheSize=32m", "-XX:CompressedClassSpaceSize=32m",
                     "-Xss512k", "-XX:+ExitOnOutOfMemoryError", "-XX:-CreateCoredumpOnCrash", "--disable-@files", "-cp", classpath, "VerifyPackage", signer,
                     entry.PackageName, entry.VersionCode.ToString(System.Globalization.CultureInfo.InvariantCulture), entry.VersionName],
                    token, apk);
                apk.Position = 0;
                var current = Convert.ToHexString(await SHA256.HashDataAsync(apk, token)).ToLowerInvariant();
                if (digest != current) throw new NativeExtensionFailure(400, "Verified APK content changed.");
                return current;
            }
            var raw = await RunAsync(apksigner!, ["verify", "--verbose", "--print-certs", path], token);
            var fingerprints = Regex.Matches(raw, @"Signer #\d+ certificate SHA-256 digest: ([a-fA-F0-9]{64})")
                .Select(m => m.Groups[1].Value.ToLowerInvariant()).ToArray();
            if (fingerprints.Length != 1 || fingerprints[0] != signer ||
                !(raw.Contains("Verified using v2 scheme (APK Signature Scheme v2): true", StringComparison.Ordinal) ||
                    raw.Contains("Verified using v3 scheme (APK Signature Scheme v3): true", StringComparison.Ordinal)))
                throw new NativeExtensionFailure(400, "APK signer does not match the explicitly trusted repository or the signature scheme is unsupported.");
            var badging = await RunAsync(aapt2!, ["dump", "badging", path], token);
            var id = Regex.Match(badging, @"(?m)^package: name='([^']+)' versionCode='([0-9]+)' versionName='([^']+)'");
            if (!id.Success || id.Groups[1].Value != entry.PackageName ||
                !long.TryParse(id.Groups[2].Value, out var code) || code != entry.VersionCode ||
                id.Groups[3].Value != entry.VersionName ||
                !badging.Contains("uses-feature: name='tachiyomi.extension'", StringComparison.Ordinal))
                throw new NativeExtensionFailure(400, "Verified APK package/version/extension feature does not match the repository index.");
            var manifest = await RunAsync(aapt2!, ["dump", "xmltree", path, "--file", "AndroidManifest.xml"], token);
            // No source identity is inferred from the binary manifest. Source list
            // remains repository-declared until a qualified worker registers it.
            if (!Regex.IsMatch(manifest, @"(?m)android:name[^\r\n]*=""tachiyomi\.extension\.class""[^\r\n]*\r?\n\s*A: (?:http://schemas.android.com/apk/res/)?android:value[^\r\n]*=""(?:\.?[A-Za-z_$][A-Za-z0-9_.$]*(?:;\.?[A-Za-z_$][A-Za-z0-9_.$]*)*)""", RegexOptions.CultureInvariant))
                throw new NativeExtensionFailure(400, "APK does not declare an extension entry class.");
            await using var stream = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
        }
        catch (InvalidDataException) { throw new NativeExtensionFailure(400, "Invalid APK archive."); }
        catch (OverflowException) { throw new NativeExtensionFailure(400, "APK expanded size exceeds limit."); }
    }
    internal static async Task<string> RunAsync(string path, string[] arguments, CancellationToken token, Stream? apk = null, DiscoveryReplySlot? reply = null)
    {
        var start = new ProcessStartInfo(path) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["LANG"] = "C.UTF-8";
        if (apk == null) start.Environment["JAVA_TOOL_OPTIONS"] = "-Xmx256m -XX:ActiveProcessorCount=2";
        else
        {
            start.WorkingDirectory = PrivateApkTool.Root;
            if (OperatingSystem.IsLinux()) start.Environment["MALLOC_ARENA_MAX"] = "1";
            if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            if (apk != null && OperatingSystem.IsWindows())
                return await WindowsVerifier.RunAsync(start, apk, timer.Token, reply);
            using var child = Process.Start(start) ?? throw new NativeExtensionFailure(409, "APK verifier could not start.");
            try
            {
                var stdout = reply == null ? ReadBounded(child.StandardOutput, timer.Token) : null;
                var stderr = ReadBounded(child.StandardError, timer.Token);
                if (apk != null)
                {
                    try { await apk.CopyToAsync(child.StandardInput.BaseStream, timer.Token); }
                    catch (IOException) { throw new NativeExtensionFailure(400, "Verifier rejected the APK input."); }
                }
                if (reply != null)
                    await reply.ExchangeAsync(child.StandardOutput.BaseStream, child.StandardInput.BaseStream, timer.Token);
                child.StandardInput.Close();
                stdout ??= ReadBounded(child.StandardOutput, timer.Token);
                var exit = child.WaitForExitAsync(timer.Token);
                var first = await Task.WhenAny(stdout, stderr, exit);
                await first;
                await Task.WhenAll(stdout, stderr, exit);
                if (child.ExitCode != 0) throw new NativeExtensionFailure(400, "APK cryptographic signature or manifest verification failed.");
                return await stdout;
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
        catch (System.ComponentModel.Win32Exception) { throw new NativeExtensionFailure(409, "APK verifier is not runnable."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new NativeExtensionFailure(400, "APK verification timed out."); }
    }
    internal static async Task<string> ReadBounded(StreamReader reader, CancellationToken token)
    {
        const int maximum = 256 * 1024;
        var output = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), token);
            if (read == 0) return output.ToString();
            if (output.Length + read > maximum) throw new NativeExtensionFailure(400, "APK verifier output exceeds limit.");
            output.Append(buffer, 0, read);
        }
    }
}
