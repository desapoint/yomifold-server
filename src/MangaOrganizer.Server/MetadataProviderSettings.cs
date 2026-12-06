using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record MetadataProviderInfo(string Id, string Label, string Website, string? Terms, bool LinkOnly = false);
internal sealed record MetadataProviderPreference(string Id, [property: JsonRequired] bool Enabled);
internal sealed record MetadataProviderSettingsChange(MetadataProviderPreference?[]? Providers);

internal static class MetadataProviderSettings
{
    internal static readonly MetadataProviderInfo[] Providers =
    [
        new("anilist", "AniList", "https://anilist.co/", "https://docs.anilist.co/guide/terms-of-use"),
        new("mangaupdates", "MangaUpdates", "https://www.mangaupdates.com/", "https://mangaupdates.apidocumentation.com/"),
        new("mangabaka", "MangaBaka", "https://mangabaka.org/", "https://mangabaka.org/about/data-license"),
        new("comicinfo", "ComicInfo", "https://anansi-project.github.io/docs/comicinfo/intro", null),
        new("mangadex", "MangaDex", "https://mangadex.org/", null),
        new("e-hentai", "E-Hentai", "https://e-hentai.org/", null, LinkOnly: true),
    ];

    internal static MetadataProviderPreference[] Defaults() => Providers
        .Select(provider => new MetadataProviderPreference(provider.Id, provider.Id is "anilist" or "comicinfo")).ToArray();

    internal static bool IsEnabled(LibraryStore store, string id) =>
        store.ReadMetadataProviderPreferences().Any(entry => entry.Id == id && entry.Enabled);

    internal static bool IsValid(MetadataProviderPreference?[]? preferences) =>
        preferences?.Length == Providers.Length &&
        Providers.All(provider => preferences.Count(preference => preference?.Id == provider.Id) == 1);
}

internal sealed partial class LibraryStore
{
    internal MetadataProviderPreference[] ReadMetadataProviderPreferences()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT metadata_providers FROM library_settings WHERE singleton = 1;";
        if (command.ExecuteScalar() is not string saved) return MetadataProviderSettings.Defaults();
        var preferences = JsonSerializer.Deserialize<MetadataProviderPreference[]>(saved);
        if (preferences is null) return MetadataProviderSettings.Defaults();
        return preferences.Where(entry => entry is not null && MetadataProviderSettings.Providers.Any(provider => provider.Id == entry.Id))
            .DistinctBy(entry => entry.Id).Concat(MetadataProviderSettings.Defaults()
                .Where(entry => !preferences.Any(saved => saved?.Id == entry.Id))).ToArray();
    }

    internal void SaveMetadataProviderPreferences(MetadataProviderPreference[] preferences)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "UPDATE library_settings SET metadata_providers = $preferences WHERE singleton = 1;";
        command.Parameters.AddWithValue("$preferences", JsonSerializer.Serialize(preferences));
        command.ExecuteNonQuery();
    }
}
