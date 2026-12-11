using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal sealed record BackupStorage(int Count, long Bytes);
internal sealed record PayloadCleanup(int RemovedFiles, long RemovedBytes, DateTimeOffset CompletedAt);
internal sealed record BackupRetentionSettings(int KeepDays = 0);
internal sealed record BackupMaintenanceReport(int KeepDays, BackupStorage UpgradeBackups,
    BackupStorage MaintenanceBackups, int StagingDirectories, long StagingBytes, PayloadCleanup? LastPayloadCleanup);

internal static class BackupMaintenance
{
    private static readonly object Gate = new();
    private const string SettingsName = "upgrade-backup-retention.json";
    private const string CleanupName = ".yomifold-payload-cleanup.json";
    private static readonly Regex BackupName = new(
        @"^([0-9]{8}T[0-9]{9}Z)-schema-[0-9]+-[a-f0-9]{32}$", RegexOptions.CultureInvariant);

    private sealed record Snapshot(string Path, DateTimeOffset Created, long Bytes);

    internal static void RecordPayloadCleanup(string installation, PayloadCleanup cleanup)
    {
        try
        {
            var path = Path.Combine(installation, CleanupName);
            UpgradeBackup.RequireOrdinaryPath(path);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(output, cleanup);
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("Could not save payload cleanup report: " + error.Message); }
    }

    private static PayloadCleanup? ReadPayloadCleanup()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, CleanupName);
            UpgradeBackup.RequireOrdinaryPath(path);
            return File.Exists(path) && new FileInfo(path).Length <= 4096
                ? JsonSerializer.Deserialize<PayloadCleanup>(File.ReadAllText(path)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static BackupRetentionSettings ReadSettings(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, SettingsName);
        UpgradeBackup.RequireOrdinaryPath(path);
        if (!File.Exists(path)) return new();
        if (new FileInfo(path).Length > 4096) throw new IOException("Backup retention settings are invalid.");
        var settings = JsonSerializer.Deserialize<BackupRetentionSettings>(File.ReadAllText(path));
        if (settings is null || settings.KeepDays is < 0 or > 3650) throw new IOException("Backup retention settings are invalid.");
        return settings;
    }

    internal static void SaveSettings(string dataDirectory, int days)
    {
        if (days is < 0 or > 3650) throw new ArgumentOutOfRangeException(nameof(days));
        lock (Gate)
        {
            var path = Path.Combine(dataDirectory, SettingsName);
            UpgradeBackup.RequireOrdinaryPath(path);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, new BackupRetentionSettings(days));
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
    }

    private static List<Snapshot> Inventory(string dataDirectory, string name)
    {
        var root = Path.Combine(dataDirectory, name);
        UpgradeBackup.RequireOrdinaryPath(root);
        var result = new List<Snapshot>();
        if (!Directory.Exists(root)) return result;
        foreach (var path in Directory.EnumerateDirectories(root))
        {
            var match = BackupName.Match(Path.GetFileName(path));
            if (!match.Success || !DateTimeOffset.TryParseExact(match.Groups[1].Value, "yyyyMMdd'T'HHmmssfff'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
                continue;
            try
            {
                UpgradeBackup.RequireOrdinaryPath(path);
                var manifest = Path.Combine(path, "manifest.json");
                var database = Path.Combine(path, "organizer.sqlite");
                UpgradeBackup.RequireOrdinaryPath(manifest);
                UpgradeBackup.RequireOrdinaryPath(database);
                if (!File.Exists(manifest) || !File.Exists(database) || new FileInfo(manifest).Length > 4 * 1024 * 1024) continue;
                using var document = JsonDocument.Parse(File.ReadAllBytes(manifest));
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("Format", out var format) ||
                    format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var version) || version != 1 ||
                    !document.RootElement.TryGetProperty("Files", out var files) || files.ValueKind != JsonValueKind.Array)
                    continue;
                // Only automatically manage snapshots consisting of the original manifest inventory.
                var expected = new HashSet<string>(StringComparer.Ordinal) { "manifest.json" };
                var valid = true;
                foreach (var file in files.EnumerateArray())
                {
                    if (file.ValueKind != JsonValueKind.Object || !file.TryGetProperty("Path", out var relative) ||
                        relative.ValueKind != JsonValueKind.String || relative.GetString() is not { } entry ||
                        (entry != "organizer.sqlite" && (!entry.StartsWith("keys/", StringComparison.Ordinal) ||
                            entry[5..].Contains('/') || entry.Contains('\\') || !entry.EndsWith(".xml", StringComparison.Ordinal))) ||
                        !expected.Add(entry))
                    { valid = false; break; }
                }
                if (!valid || !expected.Contains("organizer.sqlite")) continue;
                var actual = UpdateStaging.OrdinaryFiles(path).ToArray();
                if (!expected.SetEquals(actual.Select(file => Path.GetRelativePath(path, file).Replace('\\', '/')))) continue;
                result.Add(new(path, created, actual.Sum(file => new FileInfo(file).Length)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return result.OrderByDescending(snapshot => snapshot.Created).ToList();
    }

    internal static BackupMaintenanceReport ReadReport(string dataDirectory)
    {
        lock (Gate)
        {
            var upgrades = Inventory(dataDirectory, "upgrade-backups");
            var maintenance = Inventory(dataDirectory, "maintenance-backups");
            var staging = UpdateStaging.Inventory();
            return new(ReadSettings(dataDirectory).KeepDays,
                new(upgrades.Count, upgrades.Sum(snapshot => snapshot.Bytes)),
                new(maintenance.Count, maintenance.Sum(snapshot => snapshot.Bytes)),
                staging.Count, staging.Bytes, ReadPayloadCleanup());
        }
    }

    internal static void ApplyRetention(string dataDirectory)
    {
        lock (Gate)
        {
            var days = ReadSettings(dataDirectory).KeepDays;
            if (days == 0) return;
            var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
            // Retain the most recent upgrade snapshot regardless of age. Maintenance/reset snapshots are excluded.
            foreach (var snapshot in Inventory(dataDirectory, "upgrade-backups").Skip(1))
            {
                if (snapshot.Created >= cutoff) continue;
                _ = UpdateStaging.OrdinaryFiles(snapshot.Path).Count();
                Directory.Delete(snapshot.Path, recursive: true);
            }
        }
    }
}
