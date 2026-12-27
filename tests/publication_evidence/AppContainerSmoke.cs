using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using MangaOrganizer.Server;

[SupportedOSPlatform("windows")]
internal static class AppContainerSmoke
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
            return await WindowsVerifier.RunAsync(start, input, timeout.Token);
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
        Console.WriteLine("Verified fixed signed DEX in Windows AppContainer and rejected changed input.");
    }

    internal static async Task Run(string directory)
    {
        var root = Path.GetFullPath(directory);
        var secret = Path.Combine(Path.GetDirectoryName(root)!, "synthetic-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(secret, "private test data");
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var start = new ProcessStartInfo(Path.Combine(root, "runtime", "bin", "java.exe"))
            { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-XX:+DisableAttachMechanism", "-XX:-UsePerfData", "-XX:+UseSerialGC",
            "-Xmx128m", "-cp", root, "WindowsProbe", secret, ((IPEndPoint)server.LocalEndpoint).Port.ToString() })
            start.ArgumentList.Add(arg);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var control = Process.Start(start)!;
        var access = await control.StandardOutput.ReadToEndAsync(timeout.Token);
        await control.WaitForExitAsync(timeout.Token);
        if (access != "read=true,write=true,connect=true" || !server.Pending())
            throw new Exception("Unrestricted synthetic control failed: " + access);
        using var connection = await server.AcceptTcpClientAsync(timeout.Token);
        var actual = await WindowsVerifier.RunAsync(start, Stream.Null, timeout.Token);
        if (actual != "read=false,write=false,connect=false" || server.Pending())
            throw new Exception("AppContainer access check failed: " + actual);
        Console.WriteLine("AppContainer denied synthetic server file read/write and live loopback connection.");
    }
}
