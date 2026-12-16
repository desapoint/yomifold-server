using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    internal MetadataProviderPreference[] ReadMetadataProviderPreferences() => ReadMetadataProviderConfiguration().Providers;

    internal MetadataProviderConfiguration ReadMetadataProviderConfiguration()
    {
        using var database = OpenDatabase();
        return ReadMetadataProviderConfiguration(database);
    }

    private static MetadataProviderConfiguration ReadMetadataProviderConfiguration(Microsoft.Data.Sqlite.SqliteConnection database,
        Microsoft.Data.Sqlite.SqliteTransaction? transaction = null)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT metadata_providers FROM library_settings WHERE singleton = 1;";
        if (command.ExecuteScalar() is not string saved) return new(MetadataProviderSettings.Defaults());
        var configuration = saved.StartsWith('[')
            ? new(JsonSerializer.Deserialize<MetadataProviderPreference[]>(saved) ?? [])
            : JsonSerializer.Deserialize<MetadataProviderConfiguration>(saved) ?? new([]);
        var preferences = configuration.Providers;
        var order = preferences.Where(entry => entry is not null && MetadataProviderSettings.Providers.Any(provider => provider.Id == entry.Id))
            .DistinctBy(entry => entry.Id).Concat(MetadataProviderSettings.Defaults()
                .Where(entry => !preferences.Any(saved => saved?.Id == entry.Id))).ToArray();
        return configuration with { Providers = order };
    }

    internal void SaveMetadataProviderConfiguration(MetadataProviderConfiguration configuration)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        var previous = ReadMetadataProviderConfiguration(database, transaction);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE library_settings SET metadata_providers = $preferences WHERE singleton = 1;";
        command.Parameters.AddWithValue("$preferences", JsonSerializer.Serialize(configuration));
        command.ExecuteNonQuery();
        var before = previous.Providers.Where(item => item.AllowsAutomatic).Select(item => item.Id).ToHashSet();
        var after = configuration.Providers.Where(item => item.AllowsAutomatic).Select(item => item.Id).ToHashSet();
        var automaticChanged = !before.SetEquals(after);
        if (automaticChanged)
        {
            // Invalidate in-flight policy snapshots and let pending jobs reconsider eligibility immediately.
            command.CommandText = "UPDATE metadata_suggestion SET retry_at = NULL, revision = lower(hex(randomblob(16))) WHERE queued = 1;";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT root_id FROM library_folder;";
            var roots = new List<Guid>();
            using (var rows = command.ExecuteReader())
                while (rows.Read()) roots.Add(rows.GetGuid(0));
            foreach (var root in roots) QueueMetadataSuggestions(database, transaction, root, trackScan: false);
        }
        transaction.Commit();
        if (automaticChanged) WakeMetadataSuggestions();
    }

}
