using System.Diagnostics;
using MangaOrganizer.Server;

internal static class SourceWorkerSmoke
{
    internal static async Task RunDex()
    {
        var root = Path.GetFullPath("dex-stage");
        using var metadata = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync("fixtures/public-fixture.json"));
        var signer = metadata.RootElement.GetProperty("signers").GetProperty("trusted").GetString()!;
        var digest = metadata.RootElement.GetProperty("digests").GetProperty("v1.apk").GetString()!;
        var apk = await File.ReadAllBytesAsync("fixtures/v1.apk");
        if (apk.Length is 0 or > 65536 || Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(apk)) != digest)
            throw new Exception("Wrong test revision");
        async Task<string> RunChild(byte[] bytes, params string[] args)
        {
            var start = new ProcessStartInfo(Path.Combine(root, "runtime", "bin", "java.exe"))
                { WorkingDirectory = root, UseShellExecute = false };
            foreach (var arg in new[] { "-XX:+DisableAttachMechanism", "-XX:-UsePerfData", "-XX:+UseSerialGC",
                "-Xmx192m", "-XX:MaxMetaspaceSize=64m", "-XX:ActiveProcessorCount=2", "-Xverify:all",
                "-Xshare:off", "-XX:ReservedCodeCacheSize=32m", "-XX:CompressedClassSpaceSize=32m",
                "-Xss512k", "-XX:+ExitOnOutOfMemoryError", "-XX:-CreateCoredumpOnCrash", "-cp", root })
                start.ArgumentList.Add(arg);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var input = new MemoryStream(bytes, writable: false);
            if (OperatingSystem.IsWindows()) return await WindowsVerifier.RunAsync(start, input, timeout.Token);
            if (!OperatingSystem.IsLinux() ||
                File.ReadLines("/proc/self/status").First(line => line.StartsWith("Uid:"))
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Skip(1).Any(id => id == "0"))
                throw new PlatformNotSupportedException("Non-root Linux required.");
            start.FileName = Path.Combine(root, "runtime", "bin", "java");
            start.ArgumentList[start.ArgumentList.IndexOf("-cp") + 1] = ".:apksig.jar";
            start.Environment.Clear();
            start.Environment["LANG"] = "C.UTF-8";
            start.Environment["MALLOC_ARENA_MAX"] = "1";
            start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
            using var child = Process.Start(start)!;
            try
            {
                var stdout = NativeExtensionVerifier.ReadBounded(child.StandardOutput, timeout.Token);
                var stderr = NativeExtensionVerifier.ReadBounded(child.StandardError, timeout.Token);
                await input.CopyToAsync(child.StandardInput.BaseStream, timeout.Token);
                child.StandardInput.Close();
                await Task.WhenAll(stdout, stderr, child.WaitForExitAsync(timeout.Token));
                if (child.ExitCode != 0)
                {
                    if (child.ExitCode == 1 && (await stderr).Contains("Unexpected fixture"))
                        throw new NativeExtensionFailure(400, "Private verifier rejected the package (1).");
                    throw new Exception("Fixture worker failed: " + await stderr);
                }
                return await stdout;
            }
            finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        }
        if (await RunChild(apk, "VerifyPackage", signer, "org.yomifold.synthetic.fixture", "1", "1.4.1") != digest)
            throw new Exception("Synthetic verifier result mismatch");
        try
        {
            await RunChild(apk[..^1], "DexProbe", "converter.jar");
            throw new Exception("Changed fixture accepted");
        }
        catch (NativeExtensionFailure failure) when (failure.Message == "Private verifier rejected the package (1).") { }
        if (await RunChild(apk, "DexProbe", "converter.jar") != "synthetic-instance")
            throw new Exception("Synthetic DEX construction failed");
        Console.WriteLine("Verified fixed signed DEX in isolation and rejected changed input.");
        var sourceApk = await File.ReadAllBytesAsync("fixtures/source.apk");
        var revision = metadata.RootElement.GetProperty("digests").GetProperty("source.apk").GetString()!;
        if (sourceApk.Length is 0 or > 65536 ||
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sourceApk)) != revision ||
            await RunChild(sourceApk, "VerifyPackage", signer, "org.yomifold.synthetic.fixture", "1", "1.4.1") != revision)
            throw new Exception("Signed source verification failed.");
        var source = new DiscoverySource("org.yomifold.synthetic.fixture", signer, "712345678901234567", revision);
        byte[] title = await DiscoveryBrokerSmoke.Run(source);
        if (title.Length != 32) throw new Exception("Wrong response length.");
        byte[] frame = [.. title, .. sourceApk];
        try
        {
            await RunChild(frame[..^1], "DexProbe", "converter.jar", "source");
            throw new Exception("Changed source accepted");
        }
        catch (NativeExtensionFailure failure) when (failure.Message == "Private verifier rejected the package (1).") { }
        var response = await RunChild(frame, "DexProbe", "converter.jar", "source");
        if (response != source.SourceId + "|/series/a|" + System.Text.Encoding.ASCII.GetString(title))
            throw new Exception("Unexpected brokered discovery result.");
        Console.WriteLine("Passed isolated signed Source popular/latest/search and pinned TLS response pipe.");
    }
}
