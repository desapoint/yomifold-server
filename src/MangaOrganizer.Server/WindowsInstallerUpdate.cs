using System.ComponentModel;
using System.Diagnostics;

namespace MangaOrganizer.Server;

internal static class WindowsInstallerUpdate
{
    internal const string ApplyArgument = "--apply-windows-update";
    private const string FailedUpdateFile = "failed-windows-update.txt";

    internal static void Start(string staging, string target, string dataDirectory, string tag, string[] startupArguments, CancellationToken cancellationToken)
    {
        PortableUpdate.VerifyWritable(target);
        var backup = Directory.CreateDirectory(Path.Combine(staging, "previous")).FullName;
        PortableUpdate.CopyPayload(target, backup);
        var cachedSetup = Path.Combine(target, "MangaOrganizer.Setup.exe");
        if (File.Exists(cachedSetup)) File.Copy(cachedSetup, Path.Combine(backup, "MangaOrganizer.Setup.exe"));
        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(Path.Combine(dataDirectory, FailedUpdateFile));
        UpdateProcess.StartHelper(backup, ApplyArgument, target, [dataDirectory, tag], startupArguments);
    }

    internal static async Task ApplyAsync(string target, int parentId, string dataDirectory, string tag, string[] startupArguments)
    {
        using var updating = OperatingSystem.IsWindows() ? WindowsServerControl.BeginUpdate(target) : null;
        var staging = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!;
        var setupPath = Path.Combine(staging, GitHubReleaseFeed.WindowsInstaller);
        var canRecover = false;
        try
        {
            await UpdateProcess.WaitForServerAsync(parentId);
            canRecover = WindowsInstallation.Detect(target) is not null;
            if (!canRecover || !File.Exists(setupPath))
                throw new IOException("The registered Windows installation or verified setup package could not be found.");

            var setup = new ProcessStartInfo(setupPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = staging,
            };
            foreach (var flag in new[] { "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOCLOSEAPPLICATIONS", "/MOUPDATE=1" })
                setup.ArgumentList.Add(flag);
            setup.ArgumentList.Add("/DIR=" + target);
            setup.ArgumentList.Add("/LOG=" + Path.Combine(staging, "installer.log"));

            using var installer = Process.Start(setup) ?? throw new IOException("Could not start the Windows installer.");
            await installer.WaitForExitAsync();
            if (installer.ExitCode != 0) throw new IOException($"Windows setup exited with code {installer.ExitCode}.");
            PortableUpdate.VerifyInstalledPayload(target);
            UpdateProcess.Restart(target, startupArguments, staging);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            RecordFailure(dataDirectory, tag, staging, error);
            if (canRecover)
            {
                PortableUpdate.CopyPayload(AppContext.BaseDirectory, target);
                var cachedSetup = Path.Combine(AppContext.BaseDirectory, "MangaOrganizer.Setup.exe");
                if (File.Exists(cachedSetup)) File.Copy(cachedSetup, Path.Combine(target, "MangaOrganizer.Setup.exe"), overwrite: true);
                UpdateProcess.Restart(target, startupArguments);
            }
            throw;
        }

        TryDeleteSetup(setupPath);
    }

    internal static string? LastFailedTag(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, FailedUpdateFile);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 100) return null;
            var tag = File.ReadAllText(path);
            return ReleaseVersion.Parse(tag) is null ? null : tag;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void RecordFailure(string dataDirectory, string tag, string staging, Exception error)
    {
        try { File.WriteAllText(Path.Combine(dataDirectory, FailedUpdateFile), tag); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        try { File.WriteAllText(Path.Combine(staging, "update-error.txt"), error.ToString()); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteSetup(string setupPath)
    {
        try { File.Delete(setupPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
