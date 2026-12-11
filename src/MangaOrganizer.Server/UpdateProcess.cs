using System.Diagnostics;
using System.Globalization;

namespace MangaOrganizer.Server;

internal static class UpdateProcess
{
    internal static void StartHelper(string payload, string action, string target, string[] details, string[] startupArguments)
    {
        var start = ServerProcess(payload);
        start.CreateNoWindow = true;
        start.ArgumentList.Add(action);
        start.ArgumentList.Add(target);
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        foreach (var detail in details) start.ArgumentList.Add(detail);
        foreach (var argument in startupArguments) start.ArgumentList.Add(argument);
        using var helper = Process.Start(start) ?? throw new IOException("Could not start the update helper.");
    }

    internal static async Task WaitForServerAsync(int parentId)
    {
        Process parent;
        try { parent = Process.GetProcessById(parentId); }
        catch (ArgumentException) { return; } // The server already exited.

        using (parent)
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
            await parent.WaitForExitAsync(deadline.Token);
    }

    internal static void Restart(string target, string[] startupArguments, string? completedStage = null)
    {
        var start = ServerProcess(target);
        if (OperatingSystem.IsWindows())
        {
            start.CreateNoWindow = true;
            start.Environment[WindowsAppLauncher.BackgroundSetting] = "1";
        }
        if (completedStage is not null && UpdateStaging.IsOwned(completedStage, target))
        {
            start.Environment[UpdateStaging.StageVariable] = completedStage;
            start.Environment[UpdateStaging.HelperVariable] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        }
        foreach (var argument in startupArguments) start.ArgumentList.Add(argument);
        using var restarted = Process.Start(start) ?? throw new IOException("Could not restart Yomifold Server.");
    }

    private static ProcessStartInfo ServerProcess(string target) => new(Path.Combine(target, PortableUpdate.Executable))
    {
        UseShellExecute = false,
        // Relative paths in the original command line keep their original meaning.
        WorkingDirectory = Environment.CurrentDirectory,
    };
}
