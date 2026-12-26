using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;

namespace MangaOrganizer.Server;

// Developer-only qualification route for the signed synthetic source fixture.
// No arbitrary package/path/command from HTTP, no production worker registration.
#if DEBUG
internal static class NativeExtensionProbeEndpoints
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public static void MapNativeExtensionProbe(this RouteGroupBuilder api, IWebHostEnvironment environment, IConfiguration config)
    {
        if (!environment.IsDevelopment() || !OperatingSystem.IsLinux() ||
            !string.Equals(config["YOMIFOLD_SYNTHETIC_NATIVE_PROBE_ENABLED"], "1", StringComparison.Ordinal))
            return;
        var root = config["YOMIFOLD_SYNTHETIC_NATIVE_PROBE_ROOT"];
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            return;
        root = Path.GetFullPath(root);
        var probeRoot = root;
        api.MapPost("/native-extension-probe/qualify", async (HttpContext http, IAntiforgery antiforgery, ILoggerFactory logs) =>
        {
            if (http.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
                return Results.NotFound();
            if (!await antiforgery.IsRequestValidAsync(http))
                return Results.BadRequest();
            if (!await Gate.WaitAsync(0, http.RequestAborted))
                return Results.StatusCode(409);
            try
            {
                return await QualifyAsync(probeRoot, http.RequestAborted);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or OperationCanceledException)
            {
                // Never echo process output, paths, credential-bearing environment, or source errors.
                logs.CreateLogger("NativeExtensionProbe").LogWarning("Synthetic native worker qualification failed ({Kind}).", ex.GetType().Name);
                return Results.StatusCode(503);
            }
            finally { Gate.Release(); }
        }).RequireAuthorization();
    }

    private static async Task<IResult> QualifyAsync(string root, CancellationToken requestCancellation)
    {
        // Fixed developer fixture layout. The root is local operator configuration, not HTTP input.
        string At(string relative) => Path.Combine(root, relative);
        var outputDirectory = At("host-probe-" + Guid.NewGuid().ToString("N"));
        string[] arguments = [
            At("yomifold/prototypes/native-extension-worker/qualify.py"),
            "--upstream", At("upstream.jar"), "--worker", At("compiled/worker.jar"),
            "--apks", At("synthetic-apks"), "--tools", At("android/android-16"),
            "--out", outputDirectory
        ];
        var start = new ProcessStartInfo("/usr/bin/python3")
        {
            WorkingDirectory = root, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["LANG"] = "C.UTF-8";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start synthetic probe");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            child.StandardInput.Close();
            var stdout = ReadBounded(child.StandardOutput, deadline.Token);
            var stderr = ReadBounded(child.StandardError, deadline.Token);
            var finish = child.WaitForExitAsync(deadline.Token);
            // A bounded stream failure terminates the child rather than waiting for more output.
            var first = await Task.WhenAny(stdout, stderr, finish);
            await first;
            await Task.WhenAll(stdout, stderr, finish);
            if (child.ExitCode != 0) return Results.StatusCode(503);
            using var json = JsonDocument.Parse(await stdout);
            if (!json.RootElement.GetProperty("tests").GetProperty("actualDexInstantiationAndBroker").GetBoolean())
                return Results.StatusCode(503);
            return Results.Json(json.RootElement.Clone());
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None);
            if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, recursive: true);
        }
    }

    private static async Task<string> ReadBounded(StreamReader reader, CancellationToken token)
    {
        const int maximum = 64 * 1024;
        var buffer = new char[4096];
        var output = new System.Text.StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), token);
            if (read == 0) return output.ToString();
            if (output.Length + read > maximum) throw new IOException("Synthetic probe output limit");
            output.Append(buffer, 0, read);
        }
    }
}

#endif
