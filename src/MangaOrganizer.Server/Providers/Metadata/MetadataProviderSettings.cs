using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record MetadataProviderInfo(string Id, string Label, string Website, string? Terms, bool LinkOnly = false);
internal sealed record MetadataProviderPreference(string Id, bool? Enabled = null, string? Usage = null)
{
    [JsonIgnore]
    public string EffectiveUsage => Usage ?? (Enabled == true ? "automatic" : "disabled");

    [JsonIgnore]
    public bool AllowsManual => EffectiveUsage is "automatic" or "manual";

    [JsonIgnore]
    public bool AllowsAutomatic => EffectiveUsage == "automatic";
}
internal sealed record MetadataProviderSettingsChange(MetadataProviderPreference?[]? Providers,
    string? Mode = null, bool? CombineLists = null, string[]? TitleOrder = null);
internal sealed record MetadataProviderConfiguration(MetadataProviderPreference[] Providers, string Mode = "combined", bool CombineLists = false, string[]? TitleOrder = null)
{
    [JsonIgnore]
    public string[] PreferredTitles => TitleOrder ?? MetadataTitlePreferences.DefaultOrder;
}

internal static class MetadataProviderSettings
{
    internal static readonly MetadataProviderInfo[] Providers =
    [
        new(AniListProvider.Definition.Id, AniListProvider.Definition.Label,
            AniListProvider.Definition.Website, AniListProvider.Definition.Terms),
        new(MangaUpdatesProvider.Definition.Id, MangaUpdatesProvider.Definition.Label,
            MangaUpdatesProvider.Definition.Website, MangaUpdatesProvider.Definition.Terms),
        new(MangaBakaProvider.Definition.Id, MangaBakaProvider.Definition.Label,
            MangaBakaProvider.Definition.Website, MangaBakaProvider.Definition.Terms),
        new(ComicInfoProvider.Definition.Id, ComicInfoProvider.Definition.Label,
            ComicInfoProvider.Definition.Website, ComicInfoProvider.Definition.Terms),
        new(MangaDexProvider.Definition.Id, MangaDexProvider.Definition.Label,
            MangaDexProvider.Definition.Website, MangaDexProvider.Definition.Terms),
        new(EHentaiProvider.Definition.Id, EHentaiProvider.Definition.Label,
            EHentaiProvider.Definition.Website, EHentaiProvider.Definition.Terms, LinkOnly: true),
    ];

    internal static MetadataProviderPreference[] Defaults() => Providers
        .Select(provider => new MetadataProviderPreference(provider.Id, provider.Id is "anilist" or "comicinfo")).ToArray();

    internal static bool IsEnabled(LibraryStore store, string id) =>
        store.ReadMetadataProviderPreferences().Any(entry => entry.Id == id && entry.AllowsManual);

    internal static bool AllowsAutomatic(LibraryStore store, string id) =>
        store.ReadMetadataProviderPreferences().Any(entry => entry.Id == id && entry.AllowsAutomatic);

    internal static bool AllowsSources(MetadataProviderPreference[] preferences, IEnumerable<MetadataFieldOrigin> origins)
    {
        var disabled = preferences.Where(entry => !entry.AllowsManual).Select(entry => entry.Id).ToHashSet();
        return !origins.Any(origin => disabled.Contains(origin.Source) || origin.Source == "combined" &&
            (origin.Reference ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries).Any(disabled.Contains));
    }

    internal static bool IsValid(MetadataProviderPreference?[]? preferences) =>
        preferences?.Length == Providers.Length &&
        preferences.All(preference => preference is not null &&
            (preference.Usage is "automatic" or "manual" or "disabled" || preference.Usage is null && preference.Enabled.HasValue)) &&
        Providers.All(provider => preferences.Count(preference => preference?.Id == provider.Id) == 1);
}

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
        if (!before.SetEquals(after))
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
    }

}
