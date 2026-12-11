using System.Text.Json;

namespace MangaOrganizer.Server;

internal static class UpdateStaging
{
    internal const string StageVariable = "MANGA_ORGANIZER_COMPLETED_UPDATE_STAGE";
    internal const string HelperVariable = "MANGA_ORGANIZER_COMPLETED_UPDATE_HELPER";
    private const string Prefix = "MangaOrganizer-update-";
    private const string Marker = ".yomifold-update-stage";
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool ValidLocation(string stage) =>
        Paths.Equals(Path.GetDirectoryName(Normalize(stage)), Normalize(Path.GetTempPath())) &&
        Path.GetFileName(Normalize(stage)).StartsWith(Prefix, StringComparison.Ordinal) && Directory.Exists(stage);

    internal static void Mark(string stage, string installation)
    {
        if (!ValidLocation(stage)) throw new IOException("Invalid update staging directory.");
        UpgradeBackup.RequireOrdinaryPath(stage);
        using var stream = new FileStream(Path.Combine(stage, Marker), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write(Normalize(installation));
    }

    internal static bool IsOwned(string stage, string installation)
    {
        try
        {
            if (!ValidLocation(stage)) return false;
            UpgradeBackup.RequireOrdinaryPath(stage);
            var marker = Path.Combine(stage, Marker);
            UpgradeBackup.RequireOrdinaryPath(marker);
            return File.Exists(marker) && new FileInfo(marker).Length <= 8192 &&
                Paths.Equals(File.ReadAllText(marker), Normalize(installation));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static IEnumerable<string> OrdinaryFiles(string root)
    {
        UpgradeBackup.RequireOrdinaryPath(root);
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            UpgradeBackup.RequireOrdinaryPath(entry);
            if (Directory.Exists(entry))
                foreach (var file in OrdinaryFiles(entry)) yield return file;
            else yield return entry;
        }
    }

    internal static (int Count, long Bytes) Inventory()
    {
        int count = 0;
        long bytes = 0;
        foreach (var stage in Directory.EnumerateDirectories(Path.GetTempPath(), Prefix + "*"))
        {
            if (!IsOwned(stage, AppContext.BaseDirectory)) continue;
            try
            {
                bytes += OrdinaryFiles(stage).Sum(file => new FileInfo(file).Length);
                count++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return (count, bytes);
    }

    internal static void RegisterStartup(IHostApplicationLifetime lifetime, ILogger logger)
    {
        var stage = Environment.GetEnvironmentVariable(StageVariable);
        var helper = Environment.GetEnvironmentVariable(HelperVariable);
        Environment.SetEnvironmentVariable(StageVariable, null);
        Environment.SetEnvironmentVariable(HelperVariable, null);
        if (stage is null || !int.TryParse(helper, out var pid) || pid <= 0 || pid == Environment.ProcessId ||
            !IsOwned(stage, AppContext.BaseDirectory)) return;

        lifetime.ApplicationStarted.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await UpdateProcess.WaitForServerAsync(pid);
                    if (!IsOwned(stage, AppContext.BaseDirectory)) return;
                    _ = OrdinaryFiles(stage).Count();
                    Directory.Delete(stage, recursive: true);
                    logger.LogInformation("Removed successful update staging directory.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
                { logger.LogWarning(error, "Update staging was retained."); }
            });
        });
    }
}
