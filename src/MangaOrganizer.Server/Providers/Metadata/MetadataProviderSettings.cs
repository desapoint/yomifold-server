using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record MetadataProviderInfo(string Id, string Label, string Website, string? Terms,
    bool LinkOnly, bool DefaultEnabled, string[] Links);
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
    internal static readonly MetadataProviderInfo[] Providers = ProviderModules.All.OfType<IMetadataProviderModule>()
        .Select(module => new MetadataProviderInfo(module.Descriptor.Id, module.Descriptor.Label,
            module.Descriptor.Website, module.Descriptor.Terms, module.MetadataPolicy.LinkOnly,
            module.MetadataPolicy.DefaultEnabled, module.MetadataPolicy.ExternalLinks ?? [])).ToArray();

    internal static MetadataProviderPreference[] Defaults() => Providers
        .Select(provider => new MetadataProviderPreference(provider.Id, provider.DefaultEnabled)).ToArray();

    internal static bool IsEnabled(LibraryStore store, string id) =>
        IsEnabled(store.ReadMetadataProviderConfiguration(), id);

    internal static bool IsEnabled(MetadataProviderConfiguration configuration, string id) =>
        configuration.Providers.Any(entry => entry.Id == id && entry.AllowsManual);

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
