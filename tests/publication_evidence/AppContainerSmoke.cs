using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using MangaOrganizer.Server;

[SupportedOSPlatform("windows")]
internal static class AppContainerSmoke
{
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
